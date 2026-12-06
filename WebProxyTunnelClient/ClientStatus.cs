using BPUtil;
using Newtonsoft.Json;
using System;
using System.IO;

namespace WebProxyTunnelClient
{
	/// <summary>
	/// Status information which the tunnel client service writes periodically to a file, so that the configuration GUI (a separate process) can display it.
	/// </summary>
	public class ClientStatus
	{
		public const string FileName = "TunnelClientStatus.json";

		/// <summary>
		/// Human-readable state, e.g. "Connected", "Connecting", "Waiting", "Not Configured".
		/// </summary>
		public string state;
		public int connectedCount;
		public int desiredCount;
		public string tunnelName;
		public string serverVersion;
		public string clientVersion;
		public DateTime? lastConnected;
		public string lastError;
		public DateTime? lastErrorTime;
		public string rejectCode;
		public string rejectMessage;
		public string requiredClientVersion;
		public string latestClientVersion;
		public DateTime? retryAfter;
		public int activeStreams;
		public long bytesSent;
		public long bytesReceived;
		public DateTime updated;

		/// <summary>
		/// Writes the status file.  Errors are ignored.
		/// </summary>
		public void Save(string directory)
		{
			try
			{
				string path = Path.Combine(directory, FileName);
				string tmp = path + ".tmp";
				File.WriteAllText(tmp, JsonConvert.SerializeObject(this, Formatting.Indented), ByteUtil.Utf8NoBOM);
				if (File.Exists(path))
					File.Delete(path);
				File.Move(tmp, path);
			}
			catch { }
		}
		/// <summary>
		/// Reads the status file, or returns null.
		/// </summary>
		public static ClientStatus Load(string directory)
		{
			try
			{
				string path = Path.Combine(directory, FileName);
				if (!File.Exists(path))
					return null;
				return JsonConvert.DeserializeObject<ClientStatus>(File.ReadAllText(path, ByteUtil.Utf8NoBOM));
			}
			catch
			{
				return null;
			}
		}
	}
}
