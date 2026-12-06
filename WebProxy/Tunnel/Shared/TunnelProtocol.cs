using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Text;

// This file is shared between WebProxy and WebProxyTunnelClient (which targets .NET Framework 4.5).
// Keep it compatible with C# 7.3 and .NET Framework 4.5.

namespace WebProxy.Tunnel
{
	/// <summary>
	/// <para>Constants and helpers which define the WebProxy Tunnel protocol.</para>
	/// <para>OVERVIEW</para>
	/// <para>The tunnel client makes an outbound WebSocket connection (RFC 6455) using HTTPS to any path on a host which is bound to a WebProxy Exitpoint of type "TunnelServer".  Each tunnel client maintains a server-assigned number of these connections.  Every connection independently performs the handshake described below.</para>
	/// <para>HANDSHAKE (WebSocket text messages containing JSON objects; every object has a "type" field; unknown fields MUST be ignored)</para>
	/// <para>1. client -&gt; server: <see cref="HelloMessage"/></para>
	/// <para>2. server -&gt; client: <see cref="ChallengeMessage"/> or <see cref="RejectMessage"/></para>
	/// <para>3. client -&gt; server: <see cref="AuthMessage"/></para>
	/// <para>4. server -&gt; client: <see cref="WelcomeMessage"/> or <see cref="RejectMessage"/></para>
	/// <para>After the welcome message, the connection carries multiplexed TCP streams (WebSocket binary messages, see <see cref="TunnelFrameType"/>).  The server may also send <see cref="ConfigMessage"/> or <see cref="RejectMessage"/> text messages at any time.  Unrecognized text message types MUST be ignored.</para>
	/// <para>STABILITY: The "hello" message and the "reject" message are the forward-compatibility anchors of this protocol.  Their existing fields must never change meaning in future protocol versions, so that every past and future client can be told to update (via "reject") in a way it understands.</para>
	/// </summary>
	public static class TunnelProtocol
	{
		/// <summary>
		/// The highest protocol version this build implements.
		/// </summary>
		public const int ProtocolVersion = 1;
		/// <summary>
		/// The lowest protocol version this build implements.
		/// </summary>
		public const int MinProtocolVersion = 1;
		/// <summary>
		/// Authentication mechanism: The client holds an ECDSA P-256 private key.  The server holds only the corresponding public key.  The client proves possession of the private key by signing a random server-generated nonce with ECDSA using SHA-256 (signature format: IEEE P1363, r||s, 64 bytes).
		/// </summary>
		public const string AuthMechanism_EcdsaP256Sha256 = "ecdsa-p256-sha256";
		/// <summary>
		/// The path which the tunnel client requests by default.  The server accepts tunnel connections on any path.
		/// </summary>
		public const string DefaultPath = "/WebProxyTunnel";
		/// <summary>
		/// Number of bytes each side may send on a stream before it must wait for a <see cref="TunnelFrameType.Window"/> frame from the other side.  Protocol version 1 uses a fixed value.
		/// </summary>
		public const int InitialStreamWindow = 256 * 1024;
		/// <summary>
		/// A receiver sends a <see cref="TunnelFrameType.Window"/> frame after consuming at least this many bytes.
		/// </summary>
		public const int WindowUpdateThreshold = 64 * 1024;
		/// <summary>
		/// Maximum payload size of a <see cref="TunnelFrameType.Data"/> frame.
		/// </summary>
		public const int MaxDataPayload = 32 * 1024;
		/// <summary>
		/// Length of the binary frame header: 1 byte frame type + 4 byte stream ID (big endian).
		/// </summary>
		public const int FrameHeaderLength = 5;
		/// <summary>
		/// Each side sends a WebSocket ping at this interval.
		/// </summary>
		public const int PingIntervalMs = 30000;
		/// <summary>
		/// If nothing (including WebSocket pong frames) is received for this long, the connection is considered dead.
		/// </summary>
		public const int ReceiveTimeoutMs = 95000;
		/// <summary>
		/// The maximum time allowed for a connection to complete the tunnel handshake after the WebSocket is established.
		/// </summary>
		public const int HandshakeTimeoutMs = 20000;
		/// <summary>
		/// Maximum number of simultaneously open streams on one tunnel connection.
		/// </summary>
		public const int MaxStreamsPerConnection = 2048;
		/// <summary>
		/// Prefix of a tunnel secret key string.  "1" is the key format version.
		/// </summary>
		public const string SecretKeyPrefix = "wptk1_";

