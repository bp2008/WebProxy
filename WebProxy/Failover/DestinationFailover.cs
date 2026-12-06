using BPUtil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using WebProxy.Tunnel;

namespace WebProxy.Failover
{
	/// <summary>
	/// <para>Implements multipath failover for Exitpoints of type WebProxy which have more than one destination.</para>
	/// <para>Destinations are tried in their configured order, except that a destination which fails to accept a connection is demoted to the lowest priority.  Demoted destinations are health checked periodically (by opening a TCP connection) and are restored to their configured position as soon as a connection succeeds.</para>
	/// </summary>
	public static class DestinationFailover
	{
		/// <summary>
		/// When an Exitpoint has more than one destination, the connect timeout used for each destination is no longer than this.
		/// </summary>
		public const int FailoverConnectTimeoutMs = 3000;
		/// <summary>
		/// A demoted destination is health checked at this interval.
		/// </summary>
		public const int HealthCheckIntervalMs = 60000;
		/// <summary>
		/// Timeout for a health check connection attempt.
		/// </summary>
		public const int HealthCheckTimeoutMs = 3000;

		private static readonly object stateLock = new object();
		private static Dictionary<string, ExitpointState> statesByExitpointName = new Dictionary<string, ExitpointState>();
		private static long demotionCounter = 0;
		private static Timer healthCheckTimer;
		private static CancellationTokenSource cts;

		#region Lifecycle
		/// <summary>
		/// Starts the health check timer.
		/// </summary>
		public static void Start()
		{
			lock (stateLock)
			{
				if (healthCheckTimer != null)
					return;
				cts = new CancellationTokenSource();
				healthCheckTimer = new Timer(OnHealthCheckTimer, null, 5000, 5000);
			}
		}
		/// <summary>
		/// Stops the health check timer.
		/// </summary>
		public static void Stop()
		{
			lock (stateLock)
			{
				healthCheckTimer?.Dispose();
				healthCheckTimer = null;
				cts?.Cancel();
				cts = null;
			}
		}
		/// <summary>
		/// Discards failover state for Exitpoints which no longer exist or whose destinations have changed.
		/// </summary>
		/// <param name="s">The new settings.</param>
		public static void OnSettingsChanged(Settings s)
		{
			lock (stateLock)
			{
				Dictionary<string, ExitpointState> newMap = new Dictionary<string, ExitpointState>();
				foreach (Exitpoint e in s.exitpoints ?? new List<Exitpoint>())
				{
					if (e?.name == null || e.type != ExitpointType.WebProxy)
						continue;
					if (statesByExitpointName.TryGetValue(e.name, out ExitpointState existing) && existing.Signature == GetSignature(e))
						newMap[e.name] = existing;
				}
				statesByExitpointName = newMap;
			}
		}
		#endregion

