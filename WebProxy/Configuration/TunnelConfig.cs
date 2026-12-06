using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace WebProxy
{
	/// <summary>
	/// Configuration of a tunnel, which is served by a WebProxy Tunnel Client.
	/// </summary>
	public class TunnelConfig
	{
		/// <summary>
		/// User-defined unique name for this tunnel.  Exitpoint destinations refer to tunnels by name.
		/// </summary>
		public string name;
		/// <summary>
		/// <para>The tunnel client's public key (base64url of the 64-byte uncompressed P-256 point X||Y).  The tunnel client proves possession of the matching private key when it connects.</para>
		/// <para>WebProxy never stores the private key.  The private key is shown once, as part of the "secret key" string, when a new key is generated.</para>
		/// </summary>
		public string publicKey;
		/// <summary>
		/// [1-32, Default: 2] The number of simultaneous connections the tunnel client should maintain.  Traffic is distributed among the connections; each tunneled TCP connection uses only one of them.
		/// </summary>
		public int connectionCount = 2;
		/// <summary>
		/// Returns a string describing the tunnel.
		/// </summary>
		public override string ToString()
		{
			return JsonConvert.SerializeObject(this);
		}
	}
}
