<template>
	<PrimaryContainer class="tunnelEditor" title="Tunnel" :name="tunnel.name">
		<div class="flexRow">
			<label><b>Name</b></label>
			<input type="text" v-model="tunnel.name" class="nameInput" autocomplete="off" />
			<div class="comment" v-if="store.showHelp">Exitpoint destinations refer to tunnels by name.  If you rename a tunnel, you must manually update all Exitpoints that use it.</div>
		</div>
		<div class="flexRow">
			<label>Connection Count</label>
			<input type="number" v-model.number="tunnel.connectionCount" min="1" max="32" autocomplete="off" />
			<div class="comment" v-if="store.showHelp">The number of simultaneous connections the tunnel client should maintain to this server (1-32, default 2).  New tunneled connections are distributed among them in round-robin order.  More than one connection improves resilience and can improve throughput on lossy networks.</div>
		</div>
		<div class="flexRow">
			<label>Key</label>
			<span v-if="tunnel.publicKey" class="keyStatus">Configured <span class="publicKey" :title="'Public key: ' + tunnel.publicKey">({{shortPublicKey}})</span></span>
			<span v-else class="keyStatus errorText">No key.  This tunnel can not be used until a key is generated.</span>
			<input type="button" :value="tunnel.publicKey ? 'Generate New Key' : 'Generate Key'" @click="generateKey" />
			<div class="comment" v-if="store.showHelp">WebProxy stores only the public half of the key.  The secret key is shown once, when it is generated, and must be entered into the WebProxy Tunnel Client.  Generating a new key disconnects any tunnel client using the old key once you save changes.</div>
		</div>
		<div class="secretKeyBox" v-if="secretKey">
			<div><b>Secret Key</b> — copy this into the WebProxy Tunnel Client now.  It will not be shown again.</div>
			<div class="secretKeyRow">
				<input type="text" readonly :value="secretKey" class="secretKeyInput" @focus="$event.target.select()" />
				<input type="button" value="Copy" @click="copySecretKey" />
			</div>
			<div class="comment">The new key takes effect when you click <b>Save Changes</b>.</div>
		</div>
		<div class="tunnelHelp" v-if="store.showHelp">
			<p>To use this tunnel:</p>
			<ol>
				<li>Create an Exitpoint of type <span class="icode">TunnelServer</span> with a Host Binding that the tunnel client can reach, and route an HTTPS-enabled Entrypoint to it.</li>
				<li>Install the WebProxy Tunnel Client on the computer that can reach the destination software.  Configure it with the URL of the TunnelServer Exitpoint (e.g. <span class="icode">https://tunnel.example.com/WebProxyTunnel</span>) and this tunnel's secret key.</li>
				<li>In any WebProxy Exitpoint, choose this tunnel for a destination.  The destination origin is then resolved and connected to by the tunnel client, so <span class="icode">http://127.0.0.1:8080</span> means port 8080 on the tunnel client's computer.</li>
			</ol>
		</div>
	</PrimaryContainer>
</template>

<script>
	import store from '/src/library/store';
	import ExecAPI from '/src/library/API';
	import PrimaryContainer from '/src/components/PrimaryContainer.vue';

	export default {
		components: { PrimaryContainer },
		props: {
			tunnel: Object
		},
		data()
		{
			return {
				store,
				secretKey: ""
			};
		},
		computed:
		{
			shortPublicKey()
			{
				let k = this.tunnel.publicKey;
				if (!k)
					return "";
				return k.substr(0, 8) + "…" + k.substr(k.length - 8);
			}
		},
		methods:
		{
			async generateKey()
			{
				if (this.tunnel.publicKey && !confirm("Generate a new key for tunnel \"" + this.tunnel.name + "\"?\n\nAfter you save changes, tunnel clients using the old key will be disconnected until they are configured with the new secret key."))
					return;
				try
				{
					const response = await ExecAPI("Configuration/GenerateTunnelKey");
					if (!response.success)
					{
						toaster.error(response.error);
						return;
					}
					this.tunnel.publicKey = response.publicKey;
					this.secretKey = response.secretKey;
				}
				catch (ex)
				{
					console.error(ex);
					toaster.error(ex);
				}
			},
			async copySecretKey()
			{
				try
				{
					await navigator.clipboard.writeText(this.secretKey);
					toaster.success("Secret key copied to clipboard.");
				}
				catch (ex)
				{
					toaster.error("Unable to copy automatically.  Please select the text and copy it manually.");
				}
			}
		}
	};
</script>

<style scoped>
	.keyStatus
	{
		margin-right: 10px;
	}

	.publicKey
	{
		font-family: monospace;
		opacity: 0.8;
	}

	.secretKeyBox
	{
		border: 2px solid #CC8800;
		border-radius: 4px;
		padding: 8px;
		margin: 8px 0px;
	}

	.secretKeyRow
	{
		display: flex;
		gap: 6px;
		margin: 6px 0px;
	}

	.secretKeyInput
	{
		flex: 1 1 auto;
		font-family: monospace;
		min-width: 0;
	}

	.tunnelHelp p
	{
		margin: 4px 0px;
	}
</style>
