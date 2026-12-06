using BPUtil;
using BPUtil.SimpleHttp.WebSockets;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// This file is shared between WebProxy and WebProxyTunnelClient (which targets .NET Framework 4.5).
// Keep it compatible with C# 7.3 and .NET Framework 4.5.

namespace WebProxy.Tunnel
{
	/// <summary>
	/// <para>One tunnel connection: a WebSocket which first carries the JSON handshake and then carries multiplexed, flow-controlled streams (see <see cref="TunnelProtocol"/>).</para>
	/// <para>Incoming WebSocket messages are read by BPUtil's WebSocket reading thread.  That thread never blocks on a stream consumer: received data is buffered per stream, bounded by the flow control window.</para>
	/// <para>Outgoing messages are queued and written by a dedicated writer thread, so that asynchronous callers never block on network I/O.</para>
	/// </summary>
	public sealed class TunnelSocket
	{
		private readonly WebSocket ws;
		/// <summary>
		/// True if this is the server side of the tunnel connection (the side which opens streams).
		/// </summary>
		public readonly bool IsServer;
		/// <summary>
		/// Time when this object was constructed.
		/// </summary>
		public readonly DateTime CreatedAt = DateTime.Now;
		/// <summary>
		/// Total stream payload bytes sent.
		/// </summary>
		public long BytesSent { get { return Interlocked.Read(ref _bytesSent); } }
		private long _bytesSent = 0;
		/// <summary>
		/// Total stream payload bytes received.
		/// </summary>
		public long BytesReceived { get { return Interlocked.Read(ref _bytesReceived); } }
		private long _bytesReceived = 0;
		/// <summary>
		/// Called (on a thread pool thread) when the remote side asks to open a stream.  Only used on the client side.  The handler must eventually call <see cref="TunnelStream.AcceptOpen"/> or <see cref="TunnelStream.RejectOpen"/>.
		/// </summary>
		public Func<TunnelStream, OpenRequest, Task> OpenHandler;
		/// <summary>
		/// Raised (on the WebSocket reading thread) when a text control message is received after <see cref="EnableMultiplexing"/> was called.  Handlers must not block.  Arguments: message type, parsed JSON object.
		/// </summary>
		public event Action<string, Newtonsoft.Json.Linq.JObject> ControlMessageReceived;
		/// <summary>
		/// A task which completes when this tunnel connection is closed.
		/// </summary>
		public Task Closed { get { return closedTcs.Task; } }
		/// <summary>
		/// True if this tunnel connection is closed or closing.
		/// </summary>
		public bool IsClosed { get { return closed != 0; } }
		/// <summary>
		/// A description of why the connection closed, if known.
		/// </summary>
		public string CloseReason { get; private set; }
		/// <summary>
		/// Arbitrary object which the owner may associate with this connection.
		/// </summary>
		public object Tag;

		private readonly TaskCompletionSource<bool> closedTcs = SignalHelper.Create();
		private readonly BlockingCollection<object> sendQueue = new BlockingCollection<object>();
		private Thread writerThread;
		private Timer pingTimer;
		private Timer forceCloseTimer;
		private int closed = 0;
		private volatile bool multiplexing = false;
		private readonly object streamsLock = new object();
		private readonly Dictionary<uint, TunnelStream> streams = new Dictionary<uint, TunnelStream>();
		private int nextStreamId = 0;
		private readonly object textLock = new object();
		private readonly Queue<string> textQueue = new Queue<string>();
		private TaskCompletionSource<bool> textWaiter;
		private readonly string logPrefix;

		private class CloseMarker
		{
			public string reason;
		}

