using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Health.Service;
using Services.Hubs;
using Services.Hubs.Models;
using Services.Rollout.Interface;
using Services.Rollout.Models;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Utilities.Statics;
using WireContracts = Services.Sync.Contracts;

namespace Services.Rollout.Service;

/// <summary>
/// See <see cref="IConnectionDrain"/>. The notice goes to the connection itself and is awaited (bounded
/// by <see cref="RolloutOptions.NoticeTimeoutMs"/>) before the abort - the reverse of
/// <see cref="Sessions.Service.SessionRevocationNotifier"/>, where enforcement must not wait for a notice;
/// here the notice is the point, because it is what tells the client to reconnect rather than sign out.
/// A sent notice is only queued on the connection, so a drain that ends in the host's stop also waits
/// for the closed connections to finish sending it.
/// </summary>
public sealed class ConnectionDrain(
	ISessionConnectionRegistry registry,
	IHubContext<BaseHub> hubContext,
	DependencyHealth health,
	HubInvocationTracker invocations,
	IOptions<RolloutOptions> options,
	TimeProvider timeProvider,
	ILogger<ConnectionDrain> logger) : IConnectionDrain
{
	private int _operationRunning;

	public ConnectionCount Count()
	{
		IReadOnlyCollection<LiveSessionConnection> connections = registry.Snapshot();
		return new ConnectionCount(connections.Count, Movable(connections).Count(), health.IsDraining);
	}

	public async Task DrainReplicaAsync(CancellationToken ct = default)
	{
		health.BeginDraining();
		await Task.Delay(TimeSpan.FromSeconds(options.Value.ReadinessGraceSeconds), timeProvider, ct);

		LiveSessionConnection[] connections = OldestFirst(registry.Snapshot());
		logger.LogInformation("Draining {Count} connection(s) from this replica.", connections.Length);
		DateTimeOffset deadline = Deadline();
		await MoveAsync(connections, deadline, ct);

		HashSet<string> moved = [.. connections.Select(c => c.ConnectionId)];
		LiveSessionConnection[] late = OldestFirst(registry.Snapshot().Where(c => !moved.Contains(c.ConnectionId)));
		if (late.Length > 0)
		{
			logger.LogInformation("Draining {Count} connection(s) registered during the drain.", late.Length);
			await MoveAsync(late, deadline, ct);
		}

		TimeSpan closeBound = Max(deadline - timeProvider.GetUtcNow(), TimeSpan.FromMilliseconds(options.Value.NoticeTimeoutMs));
		if (!await CompletesWithinAsync(Task.WhenAll(connections.Concat(late).Select(c => c.Closed)), closeBound))
		{
			logger.LogWarning("Drained connections did not all finish closing within {Bound}.", closeBound);
		}
	}

	public bool TryStartDrain(out int connections)
	{
		connections = registry.Snapshot().Count;
		if (!TryEnterOperation())
		{
			return false;
		}

		health.BeginDraining();
		RunInBackground(() => DrainReplicaAsync());
		return true;
	}

	public bool TryStartRebalance(int count, out int selected)
	{
		selected = 0;
		if (health.IsDraining || !TryEnterOperation())
		{
			return false;
		}

		LiveSessionConnection[] chosen = [.. OldestFirst(Movable(registry.Snapshot())).Take(Math.Max(0, count))];
		selected = chosen.Length;
		logger.LogInformation("Rebalancing {Count} connection(s) away from this replica.", chosen.Length);
		RunInBackground(() => MoveAsync(chosen, deadline: null, CancellationToken.None));
		return true;
	}

	public Task NotifyAllAsync(WireContracts.SessionControlReason reason) =>
		Task.WhenAll(registry.Snapshot().Select(connection => SendNoticeAsync(connection, reason)));

	private IEnumerable<LiveSessionConnection> Movable(IEnumerable<LiveSessionConnection> connections)
	{
		DateTimeOffset oldest = timeProvider.GetUtcNow() - TimeSpan.FromSeconds(options.Value.MinConnectionAgeSeconds);
		return connections.Where(c => c.ConnectedAtUtc <= oldest);
	}

	private static LiveSessionConnection[] OldestFirst(IEnumerable<LiveSessionConnection> connections) =>
		[.. connections.OrderBy(c => c.ConnectedAtUtc)];

	private DateTimeOffset Deadline() => timeProvider.GetUtcNow() + TimeSpan.FromSeconds(options.Value.DrainSeconds);

	private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

	private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

	private async Task<bool> CompletesWithinAsync(Task task, TimeSpan bound)
	{
		if (bound <= TimeSpan.Zero)
		{
			return task.IsCompleted;
		}

		using CancellationTokenSource timer = new();
		bool completed = await Task.WhenAny(task, Task.Delay(bound, timeProvider, timer.Token)) == task;
		timer.Cancel();
		return completed;
	}

	private bool TryEnterOperation() => Interlocked.CompareExchange(ref _operationRunning, 1, 0) == 0;

	private void RunInBackground(Func<Task> operation) =>
		_ = Task.Run(async () =>
		{
			try
			{
				await operation();
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Moving connections away from this replica failed.");
			}
			finally
			{
				Volatile.Write(ref _operationRunning, 0);
			}
		});

	/// <summary>
	/// Portions start <see cref="RolloutOptions.PortionIntervalMs"/> apart whatever the connections of earlier
	/// portions are still doing. With a deadline, every portion grows evenly when the configured size would
	/// not fit before it, so the last one still gets its notice and its invocation grace in time.
	/// </summary>
	private async Task MoveAsync(IReadOnlyList<LiveSessionConnection> connections, DateTimeOffset? deadline, CancellationToken ct)
	{
		RolloutOptions config = options.Value;
		TimeSpan interval = TimeSpan.FromMilliseconds(Math.Max(0, config.PortionIntervalMs));
		int portionSize = Math.Max(1, config.PortionSize);
		if (deadline is DateTimeOffset end && interval > TimeSpan.Zero)
		{
			TimeSpan lastStart = end - timeProvider.GetUtcNow() - InvocationGrace() - TimeSpan.FromMilliseconds(config.NoticeTimeoutMs);
			long portions = lastStart > TimeSpan.Zero ? lastStart.Ticks / interval.Ticks + 1 : 1;
			portionSize = (int)Math.Max(portionSize, (connections.Count + portions - 1) / portions);
		}

		List<Task> moving = new(connections.Count);
		for (int next = 0; next < connections.Count; next += portionSize)
		{
			if (next > 0)
			{
				await Task.Delay(interval, timeProvider, ct);
			}

			moving.AddRange(connections.Skip(next).Take(portionSize).Select(connection => MoveOneAsync(connection, deadline)));
		}

		await Task.WhenAll(moving);
	}

	private TimeSpan InvocationGrace() => TimeSpan.FromMilliseconds(Math.Max(0, options.Value.InvocationGraceMs));

	private async Task MoveOneAsync(LiveSessionConnection connection, DateTimeOffset? deadline)
	{
		Task idle = invocations.DrainAsync(connection.ConnectionId);
		await SendNoticeAsync(connection, WireContracts.SessionControlReason.Draining);

		TimeSpan grace = deadline is DateTimeOffset end ? Min(InvocationGrace(), end - timeProvider.GetUtcNow()) : InvocationGrace();
		if (!await CompletesWithinAsync(idle, grace))
		{
			logger.LogWarning("Hub invocations on drained connection {ConnectionId} were still running when their grace ran out.", connection.ConnectionId);
		}

		try
		{
			connection.Abort();
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Closing drained connection {ConnectionId} failed.", connection.ConnectionId);
		}
	}

	private async Task SendNoticeAsync(LiveSessionConnection connection, WireContracts.SessionControlReason reason)
	{
		Task send;
		try
		{
			send = hubContext.Clients.Client(connection.ConnectionId)
				.SendAsync(LiveEvents.SessionControl, new SessionControlEvent(connection.SessionId, reason.ToString()));
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Session-control notice {Reason} for connection {ConnectionId} failed to start.", reason, connection.ConnectionId);
			return;
		}

		Task winner = await Task.WhenAny(send, Task.Delay(TimeSpan.FromMilliseconds(options.Value.NoticeTimeoutMs), timeProvider));
		if (winner != send)
		{
			logger.LogWarning("Session-control notice {Reason} for connection {ConnectionId} exceeded its bound.", reason, connection.ConnectionId);
			_ = send.ContinueWith(
				t => logger.LogWarning(t.Exception, "Abandoned session-control notice for connection {ConnectionId} faulted.", connection.ConnectionId),
				CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
			return;
		}

		try
		{
			await send;
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Session-control notice {Reason} for connection {ConnectionId} failed.", reason, connection.ConnectionId);
		}
	}
}
