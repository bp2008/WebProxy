using BPUtil;
using System;
using System.Drawing;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Windows.Forms;
using WebProxy.Tunnel;

namespace WebProxyTunnelClient
{
	/// <summary>
	/// Configuration GUI for the WebProxy Tunnel Client.
	/// </summary>
	public class ConfigForm : Form
	{
		private readonly TextBox txtServerUrl = new TextBox();
		private readonly TextBox txtSecretKey = new TextBox();
		private readonly CheckBox cbShowKey = new CheckBox();
		private readonly CheckBox cbAcceptAnyCert = new CheckBox();
		private readonly CheckBox cbAllowRemoteHosts = new CheckBox();
		private readonly Label lblStatus = new Label();
		private readonly Button btnSave = new Button();
		private readonly Button btnCancel = new Button();
		private readonly Timer statusTimer = new Timer();
		private bool loading = true;

		public ConfigForm()
		{
			Text = "WebProxy Tunnel Client " + TunnelClientManager.ClientVersion + " Configuration";
			FormBorderStyle = FormBorderStyle.FixedDialog;
			MaximizeBox = false;
			MinimizeBox = false;
			StartPosition = FormStartPosition.CenterScreen;
			AutoScaleMode = AutoScaleMode.Font;
			Font = new Font("Segoe UI", 9F);
			ClientSize = new Size(600, 520);

			int y = 12;
			AddLabel("Server URL (the address of a WebProxy Exitpoint of type \"TunnelServer\"; must be https):", y);
			y += 20;
			txtServerUrl.SetBounds(12, y, 576, 23);
			Controls.Add(txtServerUrl);
			y += 32;

			AddLabel("Secret Key (shown once by the WebProxy Admin Console when the tunnel key was generated):", y);
			y += 20;
			txtSecretKey.SetBounds(12, y, 576, 23);
			txtSecretKey.UseSystemPasswordChar = true;
			Controls.Add(txtSecretKey);
			y += 26;
			cbShowKey.Text = "Show secret key";
			cbShowKey.SetBounds(12, y, 300, 22);
			cbShowKey.CheckedChanged += (s, e) => txtSecretKey.UseSystemPasswordChar = !cbShowKey.Checked;
			Controls.Add(cbShowKey);
			y += 32;

			cbAllowRemoteHosts.Text = "Allow connections to remote hosts";
			cbAllowRemoteHosts.SetBounds(12, y, 576, 22);
			Controls.Add(cbAllowRemoteHosts);
			y += 22;
			Label lblRemote = AddLabel("When unchecked (recommended), the tunnel can only reach software running on this computer.  When checked, the WebProxy server can use this tunnel to connect to any host that this computer can reach.", y, 40);
			lblRemote.ForeColor = SystemColors.GrayText;
			y += 48;

			cbAcceptAnyCert.Text = "Accept any server certificate (UNSAFE)";
			cbAcceptAnyCert.SetBounds(12, y, 576, 22);
			cbAcceptAnyCert.CheckedChanged += cbAcceptAnyCert_CheckedChanged;
			Controls.Add(cbAcceptAnyCert);
			y += 22;
			Label lblCert = AddLabel("Only for testing.  If checked, anyone who can intercept this computer's network traffic can impersonate the WebProxy server and gain access to everything this tunnel can reach.", y, 40);
			lblCert.ForeColor = Color.DarkRed;
			y += 50;

			GroupBox grpStatus = new GroupBox();
			grpStatus.Text = "Service Status";
			grpStatus.SetBounds(12, y, 576, 170);
			lblStatus.SetBounds(10, 20, 556, 140);
			grpStatus.Controls.Add(lblStatus);
			Controls.Add(grpStatus);
			y += 180;

			btnSave.Text = "Save";
			btnSave.SetBounds(ClientSize.Width - 180, ClientSize.Height - 38, 80, 28);
			btnSave.Click += btnSave_Click;
			Controls.Add(btnSave);
			btnCancel.Text = "Cancel";
			btnCancel.SetBounds(ClientSize.Width - 92, ClientSize.Height - 38, 80, 28);
			btnCancel.Click += (s, e) => Close();
			Controls.Add(btnCancel);
			AcceptButton = btnSave;
			CancelButton = btnCancel;

			ClientSettings settings = TunnelClientService.settings ?? new ClientSettings();
			txtServerUrl.Text = settings.serverUrl;
			txtSecretKey.Text = settings.secretKey;
			cbAcceptAnyCert.Checked = settings.acceptAnyCertificate;
			cbAllowRemoteHosts.Checked = settings.allowRemoteHosts;
			loading = false;

			statusTimer.Interval = 2000;
			statusTimer.Tick += (s, e) => UpdateStatus();
			statusTimer.Start();
			UpdateStatus();
		}
		private Label AddLabel(string text, int y, int height = 18)
		{
			Label lbl = new Label();
			lbl.Text = text;
			lbl.SetBounds(12, y, 576, height);
			Controls.Add(lbl);
			return lbl;
		}
		private void cbAcceptAnyCert_CheckedChanged(object sender, EventArgs e)
		{
			if (loading || !cbAcceptAnyCert.Checked)
				return;
			DialogResult result = MessageBox.Show(this, "WARNING: Accepting any server certificate is UNSAFE."
				+ Environment.NewLine + Environment.NewLine
				+ "The tunnel client will not verify that it is connected to your WebProxy server.  Anyone who can intercept or redirect this computer's network traffic could impersonate the server and use this tunnel to access software on this computer"
				+ (cbAllowRemoteHosts.Checked ? " and on your network" : "") + "."
				+ Environment.NewLine + Environment.NewLine
				+ "Only enable this for testing, or if you understand and accept the risk."
				+ Environment.NewLine + Environment.NewLine
				+ "Accept any server certificate?", "Unsafe Setting", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
			if (result != DialogResult.Yes)
				cbAcceptAnyCert.Checked = false;
		}
		private void btnSave_Click(object sender, EventArgs e)
		{
			string serverUrl = txtServerUrl.Text.Trim();
			string secretKey = txtSecretKey.Text.Trim();
			try
			{
				if (serverUrl != "")
					ClientSettings.GetConnectUrl(serverUrl);
				if (secretKey != "")
				{
					byte[] d, x, y;
					TunnelProtocol.ParseSecretKey(secretKey, out d, out x, out y);
				}
			}
			catch (Exception ex)
			{
				MessageBox.Show(this, ex.Message, "Invalid Configuration", MessageBoxButtons.OK, MessageBoxIcon.Error);
				return;
			}

			ClientSettings settings = TunnelClientService.settings;
			if (settings == null)
				TunnelClientService.settings = settings = new ClientSettings();
			settings.serverUrl = serverUrl;
			settings.secretKey = secretKey;
			settings.acceptAnyCertificate = cbAcceptAnyCert.Checked;
			settings.allowRemoteHosts = cbAllowRemoteHosts.Checked;
			if (!settings.Save())
			{
				MessageBox.Show(this, "Failed to save the settings file: " + settings.GetFullFilePath(), "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
				return;
			}

			try
			{
				using (ServiceController sc = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName == Program.ServiceName))
				{
					if (sc == null)
						MessageBox.Show(this, "Settings saved.  The service is not installed yet.  Install and start it using the Service Manager.", "Saved");
					else if (sc.Status == ServiceControllerStatus.Running)
					{
						if (MessageBox.Show(this, "Settings saved.  The service must be restarted for the changes to take effect.  Restart it now?", "Saved", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
						{
							Cursor = Cursors.WaitCursor;
							try
							{
								sc.Stop();
								sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
								sc.Start();
								sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
							}
							finally
							{
								Cursor = Cursors.Default;
							}
						}
					}
					else
						MessageBox.Show(this, "Settings saved.  The changes will take effect when the service is started.", "Saved");
				}
			}
			catch (Exception ex)
			{
				MessageBox.Show(this, "Settings saved, but the service could not be restarted: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
			Close();
		}
		private void UpdateStatus()
		{
			ClientStatus s = ClientStatus.Load(Globals.WritableDirectoryBase);
			StringBuilder sb = new StringBuilder();
			if (s == null)
				sb.AppendLine("No status is available.  The service has not run yet.");
			else
			{
				bool stale = (DateTime.Now - s.updated).TotalSeconds > 15;
				if (stale)
					sb.AppendLine("The service is not running.  Last status (" + s.updated + "):");
				sb.AppendLine("State: " + s.state + (s.state == "Connected" ? " (" + s.connectedCount + " of " + s.desiredCount + " connections)" : ""));
				if (!string.IsNullOrEmpty(s.tunnelName))
					sb.AppendLine("Tunnel: " + s.tunnelName + (string.IsNullOrEmpty(s.serverVersion) ? "" : " on WebProxy " + s.serverVersion));
				if (s.lastConnected != null)
					sb.AppendLine("Last connected: " + s.lastConnected);
				sb.AppendLine("Active connections through tunnel: " + s.activeStreams + "    Sent: " + StringUtil.FormatDiskBytes(s.bytesSent) + "    Received: " + StringUtil.FormatDiskBytes(s.bytesReceived));
				if (!string.IsNullOrEmpty(s.requiredClientVersion))
					sb.AppendLine("UPDATE REQUIRED: The server requires tunnel client version " + s.requiredClientVersion + " or newer.");
				else if (!string.IsNullOrEmpty(s.latestClientVersion) && TunnelClientManager.IsNewerVersion(s.latestClientVersion, TunnelClientManager.ClientVersion))
					sb.AppendLine("Update available: version " + s.latestClientVersion);
				if (s.retryAfter != null)
					sb.AppendLine("Next attempt: " + s.retryAfter);
				if (!string.IsNullOrEmpty(s.lastError))
					sb.AppendLine("Last error" + (s.lastErrorTime == null ? "" : " (" + s.lastErrorTime + ")") + ": " + s.lastError);
			}
			lblStatus.Text = sb.ToString();
		}
		protected override void OnFormClosed(FormClosedEventArgs e)
		{
			statusTimer.Stop();
			statusTimer.Dispose();
			base.OnFormClosed(e);
		}
	}
}