		/// <summary>
		/// Constructs a TunnelSocket.  Call <see cref="Start"/> to begin reading.
		/// </summary>
		/// <param name="ws">An open WebSocket which has not started reading yet.</param>
		/// <param name="isServer">True if this is the server side.</param>
		/// <param name="logPrefix">Prefix for log messages.</param>
		public TunnelSocket(WebSocket ws, bool isServer, string logPrefix)
		{
			this.ws = ws;
			this.IsServer = isServer;
			this.logPrefix = logPrefix;
		}
		/// <summary>
		/// Starts the reading thread, writing thread, and keepalive pings.
		/// </summary>
		public void Start()
		{
			ws.ReceiveTimeout = TunnelProtocol.ReceiveTimeoutMs;
			ws.SendTimeout = 60000;
			writerThread = new Thread(WriterLoop);
			writerThread.Name = "Tunnel Writer";
			writerThread.IsBackground = true;
			writerThread.Start();
			ws.StartReading(OnMessage, OnWebSocketClosed);
			pingTimer = new Timer(OnPingTimer, null, TunnelProtocol.PingIntervalMs, TunnelProtocol.PingIntervalMs);
		}
		/// <summary>
		/// Begins treating binary messages as multiplexed stream frames and text messages as control messages.  Call this when the handshake is complete.
		/// </summary>
		public void EnableMultiplexing()
		{
			multiplexing = true;
		}
		/// <summary>
		/// Gets the number of open streams.
		/// </summary>
		public int ActiveStreamCount
		{
			get
			{
				lock (streamsLock)
					return streams.Count;
			}
		}

		#region Sending
		/// <summary>
		/// Queues a JSON control message for sending.
		/// </summary>
		public void SendControlMessage(object message)
		{
			Enqueue(TunnelProtocol.Serialize(message));
		}
		/// <summary>
		/// Queues a binary frame for sending.
		/// </summary>
		internal void SendFrame(byte[] frame)
		{
			Enqueue(frame);
		}
		/// <summary>
		/// Queues a data frame for sending and counts its payload in statistics.
		/// </summary>
		internal void SendDataFrame(byte[] frame)
		{
			Interlocked.Add(ref _bytesSent, frame.Length - TunnelProtocol.FrameHeaderLength);
			Enqueue(frame);
		}
		private void Enqueue(object item)
		{
			try
			{
				if (!sendQueue.IsAddingCompleted)
					sendQueue.Add(item);
			}
			catch (InvalidOperationException) { } // Adding was completed concurrently.  The connection is closing.
		}
		private void WriterLoop()
		{
			try
			{
				foreach (object item in sendQueue.GetConsumingEnumerable())
				{
					if (item is CloseMarker)
					{
						try { ws.Close(WebSocketCloseCode.Normal, ((CloseMarker)item).reason); } catch { }
						break;
					}
					if (item is string)
						ws.Send((string)item);
					else
						ws.Send((byte[])item);
				}
			}
			catch (Exception ex)
			{
				Close("Failed to send: " + ex.Message);
			}
		}
		private void OnPingTimer(object state)
		{
			try
			{
				if (closed == 0)
					ws.SendPing();
			}
			catch (Exception ex)
			{
				Close("Failed to send ping: " + ex.Message);
			}
		}
		#endregion

		#region Closing
		/// <summary>
		/// <para>Closes the tunnel connection.  Messages that were queued before this call are sent first (best effort).  All streams are aborted immediately.</para>
		/// <para>Safe to call multiple times and from any thread.</para>
		/// </summary>
		/// <param name="reason">Reason for closing (for logging and the WebSocket close frame).</param>
		public void Close(string reason)
		{
			if (Interlocked.CompareExchange(ref closed, 1, 0) != 0)
				return;
			if (CloseReason == null)
				CloseReason = reason;
			AbortAllStreams("The tunnel connection was closed: " + reason);
			try
			{
				sendQueue.Add(new CloseMarker() { reason = reason });
				sendQueue.CompleteAdding();
			}
			catch { }
			try { pingTimer?.Dispose(); } catch { }
			// If the remote side does not complete the WebSocket closing handshake promptly, close the TCP connection forcibly.
			forceCloseTimer = new Timer(_ =>
			{
				try { ws.tcpClient?.Close(); } catch { }
				closedTcs.TrySetResult(true);
			}, null, 10000, Timeout.Infinite);
		}
		private void OnWebSocketClosed(WebSocketCloseFrame closeFrame)
		{
			string reason = "WebSocket closed" + (closeFrame == null ? "" : (" (" + closeFrame.CloseCode + (string.IsNullOrEmpty(closeFrame.Message) ? "" : ": " + closeFrame.Message) + ")"));
			Close(reason);
			try { forceCloseTimer?.Dispose(); } catch { }
			try { ws.tcpClient?.Close(); } catch { }
			lock (textLock)
			{
				SignalHelper.Set(textWaiter);
				textWaiter = null;
			}
			closedTcs.TrySetResult(true);
		}
		private void AbortAllStreams(string reason)
		{
			TunnelStream[] all;
			lock (streamsLock)
			{
				all = new TunnelStream[streams.Count];
				streams.Values.CopyTo(all, 0);
				streams.Clear();
			}
			foreach (TunnelStream s in all)
				s.OnAbort(reason);
		}
		#endregion

