<template>
	<PrimaryContainer class="exitpointEditor" title="Exitpoint" :name="exitpoint.name">
		<div class="flexRow">
			<label><b>Name</b></label>
			<input type="text" v-model="exitpoint.name" class="nameInput" autocomplete="off" />
			<div class="comment" v-if="store.showHelp">You can change the Exitpoint Name after creation, but you must manually update all affected ProxyRoutes.</div>
		</div>
		<div class="flexRow">
			<label>Exitpoint Type</label>
			<select v-model="exitpoint.type">
				<option v-for="exitpointType in availableExitpointTypes">{{exitpointType}}</option>
			</select>
		</div>
		<template v-if="exitpoint.type !== 'Disabled'">
			<div class="flexRow" :title="hostTitle">
				<label>Host Binding</label>
				<input type="text" v-model="exitpoint.host" class="hostInput" autocomplete="off" />
				<div class="exampleText" v-if="store.showHelp">Enter the hostname which should route to this exitpoint. <span class="icode">*</span> to bind to all hostnames.  Exitpoints with more-specific host bindings will take precedence over wildcard bindings.</div>
				<div class="exampleText" v-if="store.showHelp">Multiple hostnames? Use comma and/or space to separate: <span class="icode">example.com www.example.com</span>.</div>
				<div class="exampleText" v-if="store.showHelp">Wildcards are available (<span class="icode">*.example.com</span>), but will prevent LetsEncrypt certificate creation unless you have DNS validation configured and enabled.</div>
			</div>
			<div class="comment" v-if="exitpoint.type === 'TunnelServer'">
				This Exitpoint accepts connections from WebProxy Tunnel Clients.  Configure tunnel clients with an <span class="icode">https://</span> URL that reaches this Exitpoint's Host Binding through an Entrypoint (HTTPS is required).  Tunnels are configured in the Tunnels tab.
			</div>
			<template v-if="exitpoint.type === 'WebProxy'">
				<div class="flexRow" title="Destination origin, e.g. http://example.com or https://example.com:8000">
					<label>{{hasFailover ? 'Destination Origins' : 'Destination Origin'}}</label>
					<div class="destinationList">
						<div class="destinationItem">
							<span class="destinationIndex" v-if="hasFailover">1.</span>
							<input type="text" v-model="exitpoint.destinationOrigin" class="destinationOriginInput" placeholder="https://example.com:8000" autocomplete="off" />
							<select v-model="exitpoint.destinationTunnel" v-if="showTunnelSelect" title="Connect to this destination directly, or through a tunnel.">
								<option value="">Direct (no tunnel)</option>
								<option v-for="t in store.tunnels" :key="t.uniqueId" :value="t.name">Via tunnel: {{t.name}}</option>
								<option v-if="exitpoint.destinationTunnel && !tunnelExists(exitpoint.destinationTunnel)" :value="exitpoint.destinationTunnel">Via tunnel: {{exitpoint.destinationTunnel}} (missing)</option>
							</select>
							<template v-if="hasFailover">
								<input type="button" value="&#9660;" title="Move down (lower priority)" @click="moveDestination(0, 1)" />
								<input type="button" value="&#10005;" title="Remove this destination" @click="removeDestination(0)" />
							</template>
						</div>
						<div class="destinationItem" v-for="(d, i) in exitpoint.failoverDestinations" :key="d.uniqueId">
							<span class="destinationIndex">{{i + 2}}.</span>
							<input type="text" v-model="d.origin" class="destinationOriginInput" placeholder="https://backup.example.com:8000" autocomplete="off" />
							<select v-model="d.tunnel" v-if="showTunnelSelect" title="Connect to this destination directly, or through a tunnel.">
								<option value="">Direct (no tunnel)</option>
								<option v-for="t in store.tunnels" :key="t.uniqueId" :value="t.name">Via tunnel: {{t.name}}</option>
								<option v-if="d.tunnel && !tunnelExists(d.tunnel)" :value="d.tunnel">Via tunnel: {{d.tunnel}} (missing)</option>
							</select>
							<input type="button" value="&#9650;" title="Move up (higher priority)" @click="moveDestination(i + 1, -1)" />
							<input type="button" value="&#9660;" title="Move down (lower priority)" @click="moveDestination(i + 1, 1)" :disabled="i === exitpoint.failoverDestinations.length - 1" />
							<input type="button" value="&#10005;" title="Remove this destination" @click="removeDestination(i + 1)" />
						</div>
						<div>
							<input type="button" value="Add Failover Destination" @click="addDestination" />
						</div>
					</div>
					<div class="comment" v-if="store.showHelp">
						Requests shall be proxied to this origin (scheme, host, optional port), e.g. <span class="icode">https://example.com:8000</span>.  If you include a request path, query string, etc, it will be accepted but ignored.<br />
						<b>Failover:</b> You may add more destinations, in order of priority.  WebProxy connects to the first destination that is available.  If a destination does not accept a connection within {{failoverTimeoutText}}, it is moved to the end of the list and the next destination is tried for the same request.  A moved destination is checked about once per minute, and is returned to its original position when it accepts a connection again.  Only connection failures cause failover; once a request has been sent to a destination, it is never resent to another.<br />
						<template v-if="showTunnelSelect"><b>Tunnels:</b> When a destination uses a tunnel, the WebProxy Tunnel Client connects to the destination on WebProxy's behalf, so <span class="icode">http://127.0.0.1:8080</span> means port 8080 on the tunnel client's computer.  Configure tunnels in the Tunnels tab.</template>
					</div>
				</div>
				<div class="flexRow" v-if="destinationOriginIsHttps">
					<label><input type="checkbox" v-model="exitpoint.proxyAcceptAnyCertificate" /> Skip Certificate Validation for Destination Origin{{hasFailover ? 's' : ''}}</label>
				</div>
				<div class="flexRow">
					<label>Destination Host Header</label>
					<input type="text" v-model="exitpoint.destinationHostHeader" autocomplete="off" />
					<div class="comment" v-if="store.showHelp">If you need to override the host string used in outgoing proxy requests (for the Host header and TLS Server Name Indication), provide the host string here.  Otherwise leave this empty and the host from the Destination Origin will be used. DO NOT include a port number, even if using a non-standard port.  The port number will be added automatically where appropriate.</div>
				</div>
				<div class="flexRow">
					<label><input type="checkbox" v-model="exitpoint.useConnectionKeepAlive" /> Use <span class="icode">Connection: keep-alive</span></label>
					<div class="comment" v-if="store.showHelp">Enabled by default for performance reasons, you can disable this to force a new connection to be made to the destination server for every request.</div>
				</div>
				<div class="flexRow">
					<label>Connect Timeout (seconds)</label>
					<input type="number" v-model="exitpoint.connectTimeoutSec" min="1" max="60" autocomplete="off" />
					<div class="comment" v-if="store.showHelp">
						The connection timeout, in seconds.  Min: 1, Max: 60, Default: 10.<br />
						This timeout applies only to the Connect operation (when connecting to the destination server to faciliate proxying).
					</div>
				</div>
				<div class="flexRow">
					<label>Network Timeout (seconds)</label>
					<input type="number" v-model="exitpoint.networkTimeoutSec" min="1" max="600" autocomplete="off" />
					<div class="comment" v-if="store.showHelp">
						The send and receive timeout for other time-sensitive network operations, in seconds.  Min: 1, Max: 600, Default: 15.<br />
						This timeout applies to:<br />
						<ul>
							<li>Reading the HTTP request body from the client.</li>
							<li>Reading the HTTP response header from the destination server.</li>
							<li>All other proxy operations that send data on a network socket.</li>
						</ul>
						If a destination sometimes has slow time-to-first-byte, you may need to increase this timeout.<br />
						This timeout does not apply when reading a response body or websocket data because these actions often sit idle for extended periods of time.
					</div>
				</div>
			</template>
			<div class="dashedBorder">
				<div>
					<label><input type="checkbox" v-model="exitpoint.autoCertificate" /> Automatic Certificate from LetsEncrypt</label>
					<div class="comment" v-if="store.showHelp">If enabled, certificates for this host will be obtained and managed automatically via LetsEncrypt.  Automatic certificate management will only work if this exitpoint is mapped to an entrypoint that is reachable on the internet at 'http://host:80/' or 'https://host:443/' or can be validated via a configured DNS service.  Wildcards are not allowed in [Host Binding] when using this option, unless you have enabled DNS validation.</div>
				</div>
				<div v-if="!exitpoint.autoCertificate">
					<label><input type="checkbox" v-model="exitpoint.allowGenerateSelfSignedCertificate" /> Generate Self-Signed Certificate if Missing</label>
					<div class="comment" v-if="store.showHelp">If enabled, and the certificate does not exist, a self-signed certificate will be created automatically.</div>
				</div>
				<template v-if="exitpoint.autoCertificate">
					<div v-if="store.cloudflareApiToken">
						<label><input type="checkbox" v-model="exitpoint.cloudflareDnsValidation" />Use DNS-01 Validation (via Cloudflare)</label>
						<div class="comment" v-if="store.showHelp">If enabled, domain validation will be performed if possible via the <span class="icode">DNS-01</span> method using your configured Cloudflare API Token.  <span class="icode">DNS-01</span> validation does not require the WebProxy service to be accessible on any public port.</div>
					</div>
					<div>
						<input type="button" value="Force Renew Certificate" @click="$emit('renew')" />
					</div>
				</template>
				<div class="flexRow" v-if="!exitpoint.autoCertificate">
					<label>Certificate Path</label>
					<input type="text" v-model="exitpoint.certificatePath" class="certificatePathInput" placeholder="Path to the certificate file (pfx)" title="Path to the certificate file (pfx)" autocomplete="off" />
					<UploadFileControl label="Upload Certificate" acceptFileExtension=".pfx" @upload="uploadCertClicked" />
					<div class="comment" v-if="store.showHelp">Path to the certificate file (pfx). If omitted, a path will be automatically assigned upon first use.</div>
				</div>
			</div>
			<div class="middlewares">
				<MiddlewareSelector v-model="exitpoint.middlewares"></MiddlewareSelector>
			</div>
			<div class="plugins">
				<PluginSelector v-model="exitpoint.plugins"></PluginSelector>
			</div>
		</template>
	</PrimaryContainer>
