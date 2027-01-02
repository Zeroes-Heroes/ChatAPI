using System.Collections.Concurrent;
using Database.Context;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Services.Presence.Interface;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Sync.Interface;

namespace Services.Sessions.Service;

public sealed class SessionMaintenanceHostedService(
	IServiceScopeFactory scopeFactory,
	ISessionConnectionRegistry registry,
	IPresenceService presence,
	TimeProvider timeProvider,
	ILogger<SessionMaintenanceHostedService> logger) : BackgroundService
{
	/// <summary>Nominal interval between the START of consecutive ticks.</summary>
	private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

	/// <summary>Connections unverified for this long are aborted on a maintenance check. Slow ticks can delay enforcement beyond the polling interval.</summary>
	private static readonly TimeSpan MaxUnverifiedAge = TimeSpan.FromSeconds(60);

	private static readonly TimeSpan DbOperationTimeout = TimeSpan.FromSeconds(10);

	/// <summary>Wall-clock deadline for one presence renewal step, raced the same way as <see cref="DbOperationTimeout"/>: a connected but slow Redis waits for its command timeout, which a FailFast backlog does not shorten.</summary>
	private static readonly TimeSpan PresenceOperationTimeout = TimeSpan.FromSeconds(5);

	private static readonly TimeSpan SyncRetentionInterval = TimeSpan.FromMinutes(5);

	private const int ReplayPurgeBatchSize = 500;
	private const int ReplayPurgeMaxBatchesPerTick = 20; // bounds one tick's total work to at most 10,000 rows, regardless of backlog size.

	/// <summary>Per-connection last-successfully-DB-verified timestamp, for <see cref="MaxUnverifiedAge"/>. Pruned every tick for connections no longer registered.</summary>
	private readonly ConcurrentDictionary<string, DateTimeOffset> _lastVerifiedAtUtc = new();

	/// <summary>An operation this tick gave up waiting on - kept alive (never disposed/acted on) only so a later tick can release its scope once it finally does complete. Only ever read/written from within the sequential tick loop (<see cref="ExecuteAsync"/>/tests calling <see cref="RunOneMaintenanceTickAsync"/> directly), never concurrently with itself.</summary>
	private sealed record AbandonedOperation(AsyncServiceScope Scope, Task Task);

	private AbandonedOperation? _outstandingRevalidation;
	private AbandonedOperation? _outstandingCleanup;
	private AbandonedOperation? _outstandingRetention;
	private Task? _outstandingPresenceRenewal;

	/// <summary>When the sync-retention sweep last started; it runs far more slowly than the tick itself (see <see cref="RunSyncRetentionAsync"/>).</summary>
	private DateTimeOffset _lastSyncRetentionAtUtc = DateTimeOffset.MinValue;

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		presence.StoreReconnected += OnPresenceStoreReconnected;
		try
		{
			using PeriodicTimer timer = new(PollInterval);
			while (await timer.WaitForNextTickAsync(stoppingToken))
			{
				await RunOneMaintenanceTickAsync(stoppingToken);
			}
		}
		finally
		{
			presence.StoreReconnected -= OnPresenceStoreReconnected;
		}
	}

	public async Task RunOneMaintenanceTickAsync(CancellationToken ct)
	{
		DateTimeOffset now = timeProvider.GetUtcNow();

		try
		{
			await RevalidateLiveConnectionsAsync(now, ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			logger.LogError(ex, "SessionMaintenanceHostedService: live-connection revalidation failed this tick; will retry next tick.");
		}

		try
		{
			await RenewPresenceAsync(ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			logger.LogError(ex, "SessionMaintenanceHostedService: presence renewal failed this tick; will retry next tick.");
		}

		try
		{
			await RunReplayCleanupAsync(now, ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			logger.LogError(ex, "SessionMaintenanceHostedService: replay-payload cleanup failed this tick; will retry next tick.");
		}

		try
		{
			await RunSyncRetentionAsync(now, ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			logger.LogError(ex, "SessionMaintenanceHostedService: sync retention failed this tick; will retry next tick.");
		}
	}

	private async Task RevalidateLiveConnectionsAsync(DateTimeOffset now, CancellationToken ct)
	{
		IReadOnlyCollection<LiveSessionConnection> snapshot = registry.Snapshot();

		// Prune bookkeeping for connections that disconnected (and were unregistered) since the last tick.
		HashSet<string> liveConnectionIds = snapshot.Select(c => c.ConnectionId).ToHashSet();
		foreach (string trackedConnectionId in _lastVerifiedAtUtc.Keys)
		{
			if (!liveConnectionIds.Contains(trackedConnectionId))
			{
				_lastVerifiedAtUtc.TryRemove(trackedConnectionId, out _);
			}
		}

		if (snapshot.Count == 0)
		{
			return;
		}

		// Plain token expiry - local, DB-independent, always enforced regardless of DB reachability.
		List<LiveSessionConnection> stillLive = [];
		foreach (LiveSessionConnection connection in snapshot)
		{
			if (connection.ExpiresAtUtc <= now)
			{
				connection.Abort();
				registry.Unregister(connection.ConnectionId);
				_lastVerifiedAtUtc.TryRemove(connection.ConnectionId, out _);
			}
			else
			{
				stillLive.Add(connection);
			}
		}

		if (stillLive.Count == 0)
		{
			return;
		}

		if (_outstandingRevalidation is { } pending)
		{
			if (!pending.Task.IsCompleted)
			{
				// A PRIOR tick's query already exceeded DbOperationTimeout and still has not returned -
				// starting a second one would leak another hung query/pooled connection on top of the
				// first instead of bounding resource usage to one outstanding attempt at a time.
				logger.LogWarning("SessionMaintenanceHostedService: the previous live-connection revalidation query has still not returned; not starting another this tick.");
				ApplyFailClosedUnverifiedAgeBound(stillLive, now);
				return;
			}
			ObserveAbandonedOperationFault(pending, "live-connection revalidation query");
			await pending.Scope.DisposeAsync();
			_outstandingRevalidation = null;
		}

		string[] sessionIds = stillLive.Select(c => c.SessionId).Distinct().ToArray();
		AsyncServiceScope queryScope = scopeFactory.CreateAsyncScope();
		Task<Dictionary<string, LiveConnectionDbRow>> queryTask = RunRevalidationQueryAsync(queryScope, sessionIds, ct);

		Task winner = await Task.WhenAny(queryTask, Task.Delay(DbOperationTimeout, ct));
		if (winner != queryTask)
		{
			logger.LogWarning(
				"SessionMaintenanceHostedService: live-connection revalidation query exceeded its {TimeoutSeconds}s bound; abandoning it and falling back to the fail-closed unverified-age bound for {Count} connection(s) this tick.",
				DbOperationTimeout.TotalSeconds, stillLive.Count);
			_outstandingRevalidation = new AbandonedOperation(queryScope, queryTask);
			ApplyFailClosedUnverifiedAgeBound(stillLive, now);
			return;
		}

		await queryScope.DisposeAsync();

		Dictionary<string, LiveConnectionDbRow> liveRows;
		try
		{
			liveRows = await queryTask;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			logger.LogError(ex, "SessionMaintenanceHostedService: could not reach the database to revalidate {Count} live connection(s) this tick; falling back to the fail-closed unverified-age bound.", stillLive.Count);
			ApplyFailClosedUnverifiedAgeBound(stillLive, now);
			return;
		}

		foreach (LiveSessionConnection connection in stillLive)
		{
			// A session this replica has registered but the DB no longer has a row for at all is not
			// expected in normal operation, but fails closed (aborts) rather than assuming it is fine.
			bool stillTrusted = liveRows.TryGetValue(connection.SessionId, out LiveConnectionDbRow? row)
				&& row.EndedAtUtc is null
				&& row.AccountEndedAtUtc is null
				&& row.Device is not null
				&& row.Device.TrustState == DeviceTrustState.Trusted
				&& row.Device.TrustVersion == connection.TrustVersionAtConnect;

			if (!stillTrusted)
			{
				connection.Abort();
				registry.Unregister(connection.ConnectionId);
				_lastVerifiedAtUtc.TryRemove(connection.ConnectionId, out _);
			}
			else
			{
				_lastVerifiedAtUtc[connection.ConnectionId] = now;
			}
		}
	}

	/// <summary>Runs after <see cref="RevalidateLiveConnectionsAsync"/>, so a connection aborted this tick is not renewed.</summary>
	private async Task RenewPresenceAsync(CancellationToken ct)
	{
		if (_outstandingPresenceRenewal is { } pending)
		{
			if (!pending.IsCompleted)
			{
				logger.LogWarning("SessionMaintenanceHostedService: the previous presence renewal has still not returned; not starting another this tick.");
				return;
			}

			if (pending.IsFaulted)
			{
				logger.LogError(pending.Exception, "SessionMaintenanceHostedService: a previously-abandoned presence renewal eventually completed, but faulted.");
			}
			_outstandingPresenceRenewal = null;
		}

		Task renewal = RenewTrustedConnectionsAsync();
		Task winner = await Task.WhenAny(renewal, Task.Delay(PresenceOperationTimeout, ct));
		if (winner != renewal)
		{
			logger.LogWarning("SessionMaintenanceHostedService: presence renewal exceeded its {TimeoutSeconds}s bound; abandoning it for this tick.", PresenceOperationTimeout.TotalSeconds);
			_outstandingPresenceRenewal = renewal;
			return;
		}

		await renewal;
	}

	private void OnPresenceStoreReconnected() => _ = RenewPresenceAfterReconnectAsync();

	private async Task RenewPresenceAfterReconnectAsync()
	{
		try
		{
			await RenewTrustedConnectionsAsync();
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "SessionMaintenanceHostedService: presence renewal after the store reconnected failed; the next tick retries.");
		}
	}

	/// <summary>
	/// A disconnect unregisters before it removes its entry, so a connection missing from the registry
	/// after the renewal may have been re-added by it; removing it again leaves no ghost.
	/// </summary>
	private async Task RenewTrustedConnectionsAsync()
	{
		LiveSessionConnection[] renewed = [.. registry.Snapshot().Where(c => c.TrustConfirmed)];
		if (renewed.Length == 0)
		{
			return;
		}

		await presence.RenewAsync(renewed);

		HashSet<string> stillRegistered = registry.Snapshot().Select(c => c.ConnectionId).ToHashSet();
		await Task.WhenAll(renewed
			.Where(c => !stillRegistered.Contains(c.ConnectionId))
			.Select(c => presence.ConnectionClosedAsync(c.LegacyUserId, c.DeviceRegistrationId, c.ConnectionId)));
	}

	private static async Task<Dictionary<string, LiveConnectionDbRow>> RunRevalidationQueryAsync(AsyncServiceScope scope, string[] sessionIds, CancellationToken ct)
	{
		AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

		// One bulk query (not one per connection) - the live set this replica holds open is normally
		// small, and this still stays a single round trip regardless of its size. ONE correlated subquery
		// carrying both device fields together (not two separate FirstOrDefault() subqueries) keeps this a
		// single round trip per device, not two.
		return await db.SyncDeviceSessions.AsNoTracking()
			.Where(s => sessionIds.Contains(s.Id))
			.Select(s => new LiveConnectionDbRow(
				s.Id,
				s.EndedAtUtc,
				db.SyncDeviceRegistrations
					.Where(d => d.AccountId == s.AccountId && d.Id == s.DeviceRegistrationId)
					.Select(d => new DeviceTrustRow(d.TrustState, d.TrustVersion))
					.FirstOrDefault(),
				db.SyncAccounts
					.Where(a => a.Id == s.AccountId)
					.Select(a => (DateTime?)a.EndedAtUtc)
					.FirstOrDefault()))
			.ToDictionaryAsync(s => s.SessionId, ct);
	}

	/// <summary>Logs (does not throw/act on) a previously-abandoned operation's eventual outcome if it completed FAULTED, not merely late-but-successful - a diagnostics-only gap: the fail-closed path already ran at abandon-time regardless, so this never changes behavior, only visibility.</summary>
	private void ObserveAbandonedOperationFault(AbandonedOperation pending, string operationName)
	{
		if (pending.Task.IsFaulted)
		{
			logger.LogError(pending.Task.Exception, "SessionMaintenanceHostedService: a previously-abandoned {OperationName} eventually completed, but faulted; its result was already discarded via the fail-closed bound applied when it was abandoned.", operationName);
		}
	}

	private void ApplyFailClosedUnverifiedAgeBound(List<LiveSessionConnection> stillLive, DateTimeOffset now)
	{
		foreach (LiveSessionConnection connection in stillLive)
		{
			DateTimeOffset lastVerified = _lastVerifiedAtUtc.GetValueOrDefault(connection.ConnectionId, connection.ConnectedAtUtc);
			if (now - lastVerified > MaxUnverifiedAge)
			{
				connection.Abort();
				registry.Unregister(connection.ConnectionId);
				_lastVerifiedAtUtc.TryRemove(connection.ConnectionId, out _);
			}
		}
	}

	private async Task RunReplayCleanupAsync(DateTimeOffset now, CancellationToken ct)
	{
		if (_outstandingCleanup is { } pending)
		{
			if (!pending.Task.IsCompleted)
			{
				logger.LogWarning("SessionMaintenanceHostedService: the previous replay-payload cleanup batch has still not returned; not starting another this tick.");
				return;
			}
			ObserveAbandonedOperationFault(pending, "replay-payload cleanup batch");
			await pending.Scope.DisposeAsync();
			_outstandingCleanup = null;
		}

		AsyncServiceScope cleanupScope = scopeFactory.CreateAsyncScope();
		Task cleanupTask = RunCleanupBatchesAsync(cleanupScope, now, ct);

		Task winner = await Task.WhenAny(cleanupTask, Task.Delay(DbOperationTimeout, ct));
		if (winner != cleanupTask)
		{
			logger.LogWarning("SessionMaintenanceHostedService: replay-payload cleanup exceeded its {TimeoutSeconds}s bound; abandoning it for this tick.", DbOperationTimeout.TotalSeconds);
			_outstandingCleanup = new AbandonedOperation(cleanupScope, cleanupTask);
			return;
		}

		await cleanupScope.DisposeAsync();
		await cleanupTask; // Already completed (the winner) - rethrows here if it faulted, caught by RunOneMaintenanceTickAsync's own try/catch.
	}

	private async Task RunSyncRetentionAsync(DateTimeOffset now, CancellationToken ct)
	{
		if (_outstandingRetention is { } pending)
		{
			if (!pending.Task.IsCompleted)
			{
				logger.LogWarning("SessionMaintenanceHostedService: the previous sync-retention sweep has still not returned; not starting another this tick.");
				return;
			}

			ObserveAbandonedOperationFault(pending, "sync-retention sweep");
			await pending.Scope.DisposeAsync();
			_outstandingRetention = null;
		}

		if (now - _lastSyncRetentionAtUtc < SyncRetentionInterval)
		{
			return;
		}

		_lastSyncRetentionAtUtc = now;

		AsyncServiceScope retentionScope = scopeFactory.CreateAsyncScope();
		Task retentionTask = RunSyncRetentionSweepAsync(retentionScope, ct);

		Task winner = await Task.WhenAny(retentionTask, Task.Delay(DbOperationTimeout, ct));
		if (winner != retentionTask)
		{
			logger.LogWarning("SessionMaintenanceHostedService: sync retention exceeded its {TimeoutSeconds}s bound; abandoning it for this tick.", DbOperationTimeout.TotalSeconds);
			_outstandingRetention = new AbandonedOperation(retentionScope, retentionTask);
			return;
		}

		await retentionScope.DisposeAsync();
		await retentionTask; // Already completed (the winner) - rethrows here if it faulted, caught by RunOneMaintenanceTickAsync's own try/catch.
	}

	private static async Task RunSyncRetentionSweepAsync(AsyncServiceScope scope, CancellationToken ct)
	{
		ISyncRetention retention = scope.ServiceProvider.GetRequiredService<ISyncRetention>();
		await retention.PurgeExpiredSessionsAsync(ct);
		await retention.PurgeFinishedWorkAsync(ct);
		await retention.PruneJournalsAsync(ct);
	}

	private static async Task RunCleanupBatchesAsync(AsyncServiceScope scope, DateTimeOffset now, CancellationToken ct)
	{
		AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		IReplayPayloadCleanupService cleanup = scope.ServiceProvider.GetRequiredService<IReplayPayloadCleanupService>();
		for (int i = 0; i < ReplayPurgeMaxBatchesPerTick; i++)
		{
			int purged = await cleanup.PurgeExpiredAsync(db, now.UtcDateTime, ReplayPurgeBatchSize, ct);
			if (purged < ReplayPurgeBatchSize)
			{
				break;
			}
		}
	}

	private sealed record DeviceTrustRow(DeviceTrustState TrustState, long TrustVersion);

	private sealed record LiveConnectionDbRow(
		string SessionId,
		DateTime? EndedAtUtc,
		DeviceTrustRow? Device,
		DateTime? AccountEndedAtUtc);
}
