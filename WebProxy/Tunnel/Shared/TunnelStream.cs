using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

// This file is shared between WebProxy and WebProxyTunnelClient (which targets .NET Framework 4.5).
// Keep it compatible with C# 7.3 and .NET Framework 4.5.

namespace WebProxy.Tunnel
{
	/// <summary>
	/// <para>A bidirectional stream multiplexed over a <see cref="TunnelSocket"/>, representing one TCP connection made by the tunnel client.</para>
	/// <para>Supports one concurrent reader and one concurrent writer.  Reads return 0 at end of stream.  Writes throw <see cref="IOException"/> (with an inner <see cref="SocketException"/>) once the stream can no longer be written.</para>
	/// <para>Disposing the stream closes it (sending a Close frame to the other side).</para>
	/// </summary>
	public sealed class TunnelStream : Stream
	{
		/// <summary>
		/// Stream ID, unique within the owning tunnel connection.
		/// </summary>
		public readonly uint Id;
		private readonly TunnelSocket owner;
		private readonly object sync = new object();

		// Receiving
		private readonly Queue<byte[]> recvQueue = new Queue<byte[]>(); // Each item is a complete Data frame.  Payload begins at TunnelProtocol.FrameHeaderLength.
		private int recvHeadOffset = TunnelProtocol.FrameHeaderLength; // Offset into the first frame in recvQueue where unread data begins.
		private int recvBuffered = 0;
		private int consumedSinceWindow = 0;
		private bool remoteFin = false;
		private bool remoteClosed = false;
		private string abortReason = null;
		private TaskCompletionSource<bool> readWaiter;

		// Sending
		private int sendWindow = TunnelProtocol.InitialStreamWindow;
		private bool localFin = false;
		private bool localClosed = false;
		private TaskCompletionSource<bool> writeWaiter;
		private readonly SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);

		// Opening
		private readonly TaskCompletionSource<bool> openTcs = SignalHelper.Create();
		private OpenFailure openFailure;
		private bool openResponded = false;

		internal TunnelStream(TunnelSocket owner, uint id)
		{
			this.owner = owner;
			this.Id = id;
		}
		/// <summary>
		/// True if this stream has been closed locally, closed by the remote side, or aborted.
		/// </summary>
		public bool IsClosed
		{
			get
			{
				lock (sync)
					return localClosed || remoteClosed || abortReason != null;
			}
		}

		#region Open handshake
		internal void OnOpenResult(OpenFailure failure)
		{
			lock (sync)
			{
				if (openTcs.Task.IsCompleted)
					return;
				openFailure = failure;
				if (failure != null)
					remoteClosed = true;
			}
			SignalHelper.Set(openTcs);
		}
		internal async Task WaitForOpenResultAsync(CancellationToken cancellationToken)
		{
			await SignalHelper.WaitAsync(openTcs.Task, cancellationToken).ConfigureAwait(false);
			OpenFailure failure;
			lock (sync)
				failure = openFailure;
			if (failure != null)
				throw new TunnelOpenFailedException(failure.code, failure.message);
		}
		/// <summary>
		/// (Client side) Tells the server that the requested connection was established.
		/// </summary>
		public void AcceptOpen()
		{
			lock (sync)
			{
				if (openResponded || localClosed)
					return;
				openResponded = true;
			}
			owner.SendFrame(TunnelProtocol.BuildFrame(TunnelFrameType.OpenOk, Id));
		}
		/// <summary>
		/// (Client side) Tells the server that the requested connection could not be established, and closes this stream.
		/// </summary>
		/// <param name="code">Failure code.</param>
		/// <param name="message">Failure message.</param>
		public void RejectOpen(string code, string message)
		{
			lock (sync)
			{
				if (openResponded || localClosed)
					return;
				openResponded = true;
				localClosed = true;
			}
			owner.RemoveStream(Id);
			owner.SendFrame(TunnelProtocol.BuildFrame(TunnelFrameType.OpenFail, Id, TunnelProtocol.Serialize(new OpenFailure() { code = code, message = message })));
			ReleaseWaiters();
		}
		#endregion