</template>

<script>
	import MiddlewareSelector from './MiddlewareSelector.vue';
	import PluginSelector from './PluginSelector.vue';
	import store from '/src/library/store';
	import UploadFileControl from '/src/components/UploadFileControl.vue';
	import PrimaryContainer from '/src/components/PrimaryContainer.vue';

	let destinationIdCounter = 1000000;
	export default {
		components: { MiddlewareSelector, PluginSelector, UploadFileControl, PrimaryContainer },
		props: {
			exitpoint: Object,
			allMiddlewares: {
				type: Array,
				default: []
			}
		},
		data()
		{
			return {
				store,
				hostTitle: "DNS hostname template.\n\nIn order to access this Exitpoint, a client must request a host which matches this template.\n\nNull or empty string will make this Exitpoint be unreachable by a standard HTTP client.\n\nAny number of '*' characters can be used as wildcards where each '*' means 0 or more characters.  Wildcard matches are lower priority than exact host matches.",
				expanded: true
			};
		},
		created()
		{
			this.expanded = false;
		},
		computed:
		{
			availableExitpointTypes()
			{
				return store.exitpointTypes;
			},
			destinationOriginIsHttps()
			{
				if (!this.exitpoint)
					return false;
				let isHttps = o => o && o.toLowerCase().indexOf("https:") === 0;
				if (isHttps(this.exitpoint.destinationOrigin))
					return true;
				if (this.exitpoint.failoverDestinations)
					for (let i = 0; i < this.exitpoint.failoverDestinations.length; i++)
						if (isHttps(this.exitpoint.failoverDestinations[i].origin))
							return true;
				return false;
			},
			hasFailover()
			{
				return this.exitpoint.failoverDestinations && this.exitpoint.failoverDestinations.length > 0;
			},
			showTunnelSelect()
			{
				return (store.tunnels && store.tunnels.length > 0) || !!this.exitpoint.destinationTunnel || (this.exitpoint.failoverDestinations && this.exitpoint.failoverDestinations.some(d => d.tunnel));
			},
			failoverTimeoutText()
			{
				let t = Math.min(3, parseInt(this.exitpoint.connectTimeoutSec) || 10);
				return t + " second" + (t === 1 ? "" : "s");
			}

		},
		methods:
		{
			tunnelExists(name)
			{
				return store.tunnels && store.tunnels.some(t => t.name === name);
			},
			getDestinationList()
			{
				let list = [{ origin: this.exitpoint.destinationOrigin, tunnel: this.exitpoint.destinationTunnel }];
				if (this.exitpoint.failoverDestinations)
					list = list.concat(this.exitpoint.failoverDestinations);
				return list;
			},
			setDestinationList(list)
			{
				this.exitpoint.destinationOrigin = list[0].origin;
				this.exitpoint.destinationTunnel = list[0].tunnel || "";
				let rest = [];
				for (let i = 1; i < list.length; i++)
					rest.push({ origin: list[i].origin, tunnel: list[i].tunnel || "", uniqueId: list[i].uniqueId || destinationIdCounter++ });
				this.exitpoint.failoverDestinations = rest;
			},
			addDestination()
			{
				if (!this.exitpoint.failoverDestinations)
					this.exitpoint.failoverDestinations = [];
				this.exitpoint.failoverDestinations.push({ origin: "", tunnel: "", uniqueId: destinationIdCounter++ });
			},
			removeDestination(index)
			{
				let list = this.getDestinationList();
				if (list.length <= 1)
					return;
				list.splice(index, 1);
				this.setDestinationList(list);
			},
			moveDestination(index, direction)
			{
				let list = this.getDestinationList();
				let other = index + direction;
				if (other < 0 || other >= list.length)
					return;
				let tmp = list[index];
				list[index] = list[other];
				list[other] = tmp;
				this.setDestinationList(list);
			},
			async uploadCertClicked(selectedFileBase64)
			{
				this.$emit('uploadCert', { exitpoint: this.exitpoint, certificateBase64: selectedFileBase64 });
			}
		},
		watch:
		{
		}
	};
</script>

<style scoped>
	.destinationList
	{
		display: flex;
		flex-direction: column;
		gap: 4px;
		flex: 1 1 auto;
	}

	.destinationItem
	{
		display: flex;
		flex-wrap: wrap;
		align-items: center;
		gap: 4px;
	}

		.destinationItem .destinationOriginInput
		{
			flex: 1 1 250px;
			min-width: 0;
		}

	.destinationIndex
	{
		min-width: 1.5em;
	}
</style>
