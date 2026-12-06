using BPUtil;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WebProxy
{
	/// <summary>
	/// Declares how requests to a hostname should be handled.
	/// </summary>
	public class Exitpoint
	{
		/// <summary>
		/// User-defined unique name for this exitpoint.
		/// </summary>
		public string name;
		/// <summary>
		/// <para>DNS hostname template.</para>
		/// <para>In order to access this Exitpoint, a client must request a host which matches this template.</para>
		/// <para>Null or empty string will make this Exitpoint be unreachable by a standard HTTP client, as a standard HTTP client would provide a non-empty Host header.</para>
		/// <para>Any number of '*' characters can be used as wildcards where each '*' means 0 or more characters.  Wildcard matches are lower priority than exact host matches.</para>
		/// </summary>
		public string host;
		/// <summary>
		/// If enabled, certificates for this host will be obtained and managed automatically via LetsEncrypt.  Automatic certificate management will only work if this exitpoint is mapped to an entrypoint that is reachable on the internet at 'http://host:80/' or 'https://host:443/'.  Wildcards are not allowed in <see cref="host"/> when using <see cref="autoCertificate"/>, unless you have enabled DNS validation.
		/// </summary>
		public bool autoCertificate;
		/// <summary>
		/// If enabled, and the certificate does not exist, a self-signed certificate will be created automatically.  This setting is inactive when using <see cref="autoCertificate"/>.
		/// </summary>
		public bool allowGenerateSelfSignedCertificate = true;
		/// <summary>
		/// [Requires autoCertificate == true] If enabled, DNS validation will prefer to use the DNS-01 method via your Cloudflare API Token.  All of the domains in [host] much be editable via your Cloudflare API Token or else validation will fail.
		/// </summary>
		public bool cloudflareDnsValidation;
		/// <summary>
		/// [Requires autoCertificate == false] Path to the certificate file (pfx). If omitted, a path will be automatically filled in upon first use.
		/// </summary>
		public string certificatePath;
		/// <summary>
		/// [Requires type == WebProxy] Requests shall be proxied to this origin, such as "https://example.com:8000".  This is the highest-priority destination.  See also <see cref="failoverDestinations"/>.
		/// </summary>
		public string destinationOrigin;
		/// <summary>
		/// [Requires type == WebProxy] Optional name of a tunnel (see <see cref="Settings.tunnels"/>) through which connections to <see cref="destinationOrigin"/> are made.  Null or empty means connect directly.
		/// </summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public string destinationTunnel;
		/// <summary>
		/// <para>[Requires type == WebProxy] Optional additional destinations to use for failover, in descending order of priority.  <see cref="destinationOrigin"/> is the highest priority destination and is not included in this list.</para>
		/// <para>When a connection to a destination can not be established quickly, that destination is temporarily demoted to the lowest priority and the next destination is tried.  Demoted destinations are periodically health checked and restored to their configured priority once they accept connections again.</para>
		/// </summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public List<ExitpointDestination> failoverDestinations;
		/// <summary>
		/// [Requires type == WebProxy] If you need to override the host string used in outgoing proxy requests (for the Host header and TLS Server Name Indication), provide the host string here.  Otherwise leave this null or empty and the host from [destinationOrigin] value will be used.
		/// </summary>
		public string destinationHostHeader;
		/// <summary>
		/// [Requires type == WebProxy] If true, skip certificate validation for destination origin.
		/// </summary>
		public bool proxyAcceptAnyCertificate = false;
		/// <summary>
		/// [Requires type == WebProxy] If true, regular requests sent to the destination server will use `Connection: keep-alive`, otherwise `Connection: close`.
		/// </summary>
		public bool useConnectionKeepAlive = true;
		/// <summary>
		/// <para>[Requires type == WebProxy]</para>
		/// <para>[Default: 10] The connection timeout, in milliseconds.</para>
		/// <para>Clamped to the range [1, 60].</para>
		/// <para>This timeout applies only to the Connect operation (when connecting to the destination server to faciliate proxying).</para>
		/// </summary>
		public int connectTimeoutSec = 10;
		/// <summary>
		/// <para>[Requires type == WebProxy]</para>
		/// <para>[Default: 15] The send and receive timeout for other time-sensitive network operations, in seconds.</para>
		/// <para>Clamped to the range [1, 600].</para>
		/// <para>This timeout applies to:</para>
		/// <para>* Reading the HTTP request body from the client.</para>
		/// <para>* Reading the HTTP response header from the destination server.</para>
		/// <para>* All other proxy operations that send data on a network socket.</para>
		/// <para>If a destination sometimes has slow time-to-first-byte, you may need to increase this timeout.</para>
		/// <para>This timeout does not apply when reading a response body or WebSocket data because these actions often sit idle for extended periods of time.</para>
		/// </summary>
		public int networkTimeoutSec = 15;
		/// <summary>
		/// <para>Defines the type of Exitpoint this is.</para>
		/// <para>This field is serialized via <see cref="typeJson"/> and <see cref="typeV2Json"/> so that settings files remain loadable by older versions of WebProxy which do not know about newer Exitpoint types or features.</para>
		/// </summary>
		[JsonIgnore]
		public ExitpointType type = ExitpointType.Disabled;
		/// <summary>
		/// <para>JSON representation of <see cref="type"/>.</para>
		/// <para>When writing the settings file (<see cref="Settings.IsSerializingForFile"/>), an Exitpoint that uses features unknown to older WebProxy versions is written as "Disabled" here, with the true type written to <see cref="typeV2Json"/>.  Older versions therefore load the settings file successfully and treat the Exitpoint as Disabled, instead of failing to start (unrecognized enum value) or proxying to a destination that is only meant to be reached through a tunnel.</para>
		/// </summary>
		[JsonProperty("type")]
		private string typeJson
		{
			get
			{
				if (Settings.IsSerializingForFile && RequiresNewerThanLegacyVersion())
					return ExitpointType.Disabled.ToString();
				return type.ToString();
			}
			set
			{
				_typeFromJson = value;
				ResolveTypeFromJson();
			}
		}
		/// <summary>
		/// See <see cref="typeJson"/>.
		/// </summary>
		[JsonProperty("typeV2", NullValueHandling = NullValueHandling.Ignore)]
		private string typeV2Json
		{
			get
			{
				if (Settings.IsSerializingForFile && RequiresNewerThanLegacyVersion())
					return type.ToString();
				return null;
			}
			set
			{
				_typeV2FromJson = value;
				ResolveTypeFromJson();
			}
		}
		private string _typeFromJson;
		private string _typeV2FromJson;
		private void ResolveTypeFromJson()
		{
			string t = !string.IsNullOrWhiteSpace(_typeV2FromJson) ? _typeV2FromJson : _typeFromJson;
			if (t == null)
				return;
			// Unrecognized types (e.g. written by a newer version of WebProxy) are treated as Disabled rather than causing the settings file to fail to load.
			if (Enum.TryParse(t.Trim(), true, out ExitpointType parsed) && Enum.IsDefined(typeof(ExitpointType), parsed))
				type = parsed;
			else
				type = ExitpointType.Disabled;
		}
		/// <summary>
		/// Returns true if this Exitpoint uses features which WebProxy versions released before tunnel support would misinterpret, meaning those versions should see this Exitpoint as Disabled.
		/// </summary>
		/// <returns></returns>
		private bool RequiresNewerThanLegacyVersion()
		{
			if (type == ExitpointType.TunnelServer)
				return true;
			if (type == ExitpointType.WebProxy && !string.IsNullOrWhiteSpace(destinationTunnel))
				return true;
			return false;
		}
		/// <summary>
		/// Array of unique identifiers for middlewares that apply to all requests matching this Exitpoint.
		/// </summary>
		public string[] middlewares;
		/// <summary>
		/// Array of unique identifiers for plugin instances that apply to all requests matching this Exitpoint.
		/// </summary>
		public string[] plugins;
		/// <summary>
		/// Returns true if the given hostname matches the [host] configured here.
		/// </summary>
		/// <param name="hostFromRequest">Hostname requested by the client.</param>
		/// <param name="isExactMatch">This is set = true only if the host template is a match for the given hostname without using any wildcards.</param>
		/// <returns></returns>
		public bool isHostnameMatch(string hostFromRequest, out bool isExactMatch)
		{
			string[] allHosts = getAllDomains();
			foreach (string h in allHosts)
			{
				if (hostCompare(hostFromRequest, h, out isExactMatch))
					return true;
			}
			isExactMatch = false;
			return false;
		}
		/// <summary>
		/// Returns the host string that matches the host string from the client, or null if none match.  If there is no exact match, this method does wildcard expansion and may return a hostname with a wildcard in it (e.g. "*.example.com").
		/// </summary>
		/// <param name="hostFromRequest">Hostname requested by the client.</param>
		/// <returns>The host string that matches the host string from the client, or null if none match</returns>
		public string getHostnameMatch(string hostFromRequest)
		{
			string[] allHosts = getAllDomains();
			string wildcardMatch = null;
			foreach (string h in allHosts)
			{
				if (hostCompare(hostFromRequest, h, out bool isExactMatch))
				{
					if (isExactMatch)
						return h;
					else if (wildcardMatch == null)
						wildcardMatch = h;
				}
			}
			return wildcardMatch;
		}
		/// <summary>
		/// Returns true if the given hostname matches the [host] configured here.
		/// </summary>
		/// <param name="hostFromRequest">Hostname requested by the client.</param>
		/// <param name="hostPattern">One host pattern extracted from the Exitpoint.host field.</param>
		/// <param name="isExactMatch">This is set = true only if the host template is a match for the given hostname without using any wildcards.</param>
		/// <returns></returns>
		private static bool hostCompare(string hostFromRequest, string hostPattern, out bool isExactMatch)
		{
			isExactMatch = false;
			if (hostPattern == "*")
				return true;
			string[] hostParts = hostPattern.Split('*');
			if (hostParts.Length > 1)
			{
				string regexQuery = string.Join(".*?", hostParts.Select(p => Regex.Escape(p)));
				regexQuery = "^" + regexQuery + "$";
				return Regex.IsMatch(hostFromRequest, regexQuery, RegexOptions.IgnoreCase);
			}
			else
				return isExactMatch = hostPattern?.IEquals(hostFromRequest) == true;
		}
		/// <summary>
		/// Returns all domains contained in the <see cref="host"/> string.
		/// </summary>
		/// <returns></returns>
		public string[] getAllDomains()
		{
			return host.Split(new string[] { ",", " " }, StringSplitOptions.RemoveEmptyEntries);
		}
		/// <summary>
		/// [Requires type == WebProxy] Returns all configured destinations in configured priority order (highest priority first).  The first element always represents <see cref="destinationOrigin"/>.
		/// </summary>
		/// <returns></returns>
		public ExitpointDestination[] GetAllDestinations()
		{
			List<ExitpointDestination> all = new List<ExitpointDestination>();
			all.Add(new ExitpointDestination() { origin = destinationOrigin, tunnel = string.IsNullOrWhiteSpace(destinationTunnel) ? null : destinationTunnel });
			if (failoverDestinations != null)
				all.AddRange(failoverDestinations.Where(d => d != null));
			return all.ToArray();
		}
		/// <summary>
		/// Returns a string describing the exitpoint.
		/// </summary>
		/// <returns>A string describing the exitpoint.</returns>
		public override string ToString()
		{
			return JsonConvert.SerializeObject(this);
		}
	}
	/// <summary>
	/// A destination which an Exitpoint of type WebProxy can proxy requests to.
	/// </summary>
	public class ExitpointDestination
	{
		/// <summary>
		/// The origin to proxy requests to, such as "https://example.com:8000".
		/// </summary>
		public string origin;
		/// <summary>
		/// Optional name of a tunnel (see <see cref="Settings.tunnels"/>) through which connections to <see cref="origin"/> are made.  Null or empty means connect directly.
		/// </summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public string tunnel;
		/// <summary>
		/// Returns a string which identifies this destination (origin and tunnel).
		/// </summary>
		public string GetKey()
		{
			return (origin ?? "").Trim().ToLowerInvariant() + "|" + (tunnel ?? "").Trim();
		}
		/// <inheritdoc/>
		public override string ToString()
		{
			return string.IsNullOrWhiteSpace(tunnel) ? origin : (origin + " via tunnel \"" + tunnel + "\"");
		}
	}
	/// <summary>
	/// Defines the type of an Exitpoint.  Can be Disabled, AdminConsole, or WebProxy.
	/// </summary>
	public enum ExitpointType
	{
		/// <summary>
		/// Requests to the Exitpoint will have their connections simply closed.
		/// </summary>
		Disabled = 0,
		/// <summary>
		/// The Exitpoint will serve the web-based administration console.
		/// </summary>
		AdminConsole = 1,
		/// <summary>
		/// Requests to the Exitpoint will be proxied to another host.
		/// </summary>
		WebProxy = 2,
		/// <summary>
		/// The Exitpoint accepts connections from WebProxy Tunnel Clients (HTTPS only).
		/// </summary>
		TunnelServer = 3
	}
}
