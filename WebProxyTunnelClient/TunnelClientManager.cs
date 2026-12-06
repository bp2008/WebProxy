using BPUtil;
using BPUtil.SimpleHttp.WebSockets;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using WebProxy.Tunnel;

namespace WebProxyTunnelClient
{
	/// <summary>
	/// <para>Maintains the tunnel connections to the WebProxy server and serves the server's requests to open TCP connections.</para>
	/// <para>Each tunnel connection is maintained by its own worker thread, which reconnects with exponential backoff when the connection fails.  The server decides how many connections to maintain.</para>
	/// </summary>
	public class TunnelClientManager
	{
		/// <summary>
		/// The version of this tunnel client, e.g. "1.0.0".
		/// </summary>
		public static readonly string ClientVersion = GetClientVersion();
		private const int MaxConnections = 32;
		private const int ConnectTimeoutMs = 15000;
		private const int MaxBackoffSec = 60;

		private readonly ClientSettings settings;
		private readonly string statusDirectory;
		private readonly object sync = new object();
		private volatile bool stopping = false;
		private string connectUrl;
		private byte[] keyD, keyX, keyY;
		private string publicKey;

		private int desiredCount = 1;
		private DateTime blockedUntilUtc = DateTime.MinValue;
		private readonly Thread[] workers = new Thread[MaxConnections];
		private readonly TunnelSocket[] sockets = new TunnelSocket[MaxConnections];
		private Timer statusTimer;
		private readonly Random random = new Random();

		// Status
		private string configurationError;
		private string tunnelName;
		private string serverVersion;
		private string latestClientVersion;
		private DateTime? lastConnected;
		private string lastError;
		private DateTime? lastErrorTime;
		private string rejectCode;
		private string rejectMessage;
		private string requiredClientVersion;
		private long historicBytesSent;
		private long historicBytesReceived;
		private string lastLoggedError;
		private DateTime lastLoggedErrorTime = DateTime.MinValue;

		/// <summary>
		/// Constructs a TunnelClientManager.
		/// </summary>
		/// <param name="settings">Settings, which must not be modified after being passed in.</param>
		/// <param name="statusDirectory">Directory where the status file should be written.</param>
		public TunnelClientManager(ClientSettings settings, string statusDirectory)
		{
			this.settings = settings;
			this.statusDirectory = statusDirectory;
		}

		#region Start / Stop
		/// <summary>
		/// Starts maintaining tunnel connections.
		/// </summary>
		public void Start()
		{
			try
			{
				connectUrl = ClientSettings.GetConnectUrl(settings.serverUrl);
				if (string.IsNullOrWhiteSpace(settings.secretKey))
					throw new Exception("The Secret Key is not configured.");
				TunnelProtocol.ParseSecretKey(settings.secretKey, out keyD, out keyX, out keyY);
				publicKey = TunnelProtocol.BuildPublicKey(keyX, keyY);
				Sign(new byte[] { 1, 2, 3 }); // Validate that the key can be loaded.
			}
			catch (Exception ex)
			{
				configurationError = ex.Message;
				Logger.Info("WebProxy Tunnel Client is not configured correctly: " + ex.Message);
			}
			if (settings.acceptAnyCertificate)
				Logger.Info("WARNING: The WebProxy Tunnel Client is configured to accept any server certificate.  This is unsafe.");
			statusTimer = new Timer(_ => WriteStatus(), null, 0, 3000);
			if (configurationError != null)
				return;
			Logger.Info("WebProxy Tunnel Client connecting to " + connectUrl + (settings.allowRemoteHosts ? " (remote hosts are allowed)" : " (only local connections are allowed)"));
			lock (sync)
				EnsureWorkers();
		}
		/// <summary>
		/// Closes all tunnel connections and stops the worker threads.
		/// </summary>
		public void Stop()
		{
			TunnelSocket[] all;
			Thread[] threads;
			lock (sync)
			{
				stopping = true;
				Monitor.PulseAll(sync);
				all = sockets.Where(s => s != null).ToArray();
				threads = workers.Where(t => t != null).ToArray();
			}
			foreach (TunnelSocket s in all)
				s.Close("The tunnel client is stopping.");
			DateTime deadline = DateTime.UtcNow.AddSeconds(5);
			foreach (Thread t in threads)
			{
				int remaining = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
				t.Join(remaining);
			}
			statusTimer?.Dispose();
			WriteStatus();
		}
		/// <summary>
		/// Starts a worker thread for each connection index below <see cref="desiredCount"/> that does not have one.  Call only while holding <see cref="sync"/>.
		/// </summary>
		private void EnsureWorkers()
		{
			if (stopping)
				return;
			for (int i = 0; i < desiredCount; i++)
			{
				if (workers[i] == null)
				{
					Thread t = new Thread(WorkerLoop);
					t.IsBackground = true;
					t.Name = "Tunnel Connection " + (i + 1);
					workers[i] = t;
					t.Start(i);
				}
			}
		}
		#endregion