		#region Binary frames
		/// <summary>
		/// Builds a binary frame.
		/// </summary>
		/// <param name="type">Frame type.</param>
		/// <param name="streamId">Stream ID.</param>
		/// <param name="payload">Payload buffer (may be null if <paramref name="count"/> is 0).</param>
		/// <param name="offset">Offset of payload in buffer.</param>
		/// <param name="count">Payload length.</param>
		/// <returns></returns>
		public static byte[] BuildFrame(TunnelFrameType type, uint streamId, byte[] payload, int offset, int count)
		{
			byte[] frame = new byte[FrameHeaderLength + count];
			frame[0] = (byte)type;
			frame[1] = (byte)(streamId >> 24);
			frame[2] = (byte)(streamId >> 16);
			frame[3] = (byte)(streamId >> 8);
			frame[4] = (byte)streamId;
			if (count > 0)
				Buffer.BlockCopy(payload, offset, frame, FrameHeaderLength, count);
			return frame;
		}
		/// <summary>
		/// Builds a binary frame with no payload.
		/// </summary>
		public static byte[] BuildFrame(TunnelFrameType type, uint streamId)
		{
			return BuildFrame(type, streamId, null, 0, 0);
		}
		/// <summary>
		/// Builds a binary frame with a UTF8 string payload.
		/// </summary>
		public static byte[] BuildFrame(TunnelFrameType type, uint streamId, string payload)
		{
			byte[] buf = payload == null ? new byte[0] : Encoding.UTF8.GetBytes(payload);
			return BuildFrame(type, streamId, buf, 0, buf.Length);
		}
		/// <summary>
		/// Builds a <see cref="TunnelFrameType.Window"/> frame.
		/// </summary>
		public static byte[] BuildWindowFrame(uint streamId, int bytesConsumed)
		{
			byte[] payload = new byte[4];
			WriteUInt32BE((uint)bytesConsumed, payload, 0);
			return BuildFrame(TunnelFrameType.Window, streamId, payload, 0, 4);
		}
		/// <summary>
		/// Parses the header of a binary frame.  Returns false if the frame is too short.
		/// </summary>
		public static bool TryParseFrameHeader(byte[] frame, out TunnelFrameType type, out uint streamId)
		{
			if (frame == null || frame.Length < FrameHeaderLength)
			{
				type = 0;
				streamId = 0;
				return false;
			}
			type = (TunnelFrameType)frame[0];
			streamId = ReadUInt32BE(frame, 1);
			return true;
		}
		/// <summary>
		/// Reads a big endian unsigned 32 bit integer.
		/// </summary>
		public static uint ReadUInt32BE(byte[] buf, int offset)
		{
			return ((uint)buf[offset] << 24) | ((uint)buf[offset + 1] << 16) | ((uint)buf[offset + 2] << 8) | buf[offset + 3];
		}
		/// <summary>
		/// Writes a big endian unsigned 32 bit integer.
		/// </summary>
		public static void WriteUInt32BE(uint value, byte[] buf, int offset)
		{
			buf[offset] = (byte)(value >> 24);
			buf[offset + 1] = (byte)(value >> 16);
			buf[offset + 2] = (byte)(value >> 8);
			buf[offset + 3] = (byte)value;
		}
		#endregion