		#region Destination Ordering
		/// <summary>
		/// Returns the Exitpoint's destinations in the order they should be tried right now.  Healthy destinations come first, in configured order, followed by demoted destinations in the order they were demoted.
		/// </summary>
		/// <param name="exitpoint">Exitpoint of type WebProxy.</param>
		public static ExitpointDestination[] GetOrderedDestinations(Exitpoint exitpoint)
		{
			ExitpointDestination[] all = exitpoint.GetAllDestinations();
			if (all.Length < 2)
				return all;
			lock (stateLock)
			{
				if (!statesByExitpointName.TryGetValue(exitpoint.name, out ExitpointState state) || state.Signature != GetSignature(exitpoint))
					return all; // Nothing has been demoted.
				return state.Destinations
					.OrderBy(d => d.Demoted ? 1 : 0)
					.ThenBy(d => d.Demoted ? d.DemotionOrder : d.ConfiguredIndex)
					.Select(d => d.Destination)
					.ToArray();
			}
		}
		/// <summary>
		/// Returns the connect timeout to use for each destination of this Exitpoint.
		/// </summary>
		/// <param name="exitpoint">Exitpoint of type WebProxy.</param>
		/// <param name="destinationCount">The number of destinations the Exitpoint has.</param>
		public static int GetConnectTimeoutMs(Exitpoint exitpoint, int destinationCount)
		{
			int ms = NumberUtil.Clamp(exitpoint.connectTimeoutSec, 1, 60) * 1000;
			if (destinationCount > 1)
				ms = Math.Min(ms, FailoverConnectTimeoutMs);
			return ms;
		}
		/// <summary>
		/// Reports that a connection to the destination could not be established.  If the Exitpoint has multiple destinations, the destination is demoted to the lowest priority.
		/// </summary>
		/// <param name="exitpoint">Exitpoint of type WebProxy.</param>
		/// <param name="destination">The destination which failed.</param>
		/// <param name="error">Description of the failure.</param>
		public static void ReportFailure(Exitpoint exitpoint, ExitpointDestination destination, string error)
		{
			ExitpointDestination[] all = exitpoint.GetAllDestinations();
			if (all.Length < 2)
				return;
			lock (stateLock)
			{
				ExitpointState state = GetOrCreateState(exitpoint, all);
				DestinationState d = state.Find(destination);
				if (d == null)
					return;
				d.LastError = error;
				d.LastFailure = DateTime.Now;
				if (!d.Demoted)
				{
					d.Demoted = true;
					d.DemotedAt = DateTime.Now;
					d.NextHealthCheck = DateTime.UtcNow.AddMilliseconds(HealthCheckIntervalMs);
					Logger.Info("Failover: Exitpoint \"" + exitpoint.name + "\" destination " + destination + " was demoted because a connection could not be established: " + error);
				}
				// Each failure moves the destination to the end of the demoted list, so the destination that failed least recently is tried first among demoted destinations.
				d.DemotionOrder = Interlocked.Increment(ref demotionCounter);
			}
		}
		/// <summary>
		/// Reports that a connection to the destination was established.  If the destination was demoted, it is restored to its configured priority.
		/// </summary>
		/// <param name="exitpoint">Exitpoint of type WebProxy.</param>
		/// <param name="destination">The destination which succeeded.</param>
		public static void ReportSuccess(Exitpoint exitpoint, ExitpointDestination destination)
		{
			lock (stateLock)
			{
				if (!statesByExitpointName.TryGetValue(exitpoint.name, out ExitpointState state) || state.Signature != GetSignature(exitpoint))
					return;
				DestinationState d = state.Find(destination);
				if (d != null)
					Restore(state, d, "a connection succeeded");
			}
		}
		private static void Restore(ExitpointState state, DestinationState d, string reason)
		{
			d.LastSuccess = DateTime.Now;
			if (d.Demoted)
			{
				d.Demoted = false;
				d.DemotionOrder = 0;
				Logger.Info("Failover: Exitpoint \"" + state.ExitpointName + "\" destination " + d.Destination + " was restored because " + reason + ".");
			}
		}
		private static ExitpointState GetOrCreateState(Exitpoint exitpoint, ExitpointDestination[] all)
		{
			string signature = GetSignature(exitpoint);
			if (!statesByExitpointName.TryGetValue(exitpoint.name, out ExitpointState state) || state.Signature != signature)
			{
				state = new ExitpointState(exitpoint.name, signature, all);
				statesByExitpointName[exitpoint.name] = state;
			}
			return state;
		}
		private static string GetSignature(Exitpoint exitpoint)
		{
			return string.Join("\n", exitpoint.GetAllDestinations().Select(d => d.GetKey()));
		}
		#endregion