		#region Events from the remote side
		/// <summary>
		/// Called when a Data frame arrives.  Returns false if the flow control window was exceeded.
		/// </summary>
		internal bool OnData(byte[] frame)
		{
			int length = frame.Length - TunnelProtocol.FrameHeaderLength;
			lock (sync)
			{
				if (localClosed || remoteClosed || remoteFin || abortReason != null)
					return true; // Discard
				if (recvBuffered + length > TunnelProtocol.InitialStreamWindow)
					return false;
				recvQueue.Enqueue(frame);
				recvBuffered += length;
				SignalHelper.Set(readWaiter);
				readWaiter = null;
			}
			return true;
		}
		internal void OnWindow(int credit)
		{
			lock (sync)
			{
				sendWindow += credit;
				if (sendWindow > TunnelProtocol.InitialStreamWindow * 2)
					sendWindow = TunnelProtocol.InitialStreamWindow * 2; // Defensive cap
				SignalHelper.Set(writeWaiter);
				writeWaiter = null;
			}
		}
		internal void OnFin()
		{
			lock (sync)
			{
				remoteFin = true;
				SignalHelper.Set(readWaiter);
				readWaiter = null;
			}
		}
		internal void OnRemoteClose(string reason)
		{
			lock (sync)
			{
				remoteClosed = true;
				if (!openTcs.Task.IsCompleted)
					openFailure = new OpenFailure() { code = "closed", message = string.IsNullOrEmpty(reason) ? "The stream was closed by the remote side." : reason };
			}
			SignalHelper.Set(openTcs);
			ReleaseWaiters();
		}
		internal void OnAbort(string reason)
		{
			lock (sync)
			{
				if (abortReason == null)
					abortReason = reason;
				if (!openTcs.Task.IsCompleted)
					openFailure = new OpenFailure() { code = "tunnel_closed", message = reason };
			}
			SignalHelper.Set(openTcs);
			ReleaseWaiters();
		}
		private void ReleaseWaiters()
		{
			lock (sync)
			{
				SignalHelper.Set(readWaiter);
				readWaiter = null;
				SignalHelper.Set(writeWaiter);
				writeWaiter = null;
			}
		}
		#endregion