		#region Authentication
		/// <summary>
		/// Returns the bytes which the client signs to prove possession of its private key.
		/// </summary>
		/// <param name="nonce">The nonce string from the <see cref="ChallengeMessage"/>.</param>
		/// <param name="publicKey">The public key string from the <see cref="HelloMessage"/>.</param>
		/// <returns></returns>
		public static byte[] GetAuthSignedData(string nonce, string publicKey)
		{
			return Encoding.UTF8.GetBytes("WebProxyTunnel-Auth-v1\n" + nonce + "\n" + publicKey);
		}
		/// <summary>
		/// <para>Parses a secret key string.  A secret key string is <see cref="SecretKeyPrefix"/> followed by base64url(d || x || y) where d is the 32-byte P-256 private key and (x, y) is the 64-byte public key.</para>
		/// <para>Throws an exception if the string is not valid.</para>
		/// </summary>
		/// <param name="secretKey">Secret key string.</param>
		/// <param name="d">(Output) 32 byte private key.</param>
		/// <param name="x">(Output) 32 byte public key X coordinate.</param>
		/// <param name="y">(Output) 32 byte public key Y coordinate.</param>
		public static void ParseSecretKey(string secretKey, out byte[] d, out byte[] x, out byte[] y)
		{
			if (secretKey == null)
				throw new FormatException("The tunnel secret key is missing.");
			secretKey = secretKey.Trim();
			if (!secretKey.StartsWith(SecretKeyPrefix, StringComparison.Ordinal))
				throw new FormatException("The tunnel secret key is not valid.  It should begin with \"" + SecretKeyPrefix + "\".");
			byte[] raw = Base64UrlDecode(secretKey.Substring(SecretKeyPrefix.Length));
			if (raw.Length != 96)
				throw new FormatException("The tunnel secret key is not valid (unexpected length).");
			d = new byte[32];
			x = new byte[32];
			y = new byte[32];
			Buffer.BlockCopy(raw, 0, d, 0, 32);
			Buffer.BlockCopy(raw, 32, x, 0, 32);
			Buffer.BlockCopy(raw, 64, y, 0, 32);
		}
		/// <summary>
		/// Builds a secret key string.
		/// </summary>
		public static string BuildSecretKey(byte[] d, byte[] x, byte[] y)
		{
			byte[] raw = new byte[96];
			Buffer.BlockCopy(PadTo32(d), 0, raw, 0, 32);
			Buffer.BlockCopy(PadTo32(x), 0, raw, 32, 32);
			Buffer.BlockCopy(PadTo32(y), 0, raw, 64, 32);
			return SecretKeyPrefix + Base64UrlEncode(raw);
		}
		/// <summary>
		/// Builds a public key string, which is base64url(x || y).
		/// </summary>
		public static string BuildPublicKey(byte[] x, byte[] y)
		{
			byte[] raw = new byte[64];
			Buffer.BlockCopy(PadTo32(x), 0, raw, 0, 32);
			Buffer.BlockCopy(PadTo32(y), 0, raw, 32, 32);
			return Base64UrlEncode(raw);
		}
		/// <summary>
		/// Parses a public key string.  Throws if invalid.
		/// </summary>
		public static void ParsePublicKey(string publicKey, out byte[] x, out byte[] y)
		{
			if (string.IsNullOrWhiteSpace(publicKey))
				throw new FormatException("The tunnel public key is missing.");
			byte[] raw = Base64UrlDecode(publicKey.Trim());
			if (raw.Length != 64)
				throw new FormatException("The tunnel public key is not valid (unexpected length).");
			x = new byte[32];
			y = new byte[32];
			Buffer.BlockCopy(raw, 0, x, 0, 32);
			Buffer.BlockCopy(raw, 32, y, 0, 32);
		}
		private static byte[] PadTo32(byte[] b)
		{
			if (b.Length == 32)
				return b;
			if (b.Length > 32)
				throw new ArgumentException("Key component is too long.");
			byte[] padded = new byte[32];
			Buffer.BlockCopy(b, 0, padded, 32 - b.Length, b.Length);
			return padded;
		}
		/// <summary>
		/// Encodes bytes as unpadded base64url.
		/// </summary>
		public static string Base64UrlEncode(byte[] data)
		{
			return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		}
		/// <summary>
		/// Decodes unpadded or padded base64url (standard base64 is also accepted).
		/// </summary>
		public static byte[] Base64UrlDecode(string s)
		{
			s = s.Replace('-', '+').Replace('_', '/');
			switch (s.Length % 4)
			{
				case 2: s += "=="; break;
				case 3: s += "="; break;
			}
			return Convert.FromBase64String(s);
		}
		#endregion