		#region Health Checks
		private static void OnHealthCheckTimer(object ignored)
		{
			try
			{
				CancellationToken cancellationToken;
				List<Tuple<ExitpointState, DestinationState>> due = new List<Tuple<ExitpointState, DestinationState>>();
				lock (stateLock)
				{
					if (cts == null)
						return;
					cancellationToken = cts.Token;
					DateTime now = DateTime.UtcNow;
					foreach (ExitpointState state in statesByExitpointName.Values)
					{
						foreach (DestinationState d in state.Destinations)
						{
							if (d.Demoted && !d.HealthCheckInProgress && d.NextHealthCheck <= now)
							{
								d.HealthCheckInProgress = true;
								due.Add(Tuple.Create(state, d));
							}
						}
					}
				}
				foreach (Tuple<ExitpointState, DestinationState> item in due)
					_ = HealthCheckAsync(item.Item1, item.Item2, cancellationToken);
			}
			catch (Exception ex)
			{
				WebProxyService.ReportError(ex, "DestinationFailover health check timer");
			}
		}
		private static async Task HealthCheckAsync(ExitpointState state, DestinationState d, CancellationToken cancellationToken)
		{
			string error = null;
			try
			{
				await ProbeAsync(d.Destination, cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				error = ex.FlattenMessages();
			}
			lock (stateLock)
			{
				d.HealthCheckInProgress = false;
				d.LastHealthCheck = DateTime.Now;
				if (cancellationToken.IsCancellationRequested)
					return;
				if (error == null)
					Restore(state, d, "a health check succeeded");
				else
				{
					d.LastError = error;
					d.NextHealthCheck = DateTime.UtcNow.AddMilliseconds(HealthCheckIntervalMs);
				}
			}
		}
		/// <summary>
		/// Opens and immediately closes a TCP connection to the destination.  Throws an exception if the connection can not be established.
		/// </summary>
		private static async Task ProbeAsync(ExitpointDestination destination, CancellationToken cancellationToken)
		{
			Uri uri = new Uri(destination.origin);
			using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
			{
				timeout.CancelAfter(HealthCheckTimeoutMs);
				try
				{
					if (!string.IsNullOrWhiteSpace(destination.tunnel))
					{
						using (Stream s = await TunnelManager.OpenStreamAsync(destination.tunnel, uri.DnsSafeHost, uri.Port, HealthCheckTimeoutMs, timeout.Token).ConfigureAwait(false))
						{
						}
					}
					else
					{
						IPAddress ip = await DnsHelper.GetHostAddressAsync(uri.DnsSafeHost, timeout.Token).ConfigureAwait(false);
						using (TcpClient client = new TcpClient(ip.AddressFamily))
							await client.ConnectAsync(ip, uri.Port, timeout.Token).ConfigureAwait(false);
					}
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
				{
					throw new TimeoutException("Health check connection timed out after " + HealthCheckTimeoutMs + "ms.");
				}
			}
		}
		#endregion

		#region Status
		/// <summary>
		/// Returns failover status for each Exitpoint that has more than one destination.
		/// </summary>
		/// <param name="s">Settings</param>
		public static ExitpointFailoverStatus[] GetStatus(Settings s)
		{
			List<ExitpointFailoverStatus> result = new List<ExitpointFailoverStatus>();
			lock (stateLock)
			{
				foreach (Exitpoint e in s.exitpoints ?? new List<Exitpoint>())
				{
					if (e?.name == null || e.type != ExitpointType.WebProxy)
						continue;
					ExitpointDestination[] all = e.GetAllDestinations();
					if (all.Length < 2)
						continue;
					statesByExitpointName.TryGetValue(e.name, out ExitpointState state);
					if (state != null && state.Signature != GetSignature(e))
						state = null;
					ExitpointDestination[] ordered = state == null ? all : state.Destinations
						.OrderBy(d => d.Demoted ? 1 : 0)
						.ThenBy(d => d.Demoted ? d.DemotionOrder : d.ConfiguredIndex)
						.Select(d => d.Destination)
						.ToArray();
					ExitpointFailoverStatus es = new ExitpointFailoverStatus();
					es.exitpointName = e.name;
					es.destinations = all.Select((d, i) =>
					{
						DestinationState ds = state?.Destinations[i];
						return new DestinationStatus()
						{
							origin = d.origin,
							tunnel = d.tunnel,
							configuredPriority = i + 1,
							currentPriority = Array.IndexOf(ordered, ds?.Destination ?? d) + 1,
							demoted = ds?.Demoted == true,
							demotedAt = ds?.Demoted == true ? ds.DemotedAt : (DateTime?)null,
							lastFailure = ds?.LastFailure,
							lastSuccess = ds?.LastSuccess,
							lastHealthCheck = ds?.LastHealthCheck,
							lastError = ds?.LastError
						};
					}).ToArray();
					result.Add(es);
				}
			}
			return result.ToArray();
		}
		#endregion

		#region Nested Types
		private class ExitpointState
		{
			public readonly string ExitpointName;
			public readonly string Signature;
			public readonly DestinationState[] Destinations;
			public ExitpointState(string exitpointName, string signature, ExitpointDestination[] all)
			{
				ExitpointName = exitpointName;
				Signature = signature;
				Destinations = all.Select((d, i) => new DestinationState(d, i)).ToArray();
			}
			public DestinationState Find(ExitpointDestination destination)
			{
				DestinationState d = Destinations.FirstOrDefault(x => x.Destination == destination);
				if (d != null)
					return d;
				string key = destination.GetKey();
				return Destinations.FirstOrDefault(x => x.Destination.GetKey() == key);
			}
		}
		private class DestinationState
		{
			public readonly ExitpointDestination Destination;
			public readonly int ConfiguredIndex;
			public bool Demoted;
			public long DemotionOrder;
			public DateTime DemotedAt;
			public DateTime NextHealthCheck;
			public bool HealthCheckInProgress;
			public DateTime? LastFailure;
			public DateTime? LastSuccess;
			public DateTime? LastHealthCheck;
			public string LastError;
			public DestinationState(ExitpointDestination destination, int configuredIndex)
			{
				Destination = destination;
				ConfiguredIndex = configuredIndex;
			}
		}
		#endregion
	}
	/// <summary>
	/// Failover status of one Exitpoint.
	/// </summary>
	public class ExitpointFailoverStatus
	{
		public string exitpointName;
		public DestinationStatus[] destinations;
	}
	/// <summary>
	/// Failover status of one destination.
	/// </summary>
	public class DestinationStatus
	{
		public string origin;
		public string tunnel;
		public int configuredPriority;
		public int currentPriority;
		public bool demoted;
		public DateTime? demotedAt;
		public DateTime? lastFailure;
		public DateTime? lastSuccess;
		public DateTime? lastHealthCheck;
		public string lastError;
	}
}
