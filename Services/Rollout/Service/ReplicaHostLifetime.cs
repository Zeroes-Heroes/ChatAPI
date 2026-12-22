using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Services.Health.Service;
using Services.Rollout.Interface;

namespace Services.Rollout.Service;

/// <summary>
/// Replaces the default console lifetime so a stop signal drains the replica BEFORE the host stops.
/// The console lifetime calls <see cref="IHostApplicationLifetime.StopApplication"/> straight from the
/// signal, and SignalR closes every connection on <c>ApplicationStopping</c>, so nothing registered on
/// the host's own stop path can still reach a connection with a notice.
/// </summary>
public sealed class ReplicaHostLifetime(
	IHostApplicationLifetime applicationLifetime,
	IConnectionDrain drain,
	DependencyHealth health,
	ILogger<ReplicaHostLifetime> logger) : IHostLifetime, IDisposable
{
	private PosixSignalRegistration[] _signals = [];
	private int _stopRequested;

	public Task WaitForStartAsync(CancellationToken cancellationToken)
	{
		_signals =
		[
			PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal),
			PosixSignalRegistration.Create(PosixSignal.SIGQUIT, OnSignal),
			PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal),
		];
		return Task.CompletedTask;
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	/// <summary>Turns readiness off before returning, then drains and stops the host. Only the first call does anything.</summary>
	public Task RequestStopAsync()
	{
		if (Interlocked.Exchange(ref _stopRequested, 1) == 1)
		{
			return Task.CompletedTask;
		}

		health.BeginDraining();
		return Task.Run(async () =>
		{
			try
			{
				await drain.DrainReplicaAsync(CancellationToken.None);
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Draining before shutdown failed; stopping anyway.");
			}
			finally
			{
				applicationLifetime.StopApplication();
			}
		});
	}

	public void Dispose()
	{
		foreach (PosixSignalRegistration signal in _signals)
		{
			signal.Dispose();
		}
	}

	private void OnSignal(PosixSignalContext context)
	{
		context.Cancel = true;
		_ = RequestStopAsync();
	}
}