		#region Receiving
		/// <summary>
		/// Waits for the next text message.  Only usable before <see cref="EnableMultiplexing"/> is called.
		/// </summary>
		/// <param name="timeoutMs">Timeout in milliseconds.</param>
		/// <returns>The text message.</returns>
		/// <exception cref="TimeoutException">If no message arrives in time.</exception>
		/// <exception cref="IOException">If the connection closes.</exception>
		public async Task<string> ReceiveTextAsync(int timeoutMs)
		{
			DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
			while (true)
			{
				TaskCompletionSource<bool> waiter;
				lock (textLock)
				{
					if (textQueue.Count > 0)
						return textQueue.Dequeue();
					if (closed != 0)
						throw new IOException("The tunnel connection closed." + (CloseReason == null ? "" : " " + CloseReason));
					waiter = textWaiter = SignalHelper.Create();
				}
				int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
				if (remaining <= 0)
					throw new TimeoutException("Timed out waiting for a message from the remote side of the tunnel connection.");
				await Task.WhenAny(waiter.Task, Task.Delay(remaining)).ConfigureAwait(false);
			}
		}
		private void OnMessage(WebSocketFrame frame)
		{
			try
			{
				if (frame is WebSocketTextFrame)
				{
					string text = ((WebSocketTextFrame)frame).Text;
					if (multiplexing)
					{
						Newtonsoft.Json.Linq.JObject obj;
						string type = TunnelProtocol.GetMessageType(text, out obj);
						if (type != null)
						{
							Action<string, Newtonsoft.Json.Linq.JObject> handler = ControlMessageReceived;
							if (handler != null)
								handler(type, obj);
						}
					}
					else
					{
						// On the client side, the server may begin opening streams immediately after it sends the welcome message.  Enable multiplexing here, on the reading thread, so that no binary frame can arrive before multiplexing is enabled.
						if (!IsServer)
						{
							Newtonsoft.Json.Linq.JObject ignored;
							if (TunnelProtocol.GetMessageType(text, out ignored) == "welcome")
								multiplexing = true;
						}
						lock (textLock)
						{
							if (textQueue.Count > 16)
							{
								Close("Protocol error: too many messages during handshake.");
								return;
							}
							textQueue.Enqueue(text);
							SignalHelper.Set(textWaiter);
							textWaiter = null;
						}
					}
				}
				else if (frame is WebSocketBinaryFrame)
				{
					if (!multiplexing)
					{
						Close("Protocol error: binary message received during handshake.");
						return;
					}
					OnBinaryFrame(((WebSocketBinaryFrame)frame).Data);
				}
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, logPrefix + " error processing tunnel message");
				Close("Error processing message: " + ex.Message);
			}
		}
		private void OnBinaryFrame(byte[] data)
		{
			TunnelFrameType type;
			uint streamId;
			if (!TunnelProtocol.TryParseFrameHeader(data, out type, out streamId))
			{
				Close("Protocol error: binary frame too short.");
				return;
			}
			switch (type)
			{
				case TunnelFrameType.Open:
					if (IsServer)
						Close("Protocol error: the client is not allowed to open streams.");
					else
						HandleOpenFrame(streamId, data);
					break;
				case TunnelFrameType.OpenOk:
					{
						TunnelStream s = GetStream(streamId);
						if (s != null)
							s.OnOpenResult(null);
					}
					break;
				case TunnelFrameType.OpenFail:
					{
						TunnelStream s = RemoveStream(streamId);
						if (s != null)
						{
							OpenFailure failure = null;
							try
							{
								failure = JsonConvert.DeserializeObject<OpenFailure>(GetPayloadString(data));
							}
							catch { }
							if (failure == null)
								failure = new OpenFailure() { code = "unknown", message = "The tunnel client was unable to open the connection." };
							s.OnOpenResult(failure);
						}
					}
					break;
				case TunnelFrameType.Data:
					{
						int length = data.Length - TunnelProtocol.FrameHeaderLength;
						if (length <= 0)
							return;
						Interlocked.Add(ref _bytesReceived, length);
						TunnelStream s = GetStream(streamId);
						if (s != null && !s.OnData(data))
						{
							// Flow control violation.
							RemoveStream(streamId);
							s.OnAbort("Protocol error: flow control window exceeded.");
							SendFrame(TunnelProtocol.BuildFrame(TunnelFrameType.Close, streamId, "flow control window exceeded"));
						}
					}
					break;
				case TunnelFrameType.Window:
					{
						if (data.Length < TunnelProtocol.FrameHeaderLength + 4)
							return;
						uint credit = TunnelProtocol.ReadUInt32BE(data, TunnelProtocol.FrameHeaderLength);
						TunnelStream s = GetStream(streamId);
						if (s != null)
							s.OnWindow((int)Math.Min(credit, (uint)TunnelProtocol.InitialStreamWindow));
					}
					break;
				case TunnelFrameType.Fin:
					{
						TunnelStream s = GetStream(streamId);
						if (s != null)
							s.OnFin();
					}
					break;
				case TunnelFrameType.Close:
					{
						TunnelStream s = RemoveStream(streamId);
						if (s != null)
							s.OnRemoteClose(GetPayloadString(data));
					}
					break;
				default:
					// Unrecognized frame types are ignored for forward compatibility.
					break;
			}
		}
		private static string GetPayloadString(byte[] frame)
		{
			if (frame.Length <= TunnelProtocol.FrameHeaderLength)
				return "";
			return Encoding.UTF8.GetString(frame, TunnelProtocol.FrameHeaderLength, frame.Length - TunnelProtocol.FrameHeaderLength);
		}
		private void HandleOpenFrame(uint streamId, byte[] data)
		{
			OpenRequest request = null;
			try
			{
				request = JsonConvert.DeserializeObject<OpenRequest>(GetPayloadString(data));
			}
			catch { }
			if (request == null || string.IsNullOrWhiteSpace(request.host) || request.port < 1 || request.port > 65535)
			{
				SendOpenFail(streamId, "bad_request", "The open request was invalid.");
				return;
			}
			TunnelStream stream;
			lock (streamsLock)
			{
				if (closed != 0)
					return;
				if (streams.ContainsKey(streamId))
				{
					Close("Protocol error: duplicate stream ID.");
					return;
				}
				if (streams.Count >= TunnelProtocol.MaxStreamsPerConnection)
				{
					SendOpenFail(streamId, "too_many_streams", "The tunnel connection has too many open streams.");
					return;
				}
				stream = new TunnelStream(this, streamId);
				streams[streamId] = stream;
			}
			Func<TunnelStream, OpenRequest, Task> handler = OpenHandler;
			if (handler == null)
			{
				stream.RejectOpen("not_supported", "This side of the tunnel does not accept streams.");
				return;
			}
			Task.Run(async () =>
			{
				try
				{
					await handler(stream, request).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, logPrefix + " open handler failed");
					stream.RejectOpen("internal_error", ex.Message);
				}
			});
		}
		private void SendOpenFail(uint streamId, string code, string message)
		{
			SendFrame(TunnelProtocol.BuildFrame(TunnelFrameType.OpenFail, streamId, TunnelProtocol.Serialize(new OpenFailure() { code = code, message = message })));
		}
		private TunnelStream GetStream(uint streamId)
		{
			lock (streamsLock)
			{
				TunnelStream s;
				streams.TryGetValue(streamId, out s);
				return s;
			}
		}
		internal TunnelStream RemoveStream(uint streamId)
		{
			lock (streamsLock)
			{
				TunnelStream s;
				if (streams.TryGetValue(streamId, out s))
					streams.Remove(streamId);
				return s;
			}
		}
		#endregion

		#region Opening Streams (server side)
		/// <summary>
		/// Asks the tunnel client to open a TCP connection to the specified host and port, and returns a stream connected to it.
		/// </summary>
		/// <param name="host">Destination host.</param>
		/// <param name="port">Destination port.</param>
		/// <param name="timeoutMs">Connect timeout which the tunnel client should use.</param>
		/// <param name="cancellationToken">Cancellation Token.  If canceled before the stream is open, the attempt is abandoned.</param>
		/// <returns></returns>
		/// <exception cref="TunnelOpenFailedException">If the tunnel client was unable to open the connection.</exception>
		public async Task<TunnelStream> OpenStreamAsync(string host, int port, int timeoutMs, CancellationToken cancellationToken)
		{
			if (!IsServer)
				throw new InvalidOperationException("Only the server side of a tunnel connection can open streams.");
			if (closed != 0 || !multiplexing)
				throw new TunnelOpenFailedException("unavailable", "The tunnel connection is not ready.");
			uint streamId = (uint)Interlocked.Increment(ref nextStreamId);
			TunnelStream stream = new TunnelStream(this, streamId);
			lock (streamsLock)
			{
				if (streams.Count >= TunnelProtocol.MaxStreamsPerConnection)
					throw new TunnelOpenFailedException("too_many_streams", "The tunnel connection has too many open streams.");
				streams[streamId] = stream;
			}
			SendFrame(TunnelProtocol.BuildFrame(TunnelFrameType.Open, streamId, TunnelProtocol.Serialize(new OpenRequest() { host = host, port = port, timeoutMs = timeoutMs })));
			try
			{
				await stream.WaitForOpenResultAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				stream.Dispose();
				throw;
			}
			return stream;
		}
		#endregion
	}

	/// <summary>
	/// Thrown when a tunneled stream could not be opened.
	/// </summary>
	public class TunnelOpenFailedException : IOException
	{
		/// <summary>
		/// Failure code.
		/// </summary>
		public readonly string Code;
		/// <summary>
		/// Constructs a TunnelOpenFailedException.
		/// </summary>
		public TunnelOpenFailedException(string code, string message) : base(message)
		{
			Code = code;
		}
	}

	/// <summary>
	/// Helpers for TaskCompletionSource signaling that never runs continuations inline on the signaling thread.
	/// </summary>
	public static class SignalHelper
	{
		/// <summary>
		/// Creates a TaskCompletionSource suitable for signaling.
		/// </summary>
		public static TaskCompletionSource<bool> Create()
		{
#if TUNNEL_NET45
			return new TaskCompletionSource<bool>();
#else
			return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
#endif
		}
		/// <summary>
		/// Completes the TaskCompletionSource (if not null) without running continuations on the calling thread.
		/// </summary>
		public static void Set(TaskCompletionSource<bool> tcs)
		{
			if (tcs == null)
				return;
#if TUNNEL_NET45
			if (!tcs.Task.IsCompleted)
				ThreadPool.QueueUserWorkItem(_ => tcs.TrySetResult(true));
#else
			tcs.TrySetResult(true);
#endif
		}
		/// <summary>
		/// Waits for the task to complete or for the cancellation token to be canceled (in which case OperationCanceledException is thrown).
		/// </summary>
		public static async Task WaitAsync(Task task, CancellationToken cancellationToken)
		{
			if (!cancellationToken.CanBeCanceled)
			{
				await task.ConfigureAwait(false);
				return;
			}
			cancellationToken.ThrowIfCancellationRequested();
			TaskCompletionSource<bool> cancelSignal = Create();
			using (cancellationToken.Register(() => Set(cancelSignal)))
			{
				Task finished = await Task.WhenAny(task, cancelSignal.Task).ConfigureAwait(false);
				if (finished != task)
					cancellationToken.ThrowIfCancellationRequested();
			}
		}
	}
}