		#region Connection workers
		private void WorkerLoop(object state)
		{
			int i = (int)state;
			int failures = 0;
			try
			{
				while (!stopping)
				{
					lock (sync)
					{
						if (stopping || i >= desiredCount)
							return;
						TimeSpan blocked = blockedUntilUtc - DateTime.UtcNow;
						if (blocked > TimeSpan.Zero)
						{
							Monitor.Wait(sync, blocked < TimeSpan.FromSeconds(10) ? blocked : TimeSpan.FromSeconds(10));
							continue;
						}
					}
					DateTime started = DateTime.UtcNow;
					bool welcomed = false;
					try
					{
						welcomed = RunConnection(i);
					}
					catch (Exception ex)
					{
						if (!stopping)
							RecordError(i, ex);
					}
					if (stopping)
						return;
					// A connection which was established and lasted a while is reconnected quickly.  Repeated failures back off exponentially.
					if (welcomed && DateTime.UtcNow - started > TimeSpan.FromSeconds(60))
						failures = 0;
					else
						failures++;
					int delayMs;
					if (failures == 0)
						delayMs = 1000;
					else
						delayMs = Math.Min(MaxBackoffSec, 1 << Math.Min(failures, 6)) * 1000;
					lock (sync)
					{
						delayMs += random.Next(0, delayMs / 4 + 1);
						DateTime wakeAt = DateTime.UtcNow.AddMilliseconds(delayMs);
						while (!stopping && i < desiredCount)
						{
							TimeSpan remaining = wakeAt - DateTime.UtcNow;
							if (remaining <= TimeSpan.Zero)
								break;
							Monitor.Wait(sync, remaining);
						}
					}
				}
			}
			finally
			{
				lock (sync)
				{
					if (workers[i] == Thread.CurrentThread)
						workers[i] = null;
				}
			}
		}
		/// <summary>
		/// Connects, performs the handshake, and serves the tunnel connection until it closes.  Returns true if the handshake succeeded.
		/// </summary>
		private bool RunConnection(int i)
		{
			WebSocketClient ws = new WebSocketClient(connectUrl, settings.acceptAnyCertificate, ConnectTimeoutMs, TunnelProtocol.HandshakeTimeoutMs);
			TunnelSocket sock = new TunnelSocket(ws, false, "Tunnel connection " + (i + 1));
			sock.OpenHandler = HandleOpenAsync;
			sock.ControlMessageReceived += (type, obj) => OnControlMessage(type, obj);
			lock (sync)
			{
				if (stopping)
				{
					try { ws.tcpClient?.Close(); } catch { }
					return false;
				}
				sockets[i] = sock;
			}
			bool welcomed = false;
			try
			{
				sock.Start();

				// HELLO
				sock.SendControlMessage(new HelloMessage()
				{
					protocol = TunnelProtocol.ProtocolVersion,
					minProtocol = TunnelProtocol.MinProtocolVersion,
					clientVersion = ClientVersion,
					machineName = Environment.MachineName,
					publicKey = publicKey,
					auth = new string[] { TunnelProtocol.AuthMechanism_EcdsaP256Sha256 }
				});

				// CHALLENGE
				JObject obj;
				string type = TunnelProtocol.GetMessageType(sock.ReceiveTextAsync(TunnelProtocol.HandshakeTimeoutMs).GetAwaiter().GetResult(), out obj);
				if (type == "reject")
				{
					HandleReject(obj.ToObject<RejectMessage>());
					return false;
				}
				if (type != "challenge")
					throw new Exception("Protocol error: Expected a \"challenge\" message from the server, but got \"" + type + "\".");
				ChallengeMessage challenge = obj.ToObject<ChallengeMessage>();
				if (challenge.auth != TunnelProtocol.AuthMechanism_EcdsaP256Sha256 || string.IsNullOrEmpty(challenge.nonce))
					throw new Exception("Protocol error: The server requested an unsupported authentication mechanism \"" + challenge.auth + "\".");

				// AUTH
				byte[] signature = Sign(TunnelProtocol.GetAuthSignedData(challenge.nonce, publicKey));
				sock.SendControlMessage(new AuthMessage() { signature = TunnelProtocol.Base64UrlEncode(signature) });

				// WELCOME
				type = TunnelProtocol.GetMessageType(sock.ReceiveTextAsync(TunnelProtocol.HandshakeTimeoutMs).GetAwaiter().GetResult(), out obj);
				if (type == "reject")
				{
					HandleReject(obj.ToObject<RejectMessage>());
					return false;
				}
				if (type != "welcome")
					throw new Exception("Protocol error: Expected a \"welcome\" message from the server, but got \"" + type + "\".");
				WelcomeMessage welcome = obj.ToObject<WelcomeMessage>();
				welcomed = true;
				OnWelcome(i, welcome, challenge.serverVersion);

				sock.Closed.Wait();
				if (!stopping)
					Logger.Info("Tunnel connection " + (i + 1) + " closed: " + sock.CloseReason);
				return true;
			}
			finally
			{
				sock.Close(stopping ? "The tunnel client is stopping." : "Connection ended.");
				lock (sync)
				{
					if (sockets[i] == sock)
						sockets[i] = null;
					historicBytesSent += sock.BytesSent;
					historicBytesReceived += sock.BytesReceived;
					if (welcomed)
						lastConnected = DateTime.Now;
				}
			}
		}
		private void OnWelcome(int i, WelcomeMessage welcome, string serverVersion)
		{
			lock (sync)
			{
				tunnelName = welcome.tunnelName;
				this.serverVersion = serverVersion;
				latestClientVersion = welcome.latestClientVersion;
				lastConnected = DateTime.Now;
				lastError = null;
				lastErrorTime = null;
				rejectCode = null;
				rejectMessage = null;
				requiredClientVersion = null;
				lastLoggedError = null;
			}
			Logger.Info("Tunnel connection " + (i + 1) + " established to " + connectUrl + " (tunnel \"" + welcome.tunnelName + "\", WebProxy " + serverVersion + ").");
			if (!string.IsNullOrEmpty(welcome.latestClientVersion) && IsNewerVersion(welcome.latestClientVersion, ClientVersion) && i == 0)
				Logger.Info("A newer version of the WebProxy Tunnel Client is available: " + welcome.latestClientVersion);
			SetDesiredCount(welcome.connectionCount);
		}
		/// <summary>
		/// Called on a WebSocket reading thread when a control message arrives after the handshake.  Must not block.
		/// </summary>
		private void OnControlMessage(string type, JObject obj)
		{
			try
			{
				if (type == "config")
					SetDesiredCount(obj.ToObject<ConfigMessage>().connectionCount);
				else if (type == "reject")
					HandleReject(obj.ToObject<RejectMessage>());
				// Unknown message types are ignored for forward compatibility.
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Error handling tunnel control message \"" + type + "\"");
			}
		}
		private void SetDesiredCount(int count)
		{
			if (count < 1)
				count = 1;
			if (count > MaxConnections)
				count = MaxConnections;
			List<TunnelSocket> toClose = new List<TunnelSocket>();
			lock (sync)
			{
				if (desiredCount == count)
					return;
				desiredCount = count;
				for (int i = count; i < MaxConnections; i++)
					if (sockets[i] != null)
						toClose.Add(sockets[i]);
				EnsureWorkers();
				Monitor.PulseAll(sync);
			}
			foreach (TunnelSocket s in toClose)
				s.Close("The server reduced the number of tunnel connections.");
		}
		/// <summary>
		/// Handles a rejection from the server: all connections are closed, and no connection is attempted until the server-specified delay has elapsed.  The client is never disabled permanently.
		/// </summary>
		private void HandleReject(RejectMessage reject)
		{
			int retryAfterSec = Math.Max(5, Math.Min(reject.retryAfterSec, 86400));
			TunnelSocket[] all;
			lock (sync)
			{
				DateTime until = DateTime.UtcNow.AddSeconds(retryAfterSec);
				if (until > blockedUntilUtc)
					blockedUntilUtc = until;
				rejectCode = reject.code;
				rejectMessage = reject.message;
				requiredClientVersion = reject.requiredClientVersion;
				lastError = "Rejected by server (" + reject.code + "): " + reject.message;
				lastErrorTime = DateTime.Now;
				all = sockets.Where(s => s != null).ToArray();
			}
			string msg = "The WebProxy server rejected this tunnel client (" + reject.code + "): " + reject.message;
			if (!string.IsNullOrEmpty(reject.requiredClientVersion))
				msg += "  The WebProxy Tunnel Client must be updated to version " + reject.requiredClientVersion + " or newer.";
			msg += "  Will try again in " + TimeSpan.FromSeconds(retryAfterSec) + ".";
			LogErrorThrottled(msg);
			foreach (TunnelSocket s in all)
				s.Close("Rejected by server: " + reject.code);
		}
		private void RecordError(int i, Exception ex)
		{
			string msg = ex.FlattenMessages();
			lock (sync)
			{
				lastError = msg;
				lastErrorTime = DateTime.Now;
			}
			LogErrorThrottled("Tunnel connection " + (i + 1) + " failed: " + msg);
		}
		private void LogErrorThrottled(string msg)
		{
			lock (sync)
			{
				if (msg == lastLoggedError && DateTime.UtcNow - lastLoggedErrorTime < TimeSpan.FromMinutes(10))
					return;
				lastLoggedError = msg;
				lastLoggedErrorTime = DateTime.UtcNow;
			}
			Logger.Info(msg);
		}
		#endregion