		#region Stream implementation
		/// <inheritdoc/>
		public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
		{
			if (count <= 0)
				return 0;
			while (true)
			{
				TaskCompletionSource<bool> waiter;
				int windowCredit = 0;
				lock (sync)
				{
					if (recvQueue.Count > 0)
					{
						int copied = 0;
						while (copied < count && recvQueue.Count > 0)
						{
							byte[] head = recvQueue.Peek();
							int available = head.Length - recvHeadOffset;
							int n = Math.Min(count - copied, available);
							Buffer.BlockCopy(head, recvHeadOffset, buffer, offset + copied, n);
							copied += n;
							recvHeadOffset += n;
							if (recvHeadOffset >= head.Length)
							{
								recvQueue.Dequeue();
								recvHeadOffset = TunnelProtocol.FrameHeaderLength;
							}
						}
						recvBuffered -= copied;
						consumedSinceWindow += copied;
						if (consumedSinceWindow >= TunnelProtocol.WindowUpdateThreshold && !remoteClosed && !localClosed && abortReason == null)
						{
							windowCredit = consumedSinceWindow;
							consumedSinceWindow = 0;
						}
						if (windowCredit > 0)
							owner.SendFrame(TunnelProtocol.BuildWindowFrame(Id, windowCredit));
						return copied;
					}
					if (abortReason != null)
						throw new IOException(abortReason, new SocketException((int)SocketError.ConnectionReset));
					if (remoteFin || remoteClosed || localClosed)
						return 0;
					waiter = readWaiter = SignalHelper.Create();
				}
				await SignalHelper.WaitAsync(waiter.Task, cancellationToken).ConfigureAwait(false);
			}
		}
		/// <inheritdoc/>
		public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
		{
			if (count <= 0)
				return;
			await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				while (count > 0)
				{
					TaskCompletionSource<bool> waiter = null;
					byte[] frame = null;
					lock (sync)
					{
						if (localClosed)
							throw new ObjectDisposedException("TunnelStream");
						if (abortReason != null)
							throw new IOException(abortReason, new SocketException((int)SocketError.ConnectionReset));
						if (remoteClosed)
							throw new IOException("The tunneled connection was closed by the remote side.", new SocketException((int)SocketError.ConnectionReset));
						if (localFin)
							throw new InvalidOperationException("Cannot write to a TunnelStream after ShutdownWrite was called.");
						if (sendWindow > 0)
						{
							int n = Math.Min(Math.Min(count, sendWindow), TunnelProtocol.MaxDataPayload);
							sendWindow -= n;
							frame = TunnelProtocol.BuildFrame(TunnelFrameType.Data, Id, buffer, offset, n);
							offset += n;
							count -= n;
							// Enqueue while holding the lock so that frames from this stream can not be reordered relative to ShutdownWrite/Close.
							owner.SendDataFrame(frame);
						}
						else
							waiter = writeWaiter = SignalHelper.Create();
					}
					if (waiter != null)
						await SignalHelper.WaitAsync(waiter.Task, cancellationToken).ConfigureAwait(false);
				}
			}
			finally
			{
				writeLock.Release();
			}
		}
		/// <summary>
		/// Signals to the remote side that no more data will be written (TCP half-close).  Reading may continue.
		/// </summary>
		public void ShutdownWrite()
		{
			lock (sync)
			{
				if (localFin || localClosed || remoteClosed || abortReason != null)
					return;
				localFin = true;
				owner.SendFrame(TunnelProtocol.BuildFrame(TunnelFrameType.Fin, Id));
			}
		}
		/// <summary>
		/// Closes the stream in both directions, notifying the remote side.
		/// </summary>
		/// <param name="reason">Optional reason text sent to the remote side.</param>
		public void CloseStream(string reason)
		{
			bool notifyRemote;
			lock (sync)
			{
				if (localClosed)
					return;
				localClosed = true;
				notifyRemote = !remoteClosed && abortReason == null;
				if (notifyRemote)
					owner.SendFrame(TunnelProtocol.BuildFrame(TunnelFrameType.Close, Id, reason));
				recvQueue.Clear();
				recvBuffered = 0;
			}
			owner.RemoveStream(Id);
			ReleaseWaiters();
		}
		/// <inheritdoc/>
		protected override void Dispose(bool disposing)
		{
			if (disposing)
				CloseStream(null);
			base.Dispose(disposing);
		}
		/// <inheritdoc/>
		public override int Read(byte[] buffer, int offset, int count)
		{
			return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
		}
		/// <inheritdoc/>
		public override void Write(byte[] buffer, int offset, int count)
		{
			WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
		}
		/// <inheritdoc/>
		public override void Flush()
		{
		}
		/// <inheritdoc/>
		public override Task FlushAsync(CancellationToken cancellationToken)
		{
			return Task.FromResult(true);
		}
		/// <inheritdoc/>
		public override bool CanRead { get { return true; } }
		/// <inheritdoc/>
		public override bool CanSeek { get { return false; } }
		/// <inheritdoc/>
		public override bool CanWrite { get { return true; } }
		/// <inheritdoc/>
		public override long Length { get { throw new NotSupportedException(); } }
		/// <inheritdoc/>
		public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
		/// <inheritdoc/>
		public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
		/// <inheritdoc/>
		public override void SetLength(long value) { throw new NotSupportedException(); }
		#endregion
	}
}
