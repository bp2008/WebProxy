using BPUtil;
using System;
using System.ServiceProcess;

namespace WebProxyTunnelClient
{
	/// <summary>
	/// The WebProxy Tunnel Client Windows service.
	/// </summary>
	public class TunnelClientService : ServiceBase
	{
		/// <summary>
		/// Settings, loaded automatically by BPUtil's AppInit.
		/// </summary>
		public static ClientSettings settings;
		private TunnelClientManager manager;

		public TunnelClientService()
		{
			ServiceName = Program.ServiceName;
			CanStop = true;
			CanShutdown = true;
			AutoLog = true;
		}
		protected override void OnStart(string[] args)
		{
			Logger.Info("WebProxy Tunnel Client " + TunnelClientManager.ClientVersion + " starting.");
			manager = new TunnelClientManager(settings.Clone(), Globals.WritableDirectoryBase);
			manager.Start();
		}
		protected override void OnStop()
		{
			Logger.Info("WebProxy Tunnel Client stopping.");
			manager?.Stop();
			manager = null;
		}
		protected override void OnShutdown()
		{
			OnStop();
		}
	}
}