		#region Authentication
		/// <summary>
		/// Signs data with the tunnel's private key using ECDSA P-256 with SHA-256, returning a 64 byte IEEE P1363 (r||s) signature.
		/// </summary>
		private byte[] Sign(byte[] data)
		{
			// BCRYPT_ECCKEY_BLOB: { ULONG dwMagic; ULONG cbKey; } followed by X, Y, d.
			byte[] blob = new byte[8 + 96];
			WriteUInt32LE(0x32534345, blob, 0); // BCRYPT_ECDSA_PRIVATE_P256_MAGIC ("ECS2")
			WriteUInt32LE(32, blob, 4);
			Buffer.BlockCopy(keyX, 0, blob, 8, 32);
			Buffer.BlockCopy(keyY, 0, blob, 40, 32);
			Buffer.BlockCopy(keyD, 0, blob, 72, 32);
			try
			{
				using (CngKey key = CngKey.Import(blob, CngKeyBlobFormat.EccPrivateBlob))
				using (ECDsaCng ecdsa = new ECDsaCng(key))
				{
					ecdsa.HashAlgorithm = CngAlgorithm.Sha256;
					return ecdsa.SignData(data); // CNG produces the IEEE P1363 format.
				}
			}
			finally
			{
				Array.Clear(blob, 0, blob.Length);
			}
		}
		private static void WriteUInt32LE(uint value, byte[] buf, int offset)
		{
			buf[offset] = (byte)value;
			buf[offset + 1] = (byte)(value >> 8);
			buf[offset + 2] = (byte)(value >> 16);
			buf[offset + 3] = (byte)(value >> 24);
		}
		#endregion