		#region Control messages
		/// <summary>
		/// Serializes a control message to JSON.
		/// </summary>
		public static string Serialize(object message)
		{
			return JsonConvert.SerializeObject(message);
		}
		/// <summary>
		/// Gets the "type" field of a JSON control message, or null if the message is not a JSON object with a string "type" field.
		/// </summary>
		public static string GetMessageType(string json, out JObject obj)
		{
			obj = null;
			try
			{
				obj = JObject.Parse(json);
				JToken t = obj["type"];
				if (t != null && t.Type == JTokenType.String)
					return (string)t;
			}
			catch { }
			return null;
		}
		#endregion
	}
	/// <summary>
	/// <para>Binary frame types.  Each WebSocket binary message is exactly one frame: [1 byte type][4 byte stream ID, big endian][payload].</para>
	/// <para>Only the server opens streams.  Stream IDs are chosen by the server, are unique within one tunnel connection, and are never reused on that connection.</para>
	/// <para>Frames referring to an unknown stream ID are ignored.  Frames with an unrecognized type are ignored.</para>
	/// </summary>
	public enum TunnelFrameType : byte
	{
		/// <summary>
		/// server -&gt; client: Open a TCP connection.  Payload: UTF8 JSON <see cref="OpenRequest"/>.
		/// </summary>
		Open = 1,
		/// <summary>
		/// client -&gt; server: The TCP connection requested by <see cref="Open"/> was established.  No payload.  Data may flow in both directions after this.
		/// </summary>
		OpenOk = 2,
		/// <summary>
		/// client -&gt; server: The TCP connection requested by <see cref="Open"/> could not be established.  Payload: UTF8 JSON <see cref="OpenFailure"/>.  The stream is closed.
		/// </summary>
		OpenFail = 3,
		/// <summary>
		/// Either direction: Stream data.  Payload: 1 to <see cref="TunnelProtocol.MaxDataPayload"/> bytes.  A sender must never have more than <see cref="TunnelProtocol.InitialStreamWindow"/> bytes outstanding that have not been credited back to it via <see cref="Window"/> frames.
		/// </summary>
		Data = 4,
		/// <summary>
		/// Either direction: Flow control credit.  Payload: 4 byte unsigned integer (big endian) which is the number of bytes the receiver has consumed since its previous Window frame.  The other side may send that many more bytes.
		/// </summary>
		Window = 5,
		/// <summary>
		/// Either direction: The sender will send no more data on this stream (TCP half-close).  The receiver should finish delivering received data and then signal end-of-stream to its local consumer.  No payload.
		/// </summary>
		Fin = 6,
		/// <summary>
		/// Either direction: The sender is completely finished with this stream and will not read or write it again.  The receiver should finish delivering already-received data, then close its local connection.  Optional payload: UTF8 reason text.
		/// </summary>
		Close = 7
	}
	/// <summary>
	/// Payload of an <see cref="TunnelFrameType.Open"/> frame.
	/// </summary>
	public class OpenRequest
	{
		/// <summary>
		/// Destination host name or IP address.
		/// </summary>
		public string host;
		/// <summary>
		/// Destination TCP port.
		/// </summary>
		public int port;
		/// <summary>
		/// Connection timeout in milliseconds which the client should use when connecting to the destination.
		/// </summary>
		public int timeoutMs;
	}
	/// <summary>
	/// Payload of an <see cref="TunnelFrameType.OpenFail"/> frame.
	/// </summary>
	public class OpenFailure
	{
		/// <summary>
		/// Short failure code, e.g. "connect_failed", "timeout", "dns_failed", "forbidden", "too_many_streams".
		/// </summary>
		public string code;
		/// <summary>
		/// Human-readable failure description.
		/// </summary>
		public string message;
	}
	/// <summary>
	/// STABLE: client -&gt; server, first message on every tunnel connection.
	/// </summary>
	public class HelloMessage
	{
		public string type = "hello";
		/// <summary>
		/// Highest protocol version the client implements.
		/// </summary>
		public int protocol;
		/// <summary>
		/// Lowest protocol version the client implements.
		/// </summary>
		public int minProtocol;
		/// <summary>
		/// Tunnel client application version, e.g. "1.0.0".
		/// </summary>
		public string clientVersion;
		/// <summary>
		/// Name of the machine the tunnel client is running on (informational).
		/// </summary>
		public string machineName;
		/// <summary>
		/// The client's public key (see <see cref="TunnelProtocol.BuildPublicKey"/>), identifying which tunnel it wants to serve.
		/// </summary>
		public string publicKey;
		/// <summary>
		/// Authentication mechanisms the client supports, in order of preference.
		/// </summary>
		public string[] auth;
	}
	/// <summary>
	/// server -&gt; client: Authentication challenge.
	/// </summary>
	public class ChallengeMessage
	{
		public string type = "challenge";
		/// <summary>
		/// The protocol version which will be used for this connection.
		/// </summary>
		public int protocol;
		/// <summary>
		/// The chosen authentication mechanism.
		/// </summary>
		public string auth;
		/// <summary>
		/// Random string to be signed by the client.
		/// </summary>
		public string nonce;
		/// <summary>
		/// WebProxy server version (informational).
		/// </summary>
		public string serverVersion;
	}
	/// <summary>
	/// client -&gt; server: Response to the authentication challenge.
	/// </summary>
	public class AuthMessage
	{
		public string type = "auth";
		/// <summary>
		/// base64url signature of <see cref="TunnelProtocol.GetAuthSignedData"/>.
		/// </summary>
		public string signature;
	}
	/// <summary>
	/// server -&gt; client: The connection is authenticated and ready to carry streams.
	/// </summary>
	public class WelcomeMessage
	{
		public string type = "welcome";
		/// <summary>
		/// The protocol version which will be used for this connection.
		/// </summary>
		public int protocol;
		/// <summary>
		/// Name of the tunnel as configured in WebProxy (informational).
		/// </summary>
		public string tunnelName;
		/// <summary>
		/// The number of simultaneous tunnel connections the client should maintain.
		/// </summary>
		public int connectionCount;
		/// <summary>
		/// The newest tunnel client version known to the server, or null (informational).
		/// </summary>
		public string latestClientVersion;
	}
	/// <summary>
	/// server -&gt; client: Updated configuration.  May be sent at any time after the welcome message.
	/// </summary>
	public class ConfigMessage
	{
		public string type = "config";
		/// <summary>
		/// The number of simultaneous tunnel connections the client should maintain.
		/// </summary>
		public int connectionCount;
	}
	/// <summary>
	/// <para>STABLE: server -&gt; client: The server refuses to serve this client.  May be sent at any time.  The server closes the connection afterward.</para>
	/// <para>The client must close ALL of its tunnel connections and must not attempt to connect again until <see cref="retryAfterSec"/> seconds have elapsed.</para>
	/// </summary>
	public class RejectMessage
	{
		public string type = "reject";
		/// <summary>
		/// Short reason code.  See <see cref="RejectCodes"/>.  Clients must tolerate unrecognized codes.
		/// </summary>
		public string code;
		/// <summary>
		/// Human-readable explanation.
		/// </summary>
		public string message;
		/// <summary>
		/// Number of seconds the client must wait before trying to connect again.
		/// </summary>
		public int retryAfterSec;
		/// <summary>
		/// If the client must be updated, this is the minimum client version required by the server.  Otherwise null.
		/// </summary>
		public string requiredClientVersion;
	}
	/// <summary>
	/// Reject codes.
	/// </summary>
	public static class RejectCodes
	{
		/// <summary>
		/// The client is too old (or speaks an unsupported protocol version) and must be updated.
		/// </summary>
		public const string ClientUpdateRequired = "client_update_required";
		/// <summary>
		/// The server is too old to support this client.
		/// </summary>
		public const string ServerUpdateRequired = "server_update_required";
		/// <summary>
		/// The public key is not configured on the server.
		/// </summary>
		public const string UnknownKey = "unknown_key";
		/// <summary>
		/// Authentication failed.
		/// </summary>
		public const string AuthFailed = "auth_failed";
		/// <summary>
		/// The client violated the protocol.
		/// </summary>
		public const string ProtocolError = "protocol_error";
		/// <summary>
		/// The tunnel was removed or its key was changed while connected.
		/// </summary>
		public const string Revoked = "revoked";
	}
}
