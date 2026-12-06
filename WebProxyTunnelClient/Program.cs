using BPUtil;
using BPUtil.Forms;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace WebProxyTunnelClient
{
	internal static class Program
	{
		public const string ServiceName = "WebProxyTunnelClient";
		/// <summary>
		/// The main entry point for the application.
		/// </summary>
		/// <param name="args">Command line arguments.  "console [settingsFilePath]" runs the tunnel client in the foreground without the service manager (useful for testing).</param>
		static int Main(string[] args)
		{
			if (args.Length >= 1 && args[0].Equals("console", StringComparison.OrdinalIgnoreCase))
				return RunInForeground(args.Length >= 2 ? args[1] : null);

			// The settings file contains the tunnel secret key, so it is only accessible to Administrators and SYSTEM.  The service manager GUI must run elevated to read and write it (and to install and control the service).
			if (Environment.UserInteractive && !IsAdministrator())
			{
				try
				{
					ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath);
					psi.UseShellExecute = true;
					psi.Verb = "runas";
					Process.Start(psi);
					return 0;
				}
				catch (Win32Exception)
				{
					MessageBox.Show("WebProxy Tunnel Client must be run as an Administrator.", "WebProxy Tunnel Client", MessageBoxButtons.OK, MessageBoxIcon.Error);
					return 1;
				}
			}

			EnableModernTls();
			WindowsServiceInitOptions options = new WindowsServiceInitOptions();
			options.ServiceName = ServiceName;
			options.ServiceManagerButtons_UpdateSettingsFile = false;
			options.ServiceManagerButtons = new ButtonDefinition[]
			{
				new ButtonDefinition("Configure Tunnel", (sender, e) =>
				{
					using (ConfigForm f = new ConfigForm())
						f.ShowDialog();
				})
			};
			AppInit.WindowsService<TunnelClientService>(options);
			return 0;
		}
		/// <summary>
		/// Runs the tunnel client in the foreground until the process is terminated.
		/// </summary>
		private static int RunInForeground(string settingsFilePath)
		{
			EnableModernTls();
			if (!string.IsNullOrWhiteSpace(settingsFilePath))
				settingsFilePath = Path.GetFullPath(settingsFilePath);
			string dir = string.IsNullOrWhiteSpace(settingsFilePath) ? Globals.WritableDirectoryBase : Path.GetDirectoryName(settingsFilePath);
			Directory.CreateDirectory(dir);
			Directory.CreateDirectory(Path.Combine(dir, "Logs"));
			Globals.SetLoggerMonthly(Path.Combine(dir, "Logs") + "/");
			Environment.CurrentDirectory = dir;
			Logger.CatchAll();

			ClientSettings settings = new ClientSettings();
			if (string.IsNullOrWhiteSpace(settingsFilePath))
				settings.Load();
			else
				settings.Load(settingsFilePath);
			Logger.Info("WebProxy Tunnel Client " + TunnelClientManager.ClientVersion + " running in the foreground.");
			TunnelClientManager manager = new TunnelClientManager(settings, dir);
			manager.Start();
			Thread.Sleep(Timeout.Infinite);
			return 0;
		}
		private static bool IsAdministrator()
		{
			try
			{
				using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
					return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
			}
			catch
			{
				return false;
			}
		}
		/// <summary>
		/// .NET Framework 4.5 does not enable TLS 1.2 by default for some APIs.  The tunnel connection specifies its protocols explicitly, but enable modern protocols globally too.
		/// </summary>
		private static void EnableModernTls()
		{
			try
			{
				ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; // 12288 = TLS 1.3
			}
			catch
			{
				try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
			}
		}
	}
}
