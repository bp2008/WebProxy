using BPUtil;
using BPUtil.SimpleHttp;
using BPUtil.SimpleHttp.WebSockets;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace WebProxy.Tunnel
{
	/// <summary>
	/// Server-side management of tunnels: accepts and authenticates tunnel client connections, opens tunneled streams, and tracks status for the dashboard.
	/// </summary>
	public static class TunnelManager
	{
		/// <summary>
		/// Tunnel clients older than this version are rejected and told to update.
		/// </summary>
		public const string MinimumClientVersion = "1.0.0";
		/// <summary>
		/// The newest tunnel client version that this WebProxy release knows about.  Older clients are shown as having an update available.
		/// </summary>
		public const string LatestClientVersion = "1.0.0";
		/// <summary>
		/// Clients rejected because they need an update are told to wait this long before trying again.
		/// </summary>
		private const int UpdateRequiredRetryAfterSec = 3600;
		/// <summary>
		/// Clients rejected because of an unrecognized key or failed authentication are told to wait this long before trying again.
		/// </summary>
		private const int AuthFailureRetryAfterSec = 300;
		/// <summary>
		/// Clients disconnected because their tunnel was deleted or its key changed are told to wait this long before trying again.
		/// </summary>
		private const int RevokedRetryAfterSec = 60;

		private static readonly object runtimesLock = new object();
		/// <summary>
		/// Tunnel runtime state keyed by tunnel name (case-insensitive).
		/// </summary>
		private static Dictionary<string, TunnelRuntime> runtimesByName = new Dictionary<string, TunnelRuntime>(StringComparer.OrdinalIgnoreCase);
		private static readonly List<UnknownClientAttempt> unknownClientAttempts = new List<UnknownClientAttempt>();
		private static Timer rateTimer = new Timer(OnRateTimer, null, 2000, 2000);
		private static TunnelStateFile stateFile = LoadStateFile();

		#region Settings
		/// <summary>
		/// Applies tunnel configuration changes.  Connections belonging to tunnels that were removed (or whose key changed) are disconnected.
		/// </summary>
		/// <param name="s">The new settings.</param>
		public static void OnSettingsChanged(Settings s)
		{
			List<TunnelRuntime> revoked = new List<TunnelRuntime>();
			List<TunnelRuntime> countChanged = new List<TunnelRuntime>();
			lock (runtimesLock)
			{
				Dictionary<string, TunnelRuntime> newMap = new Dictionary<string, TunnelRuntime>(StringComparer.OrdinalIgnoreCase);
				foreach (TunnelConfig tc in s.tunnels ?? new List<TunnelConfig>())
				{
					if (string.IsNullOrWhiteSpace(tc?.name))
						continue;
					TunnelRuntime rt;
					if (runtimesByName.TryGetValue(tc.name, out rt) && rt.PublicKey == tc.publicKey)
					{
						if (rt.ConnectionCount != tc.connectionCount)
						{
							rt.ConnectionCount = tc.connectionCount;
							countChanged.Add(rt);
						}
						rt.Name = tc.name;
					}
					else
					{
						if (rt != null)
							revoked.Add(rt);
						rt = new TunnelRuntime(tc.name, tc.publicKey, tc.connectionCount);
						stateFile.Restore(rt);
					}
					newMap[tc.name] = rt;
				}
				foreach (TunnelRuntime old in runtimesByName.Values)
				{
					if (!newMap.TryGetValue(old.Name, out TunnelRuntime replacement) || replacement != old)
					{
						if (!revoked.Contains(old))
							revoked.Add(old);
					}
				}
				runtimesByName = newMap;
			}
			foreach (TunnelRuntime rt in revoked)
			{
				foreach (ServerTunnelConnection c in rt.GetConnections())
					Reject(c.Socket, RejectCodes.Revoked, "The tunnel was removed or its key was changed on the server.", RevokedRetryAfterSec, null);
			}
			foreach (TunnelRuntime rt in countChanged)
			{
				foreach (ServerTunnelConnection c in rt.GetConnections())
					c.Socket.SendControlMessage(new ConfigMessage() { connectionCount = rt.ConnectionCount });
			}
		}
		/// <summary>
		/// Closes all tunnel connections.  Call when the service is stopping.
		/// </summary>
		public static void Shutdown()
		{
			TunnelRuntime[] all;
			lock (runtimesLock)
				all = runtimesByName.Values.ToArray();
			foreach (TunnelRuntime rt in all)
				foreach (ServerTunnelConnection c in rt.GetConnections())
					c.Socket.Close("WebProxy is shutting down.");
		}
		private static TunnelRuntime GetRuntimeByName(string name)
		{
			lock (runtimesLock)
			{
				runtimesByName.TryGetValue(name ?? "", out TunnelRuntime rt);
				return rt;
			}
		}
		private static TunnelRuntime GetRuntimeByPublicKey(string publicKey)
		{
			if (string.IsNullOrWhiteSpace(publicKey))
				return null;
			lock (runtimesLock)
				return runtimesByName.Values.FirstOrDefault(rt => rt.PublicKey == publicKey);
		}
		#endregion

		#region Opening Streams
		/// <summary>
		/// Returns true if the named tunnel currently has at least one connected tunnel client connection.
		/// </summary>
		/// <param name="tunnelName">Tunnel name.</param>
		public static bool IsConnected(string tunnelName)
		{
			TunnelRuntime rt = GetRuntimeByName(tunnelName);
			return rt != null && rt.GetConnections().Any(c => !c.Socket.IsClosed);
		}
		/// <summary>
		/// Opens a TCP connection through the named tunnel.
		/// </summary>
		/// <param name="tunnelName">Name of the tunnel.</param>
		/// <param name="host">Destination host, as seen by the tunnel client.</param>
		/// <param name="port">Destination port.</param>
		/// <param name="timeoutMs">Connect timeout which the tunnel client should use.</param>
		/// <param name="cancellationToken">Cancellation Token.</param>
		/// <returns>A stream connected to the destination.</returns>
		/// <exception cref="TunnelOpenFailedException">If the stream could not be opened.</exception>
		public static async Task<Stream> OpenStreamAsync(string tunnelName, string host, int port, int timeoutMs, CancellationToken cancellationToken)
		{
			TunnelRuntime rt = GetRuntimeByName(tunnelName);
			if (rt == null)
				throw new TunnelOpenFailedException("unknown_tunnel", "Tunnel \"" + tunnelName + "\" is not configured.");
			ServerTunnelConnection connection = rt.ChooseConnection();
			if (connection == null)
				throw new TunnelOpenFailedException("not_connected", "Tunnel \"" + tunnelName + "\" is not connected.");
			return await connection.Socket.OpenStreamAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
		}
		#endregion

		#region Accepting Tunnel Connections
		/// <summary>
		/// Handles a request to an Exitpoint of type <see cref="ExitpointType.TunnelServer"/>.  If the request is a valid tunnel connection, this method does not return until the tunnel connection is closed.
		/// </summary>
		/// <param name="p">HttpProcessor handling the request.</param>
		/// <param name="cancellationToken">Cancellation Token which is canceled when the server is stopping.</param>
		public static async Task HandleTunnelRequestAsync(HttpProcessor p, CancellationToken cancellationToken)
		{
			if (!p.secure_https)
			{
				p.Response.Simple("403 Forbidden", "WebProxy tunnel connections require HTTPS.");
				return;
			}
			if (!WebSocket.IsWebSocketRequest(p))
			{
				p.Response.Simple("400 Bad Request", "This is a WebProxy Tunnel Server endpoint.  Only WebProxy Tunnel Clients can connect here.");
				return;
			}
			string remoteIp = p.RemoteIPAddressStr;
			WebSocket ws = new WebSocket(p);
			TunnelSocket socket = new TunnelSocket(ws, true, "Tunnel from " + remoteIp);
			socket.Start();
			using (cancellationToken.Register(() => socket.Close("WebProxy is shutting down.")))
			{
				ServerTunnelConnection connection = null;
				TunnelRuntime rt = null;
				try
				{
					try
					{
						rt = await HandshakeAsync(socket, remoteIp).ConfigureAwait(false);
					}
					catch (Exception ex)
					{
						if (!HttpProcessor.IsOrdinaryDisconnectException(ex) && !(ex is TimeoutException) && !(ex is IOException))
							WebProxyService.ReportError(ex, "Tunnel handshake failed for client " + remoteIp);
						socket.Close("Handshake failed: " + ex.Message);
						rt = null;
					}
					if (rt == null)
					{
						await socket.Closed.ConfigureAwait(false);
						return;
					}
					connection = socket.Tag as ServerTunnelConnection;
					await socket.Closed.ConfigureAwait(false);
				}
				finally
				{
					if (rt != null && connection != null)
					{
						rt.RemoveConnection(connection);
						Logger.Info("Tunnel \"" + rt.Name + "\" connection from " + remoteIp + " closed: " + socket.CloseReason);
					}
				}
			}
		}
		/// <summary>
		/// Performs the server side of the tunnel handshake.  Returns the TunnelRuntime the connection was added to, or null if the client was rejected (in which case the socket is already closing).
		/// </summary>
		private static async Task<TunnelRuntime> HandshakeAsync(TunnelSocket socket, string remoteIp)
		{
			// HELLO
			string helloJson = await socket.ReceiveTextAsync(TunnelProtocol.HandshakeTimeoutMs).ConfigureAwait(false);
			string type = TunnelProtocol.GetMessageType(helloJson, out JObject helloObj);
			if (type != "hello")
			{
				Reject(socket, RejectCodes.ProtocolError, "Expected a \"hello\" message.", AuthFailureRetryAfterSec, null);
				return null;
			}
			HelloMessage hello = helloObj.ToObject<HelloMessage>();
			TunnelRuntime rt = GetRuntimeByPublicKey(hello.publicKey);

			// Protocol and version checks.
			string rejectCode = null;
			string rejectMessage = null;
			string requiredClientVersion = null;
			if (hello.protocol < TunnelProtocol.MinProtocolVersion || !IsVersionAtLeast(hello.clientVersion, MinimumClientVersion))
			{
				rejectCode = RejectCodes.ClientUpdateRequired;
				requiredClientVersion = MinimumClientVersion;
				rejectMessage = "This tunnel client (version " + hello.clientVersion + ", protocol " + hello.protocol + ") is too old for this WebProxy server (version " + Globals.AssemblyVersion + ").  Please update the tunnel client to version " + LatestClientVersion + " or newer.";
			}
			else if (hello.minProtocol > TunnelProtocol.ProtocolVersion || hello.auth == null || !hello.auth.Contains(TunnelProtocol.AuthMechanism_EcdsaP256Sha256))
			{
				rejectCode = RejectCodes.ServerUpdateRequired;
				rejectMessage = "This tunnel client (version " + hello.clientVersion + ") requires a newer version of WebProxy than " + Globals.AssemblyVersion + ".";
			}
			if (rt != null)
				rt.RecordAttempt(hello, remoteIp);
			if (rejectCode != null)
			{
				if (rt != null)
					rt.RecordRejection(rejectCode, rejectMessage, requiredClientVersion);
				Logger.Info("Tunnel client " + remoteIp + " rejected (" + rejectCode + "): " + rejectMessage);
				Reject(socket, rejectCode, rejectMessage, UpdateRequiredRetryAfterSec, requiredClientVersion);
				return null;
			}
			if (rt == null)
			{
				RecordUnknownClient(hello, remoteIp);
				Logger.Info("Tunnel client " + remoteIp + " (" + hello.machineName + ") rejected because its key is not configured on this server.");
				Reject(socket, RejectCodes.UnknownKey, "This tunnel client's key is not configured on the WebProxy server.  Please check that the secret key was entered correctly.", AuthFailureRetryAfterSec, null);
				return null;
			}

			int protocol = Math.Min(hello.protocol, TunnelProtocol.ProtocolVersion);

			// CHALLENGE
			string nonce = TunnelProtocol.Base64UrlEncode(ByteUtil.GenerateRandomBytes(32));
			socket.SendControlMessage(new ChallengeMessage()
			{
				protocol = protocol,
				auth = TunnelProtocol.AuthMechanism_EcdsaP256Sha256,
				nonce = nonce,
				serverVersion = Globals.AssemblyVersion
			});

			// AUTH
			string authJson = await socket.ReceiveTextAsync(TunnelProtocol.HandshakeTimeoutMs).ConfigureAwait(false);
			type = TunnelProtocol.GetMessageType(authJson, out JObject authObj);
			if (type != "auth")
			{
				Reject(socket, RejectCodes.ProtocolError, "Expected an \"auth\" message.", AuthFailureRetryAfterSec, null);
				return null;
			}
			AuthMessage auth = authObj.ToObject<AuthMessage>();
			if (!VerifySignature(rt.PublicKey, nonce, auth.signature))
			{
				rt.RecordRejection(RejectCodes.AuthFailed, "Signature verification failed.", null);
				Logger.Info("Tunnel \"" + rt.Name + "\" client " + remoteIp + " failed authentication.");
				Reject(socket, RejectCodes.AuthFailed, "Authentication failed.", AuthFailureRetryAfterSec, null);
				return null;
			}

			// The tunnel may have been removed or rekeyed while we were waiting for the client.
			if (GetRuntimeByName(rt.Name) != rt)
			{
				Reject(socket, RejectCodes.Revoked, "The tunnel was removed or its key was changed on the server.", RevokedRetryAfterSec, null);
				return null;
			}

			// WELCOME
			ServerTunnelConnection connection = new ServerTunnelConnection(socket, remoteIp, hello, protocol);
			socket.Tag = connection;
			socket.EnableMultiplexing();
			socket.SendControlMessage(new WelcomeMessage()
			{
				protocol = protocol,
				tunnelName = rt.Name,
				connectionCount = rt.ConnectionCount,
				latestClientVersion = LatestClientVersion
			});
			rt.AddConnection(connection);
			stateFile.Update(rt);
			Logger.Info("Tunnel \"" + rt.Name + "\" connected from " + remoteIp + " (" + hello.machineName + ", client version " + hello.clientVersion + ").");
			return rt;
		}
		private static void Reject(TunnelSocket socket, string code, string message, int retryAfterSec, string requiredClientVersion)
		{
			socket.SendControlMessage(new RejectMessage()
			{
				code = code,
				message = message,
				retryAfterSec = retryAfterSec,
				requiredClientVersion = requiredClientVersion
			});
			socket.Close("Rejected: " + code);
		}
		/// <summary>
		/// Verifies an authentication signature.
		/// </summary>
		/// <param name="publicKey">Public key string.</param>
		/// <param name="nonce">Nonce which was sent in the challenge.</param>
		/// <param name="signature">base64url signature from the client.</param>
		/// <returns></returns>
		public static bool VerifySignature(string publicKey, string nonce, string signature)
		{
			try
			{
				TunnelProtocol.ParsePublicKey(publicKey, out byte[] x, out byte[] y);
				byte[] sig = TunnelProtocol.Base64UrlDecode(signature ?? "");
				if (sig.Length != 64)
					return false;
				using (ECDsa ecdsa = ECDsa.Create(new ECParameters() { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint() { X = x, Y = y } }))
				{
					return ecdsa.VerifyData(TunnelProtocol.GetAuthSignedData(nonce, publicKey), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
				}
			}
			catch
			{
				return false;
			}
		}
		/// <summary>
		/// Generates a new tunnel key pair.
		/// </summary>
		/// <param name="publicKey">(Output) public key string, to be stored in the tunnel configuration.</param>
		/// <param name="secretKey">(Output) secret key string, to be entered into the tunnel client.</param>
		public static void GenerateKey(out string publicKey, out string secretKey)
		{
			using (ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
			{
				ECParameters parameters = ecdsa.ExportParameters(true);
				publicKey = TunnelProtocol.BuildPublicKey(parameters.Q.X, parameters.Q.Y);
				secretKey = TunnelProtocol.BuildSecretKey(parameters.D, parameters.Q.X, parameters.Q.Y);
			}
		}
		/// <summary>
		/// Returns true if <paramref name="version"/> is greater than or equal to <paramref name="minimum"/>.  Unparseable versions are considered too old.
		/// </summary>
		public static bool IsVersionAtLeast(string version, string minimum)
		{
			if (!Version.TryParse(version ?? "", out Version v))
				return false;
			if (!Version.TryParse(minimum, out Version min))
				return true;
			return Normalize(v) >= Normalize(min);
		}
		private static Version Normalize(Version v)
		{
			return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
		}
		private static void RecordUnknownClient(HelloMessage hello, string remoteIp)
		{
			lock (unknownClientAttempts)
			{
				unknownClientAttempts.RemoveAll(a => a.ip == remoteIp && a.publicKey == hello.publicKey);
				unknownClientAttempts.Add(new UnknownClientAttempt()
				{
					ip = remoteIp,
					machineName = hello.machineName,
					clientVersion = hello.clientVersion,
					publicKey = hello.publicKey,
					time = DateTime.Now
				});
				while (unknownClientAttempts.Count > 10)
					unknownClientAttempts.RemoveAt(0);
			}
		}
		#endregion

		#region Status
		private static void OnRateTimer(object state)
		{
			try
			{
				TunnelRuntime[] all;
				lock (runtimesLock)
					all = runtimesByName.Values.ToArray();
				foreach (TunnelRuntime rt in all)
					rt.UpdateRates();
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "TunnelManager.OnRateTimer");
			}
		}
		/// <summary>
		/// Gets status information about all configured tunnels for the dashboard.
		/// </summary>
		public static TunnelStatusReport GetStatus()
		{
			TunnelStatusReport report = new TunnelStatusReport();
			TunnelRuntime[] all;
			lock (runtimesLock)
				all = runtimesByName.Values.ToArray();
			report.tunnels = all.Select(rt => rt.GetStatus()).OrderBy(t => t.name, StringComparer.OrdinalIgnoreCase).ToArray();
			lock (unknownClientAttempts)
			{
				DateTime cutoff = DateTime.Now.AddHours(-1);
				report.unknownClients = unknownClientAttempts.Where(a => a.time > cutoff).Reverse().ToArray();
			}
			report.latestClientVersion = LatestClientVersion;
			report.minimumClientVersion = MinimumClientVersion;
			return report;
		}
		#endregion

		#region State File
		private static TunnelStateFile LoadStateFile()
		{
			TunnelStateFile f = new TunnelStateFile();
			try
			{
				f.Load();
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Failed to load TunnelState.json");
			}
			if (f.tunnels == null)
				f.tunnels = new Dictionary<string, TunnelPersistentState>();
			return f;
		}
		#endregion

		#region Nested Types
		private class TunnelRuntime
		{
			public string Name;
			public readonly string PublicKey;
			public int ConnectionCount;
			private readonly object sync = new object();
			private readonly List<ServerTunnelConnection> connections = new List<ServerTunnelConnection>();
			private int roundRobin = 0;

			// Status
			public DateTime? LastConnected;
			public DateTime? LastDisconnected;
			public string ClientVersion;
			public int ClientProtocol;
			public string MachineName;
			public string RemoteIp;
			public DateTime? LastRejectionTime;
			public string LastRejectionCode;
			public string LastRejectionMessage;
			public string RequiredClientVersion;
			private long historicBytesSent = 0;
			private long historicBytesReceived = 0;
			private long lastSampleSent = 0;
			private long lastSampleReceived = 0;
			private DateTime lastSampleTime = DateTime.UtcNow;
			private double rateSent = 0;
			private double rateReceived = 0;

			public TunnelRuntime(string name, string publicKey, int connectionCount)
			{
				Name = name;
				PublicKey = publicKey;
				ConnectionCount = connectionCount;
			}
			public ServerTunnelConnection[] GetConnections()
			{
				lock (sync)
					return connections.ToArray();
			}
			public ServerTunnelConnection ChooseConnection()
			{
				lock (sync)
				{
					ServerTunnelConnection[] open = connections.Where(c => !c.Socket.IsClosed).ToArray();
					if (open.Length == 0)
						return null;
					roundRobin = (roundRobin + 1) % open.Length;
					return open[roundRobin];
				}
			}
			public void AddConnection(ServerTunnelConnection c)
			{
				ServerTunnelConnection evict = null;
				lock (sync)
				{
					connections.Add(c);
					// Allow a small amount of slack beyond the configured count because a client which reconnects after a network interruption may arrive before we notice that its old connection is dead.  Beyond that, evict the oldest connection.
					if (connections.Count > ConnectionCount + 2)
					{
						evict = connections[0];
						connections.RemoveAt(0);
						historicBytesSent += evict.Socket.BytesSent;
						historicBytesReceived += evict.Socket.BytesReceived;
					}
					LastConnected = DateTime.Now;
					ClientVersion = c.ClientVersion;
					ClientProtocol = c.Protocol;
					MachineName = c.MachineName;
					RemoteIp = c.RemoteIp;
					LastRejectionTime = null;
					LastRejectionCode = null;
					LastRejectionMessage = null;
					RequiredClientVersion = null;
				}
				if (evict != null)
					evict.Socket.Close("Replaced by a newer connection.");
			}
			public void RemoveConnection(ServerTunnelConnection c)
			{
				lock (sync)
				{
					if (connections.Remove(c))
					{
						historicBytesSent += c.Socket.BytesSent;
						historicBytesReceived += c.Socket.BytesReceived;
					}
					if (connections.Count == 0)
						LastDisconnected = DateTime.Now;
				}
			}
			public void RecordAttempt(HelloMessage hello, string remoteIp)
			{
				lock (sync)
				{
					if (connections.Count == 0)
					{
						ClientVersion = hello.clientVersion;
						ClientProtocol = hello.protocol;
						MachineName = hello.machineName;
						RemoteIp = remoteIp;
					}
				}
			}
			public void RecordRejection(string code, string message, string requiredClientVersion)
			{
				lock (sync)
				{
					LastRejectionTime = DateTime.Now;
					LastRejectionCode = code;
					LastRejectionMessage = message;
					RequiredClientVersion = requiredClientVersion;
				}
			}
			public void UpdateRates()
			{
				lock (sync)
				{
					GetTotals(out long sent, out long received);
					DateTime now = DateTime.UtcNow;
					double seconds = (now - lastSampleTime).TotalSeconds;
					if (seconds > 0)
					{
						rateSent = Math.Max(0, sent - lastSampleSent) / seconds;
						rateReceived = Math.Max(0, received - lastSampleReceived) / seconds;
					}
					lastSampleSent = sent;
					lastSampleReceived = received;
					lastSampleTime = now;
				}
			}
			private void GetTotals(out long sent, out long received)
			{
				sent = historicBytesSent;
				received = historicBytesReceived;
				foreach (ServerTunnelConnection c in connections)
				{
					sent += c.Socket.BytesSent;
					received += c.Socket.BytesReceived;
				}
			}
			public TunnelStatus GetStatus()
			{
				lock (sync)
				{
					GetTotals(out long sent, out long received);
					TunnelStatus s = new TunnelStatus();
					s.name = Name;
					s.hasKey = !string.IsNullOrWhiteSpace(PublicKey);
					s.connected = connections.Any(c => !c.Socket.IsClosed);
					s.connectionCount = connections.Count(c => !c.Socket.IsClosed);
					s.desiredConnectionCount = ConnectionCount;
					s.activeStreams = connections.Sum(c => c.Socket.ActiveStreamCount);
					s.connectedSince = connections.Count > 0 ? connections.Min(c => c.ConnectedAt) : (DateTime?)null;
					s.lastConnected = LastConnected;
					s.lastDisconnected = LastDisconnected;
					s.clientVersion = ClientVersion;
					s.clientProtocol = ClientProtocol;
					s.machineName = MachineName;
					s.remoteIp = RemoteIp;
					s.bytesToClient = sent;
					s.bytesFromClient = received;
					s.bytesPerSecondToClient = Math.Round(rateSent);
					s.bytesPerSecondFromClient = Math.Round(rateReceived);
					s.lastRejectionTime = LastRejectionTime;
					s.lastRejectionCode = LastRejectionCode;
					s.lastRejectionMessage = LastRejectionMessage;
					if (!string.IsNullOrEmpty(RequiredClientVersion))
						s.updateRequiredVersion = RequiredClientVersion;
					else if (!string.IsNullOrEmpty(ClientVersion) && !IsVersionAtLeast(ClientVersion, MinimumClientVersion))
						s.updateRequiredVersion = MinimumClientVersion;
					if (!string.IsNullOrEmpty(ClientVersion) && !IsVersionAtLeast(ClientVersion, LatestClientVersion))
						s.updateAvailableVersion = LatestClientVersion;
					return s;
				}
			}
		}
		private class ServerTunnelConnection
		{
			public readonly TunnelSocket Socket;
			public readonly string RemoteIp;
			public readonly string ClientVersion;
			public readonly string MachineName;
			public readonly int Protocol;
			public readonly DateTime ConnectedAt = DateTime.Now;
			public ServerTunnelConnection(TunnelSocket socket, string remoteIp, HelloMessage hello, int protocol)
			{
				Socket = socket;
				RemoteIp = remoteIp;
				ClientVersion = hello.clientVersion;
				MachineName = hello.machineName;
				Protocol = protocol;
			}
		}
		/// <summary>
		/// Persists a small amount of tunnel status across service restarts.
		/// </summary>
		private class TunnelStateFile : SerializableObjectJson
		{
			public Dictionary<string, TunnelPersistentState> tunnels = new Dictionary<string, TunnelPersistentState>();
			private readonly object saveLock = new object();

			public override string GetDefaultFilePath()
			{
				return "TunnelState.json";
			}
			protected override SerializableObjectJson DeserializeFromJson(string str)
			{
				return JsonConvert.DeserializeObject<TunnelStateFile>(str);
			}
			protected override string SerializeToJson(object obj)
			{
				return JsonConvert.SerializeObject(obj, Formatting.Indented);
			}
			public void Restore(TunnelRuntime rt)
			{
				lock (saveLock)
				{
					if (tunnels.TryGetValue(rt.PublicKey ?? "", out TunnelPersistentState state))
					{
						rt.LastConnected = state.lastConnected;
						rt.LastDisconnected = state.lastConnected;
						rt.ClientVersion = state.clientVersion;
						rt.MachineName = state.machineName;
						rt.RemoteIp = state.remoteIp;
					}
				}
			}
			public void Update(TunnelRuntime rt)
			{
				if (string.IsNullOrWhiteSpace(rt.PublicKey))
					return;
				_ = Task.Run(() =>
				{
					try
					{
						lock (saveLock)
						{
							tunnels[rt.PublicKey] = new TunnelPersistentState()
							{
								lastConnected = rt.LastConnected,
								clientVersion = rt.ClientVersion,
								machineName = rt.MachineName,
								remoteIp = rt.RemoteIp
							};
							// Forget tunnels which no longer exist.
							HashSet<string> validKeys;
							lock (runtimesLock)
								validKeys = new HashSet<string>(runtimesByName.Values.Select(r => r.PublicKey ?? ""));
							foreach (string key in tunnels.Keys.ToArray())
								if (!validKeys.Contains(key))
									tunnels.Remove(key);
							Save();
						}
					}
					catch (Exception ex)
					{
						Logger.Debug(ex, "Failed to save TunnelState.json");
					}
				});
			}
		}
		private class TunnelPersistentState
		{
			public DateTime? lastConnected;
			public string clientVersion;
			public string machineName;
			public string remoteIp;
		}
		#endregion
	}
	/// <summary>
	/// Tunnel status report for the dashboard.
	/// </summary>
	public class TunnelStatusReport
	{
		public TunnelStatus[] tunnels;
		public UnknownClientAttempt[] unknownClients;
		public string latestClientVersion;
		public string minimumClientVersion;
	}
	/// <summary>
	/// Status of one tunnel for the dashboard.
	/// </summary>
	public class TunnelStatus
	{
		public string name;
		public bool hasKey;
		public bool connected;
		public int connectionCount;
		public int desiredConnectionCount;
		public int activeStreams;
		public DateTime? connectedSince;
		public DateTime? lastConnected;
		public DateTime? lastDisconnected;
		public string clientVersion;
		public int clientProtocol;
		public string machineName;
		public string remoteIp;
		public long bytesToClient;
		public long bytesFromClient;
		public double bytesPerSecondToClient;
		public double bytesPerSecondFromClient;
		public DateTime? lastRejectionTime;
		public string lastRejectionCode;
		public string lastRejectionMessage;
		public string updateRequiredVersion;
		public string updateAvailableVersion;
	}
	/// <summary>
	/// A recent connection attempt by a tunnel client whose key is not configured.
	/// </summary>
	public class UnknownClientAttempt
	{
		public string ip;
		public string machineName;
		public string clientVersion;
		public string publicKey;
		public DateTime time;
	}
}