		#region Tunneled connections
		/// <summary>
		/// Handles the server's request to open a TCP connection.
		/// </summary>
		private async Task HandleOpenAsync(TunnelStream stream, OpenRequest request)
		{
			TcpClient tcp = null;
			try
			{
				int timeoutMs = request.timeoutMs <= 0 ? 10000 : Math.Max(500, Math.Min(request.timeoutMs, 60000));
				DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
				IPAddress[] addresses;
				try
				{
					addresses = await ResolveAsync(request.host).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					stream.RejectOpen("dns_failed", "The tunnel client could not resolve \"" + request.host + "\": " + ex.Message);
					return;
				}
				if (!settings.allowRemoteHosts)
				{
					addresses = addresses.Where(IsLocalAddress).ToArray();
					if (addresses.Length == 0)
					{
						string msg = "Refused a connection to \"" + request.host + ":" + request.port + "\" because it is not on this computer.  To allow the tunnel to reach other computers, enable \"Allow connections to remote hosts\" in the WebProxy Tunnel Client configuration.";
						LogErrorThrottled(msg);
						stream.RejectOpen("forbidden", msg);
						return;
					}
				}
				Exception lastException = null;
				foreach (IPAddress ip in addresses)
				{
					int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
					if (remaining <= 0)
					{
						lastException = new TimeoutException();
						break;
					}
					TcpClient c = new TcpClient(ip.AddressFamily);
					c.NoDelay = true;
					Task connectTask = c.ConnectAsync(ip, request.port);
					if (await Task.WhenAny(connectTask, Task.Delay(remaining)).ConfigureAwait(false) != connectTask)
					{
						c.Close();
						ObserveException(connectTask);
						lastException = new TimeoutException();
						continue;
					}
					try
					{
						await connectTask.ConfigureAwait(false);
						tcp = c;
						break;
					}
					catch (Exception ex)
					{
						c.Close();
						lastException = ex;
					}
				}
				if (tcp == null)
				{
					if (lastException is TimeoutException)
						stream.RejectOpen("timeout", "The tunnel client timed out connecting to " + request.host + ":" + request.port + ".");
					else
						stream.RejectOpen("connect_failed", "The tunnel client could not connect to " + request.host + ":" + request.port + ": " + (lastException?.Message ?? "unknown error"));
					return;
				}
				stream.AcceptOpen();
				await PumpAsync(stream, tcp).ConfigureAwait(false);
			}
			finally
			{
				try { tcp?.Close(); } catch { }
				stream.Dispose();
			}
		}
		private static void ObserveException(Task t)
		{
			t.ContinueWith(x => { Exception ignored = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
		}
		private static async Task<IPAddress[]> ResolveAsync(string host)
		{
			IPAddress ip;
			if (IPAddress.TryParse(host.Trim('[', ']'), out ip))
				return new IPAddress[] { ip };
			IPAddress[] addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
			// Prefer IPv4, which is more commonly listened on by local software.
			return addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
		}
		private static readonly object localAddressLock = new object();
		private static HashSet<string> localAddresses;
		private static DateTime localAddressesExpire = DateTime.MinValue;
		/// <summary>
		/// Returns true if the address is a loopback address or is assigned to one of this computer's network interfaces.
		/// </summary>
		private static bool IsLocalAddress(IPAddress ip)
		{
			if (ip.IsIPv4MappedToIPv6)
				ip = ip.MapToIPv4();
			if (IPAddress.IsLoopback(ip))
				return true;
			lock (localAddressLock)
			{
				if (localAddresses == null || DateTime.UtcNow > localAddressesExpire)
				{
					HashSet<string> set = new HashSet<string>();
					try
					{
						foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
							foreach (UnicastIPAddressInformation a in ni.GetIPProperties().UnicastAddresses)
								set.Add(Convert.ToBase64String(a.Address.GetAddressBytes()));
					}
					catch (Exception ex)
					{
						Logger.Debug(ex, "Failed to enumerate local IP addresses");
					}
					localAddresses = set;
					localAddressesExpire = DateTime.UtcNow.AddSeconds(30);
				}
				return localAddresses.Contains(Convert.ToBase64String(ip.GetAddressBytes()));
			}
		}
		/// <summary>
		/// Copies data in both directions between the tunnel stream and the TCP connection until both directions are finished or either fails.
		/// </summary>
		private static async Task PumpAsync(TunnelStream stream, TcpClient tcp)
		{
			NetworkStream ns = tcp.GetStream();
			Task up = CopyLocalToTunnelAsync(ns, stream);
			Task down = CopyTunnelToLocalAsync(stream, ns, tcp);
			Task first = await Task.WhenAny(up, down).ConfigureAwait(false);
			if (first.IsFaulted)
			{
				stream.CloseStream(first.Exception?.GetBaseException().Message);
				try { tcp.Close(); } catch { }
			}
			try
			{
				await Task.WhenAll(up, down).ConfigureAwait(false);
			}
			catch { }
		}
		private static async Task CopyLocalToTunnelAsync(NetworkStream ns, TunnelStream stream)
		{
			byte[] buffer = new byte[TunnelProtocol.MaxDataPayload];
			while (true)
			{
				int read = await ns.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
				if (read <= 0)
				{
					stream.ShutdownWrite();
					return;
				}
				await stream.WriteAsync(buffer, 0, read).ConfigureAwait(false);
			}
		}
		private static async Task CopyTunnelToLocalAsync(TunnelStream stream, NetworkStream ns, TcpClient tcp)
		{
			byte[] buffer = new byte[TunnelProtocol.MaxDataPayload];
			while (true)
			{
				int read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
				if (read <= 0)
				{
					if (stream.IsClosed)
						tcp.Close(); // The stream was closed (not just half-closed) by the server.
					else
						tcp.Client.Shutdown(SocketShutdown.Send);
					return;
				}
				await ns.WriteAsync(buffer, 0, read).ConfigureAwait(false);
			}
		}
		#endregion

		#region Status
		private void WriteStatus()
		{
			try
			{
				ClientStatus s = new ClientStatus();
				lock (sync)
				{
					TunnelSocket[] connected = sockets.Where(x => x != null && !x.IsClosed).ToArray();
					s.connectedCount = connected.Length;
					s.desiredCount = desiredCount;
					s.activeStreams = connected.Sum(x => x.ActiveStreamCount);
					s.bytesSent = historicBytesSent + sockets.Where(x => x != null).Sum(x => x.BytesSent);
					s.bytesReceived = historicBytesReceived + sockets.Where(x => x != null).Sum(x => x.BytesReceived);
					s.tunnelName = tunnelName;
					s.serverVersion = serverVersion;
					s.clientVersion = ClientVersion;
					s.latestClientVersion = latestClientVersion;
					s.lastConnected = lastConnected;
					s.lastError = configurationError ?? lastError;
					s.lastErrorTime = lastErrorTime;
					s.rejectCode = rejectCode;
					s.rejectMessage = rejectMessage;
					s.requiredClientVersion = requiredClientVersion;
					if (blockedUntilUtc > DateTime.UtcNow)
						s.retryAfter = blockedUntilUtc.ToLocalTime();
					if (stopping)
						s.state = "Stopped";
					else if (configurationError != null)
						s.state = "Not Configured";
					else if (blockedUntilUtc > DateTime.UtcNow)
						s.state = "Waiting (rejected by server)";
					else if (s.connectedCount > 0)
						s.state = "Connected";
					else
						s.state = "Connecting";
				}
				s.updated = DateTime.Now;
				s.Save(statusDirectory);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Failed to write tunnel client status");
			}
		}
		#endregion

		#region Versions
		private static string GetClientVersion()
		{
			Version v = Assembly.GetExecutingAssembly().GetName().Version;
			return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
		}
		/// <summary>
		/// Returns true if version <paramref name="a"/> is newer than version <paramref name="b"/>.
		/// </summary>
		public static bool IsNewerVersion(string a, string b)
		{
			Version va, vb;
			if (!Version.TryParse(a ?? "", out va) || !Version.TryParse(b ?? "", out vb))
				return false;
			return va > vb;
		}
		#endregion
	}
}
