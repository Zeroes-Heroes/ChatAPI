using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Services.Sessions.Interface;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Services.Sync.Interface;

namespace Services.Sync.Service;

/// <summary>See <see cref="ISyncRetention"/>.</summary>
public sealed class SyncRetentionService(AppDbContext db, TimeProvider timeProvider, ILogger<SyncRetentionService> logger)
	: ISyncRetention
{
	/// <summary>
	/// How far back a journal is kept regardless of anything else. A device offline for longer than this
	/// reconciles its allowed state in full instead of replaying changes - which is the cheaper and the
	/// safer of the two after that long, and is exactly what makes pruning permissible at all.
	/// </summary>
	private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

	/// <summary>One bounded portion per sweep; the next sweep continues with whatever is still over the horizon.</summary>
	private const int MaxStreamsPerSweep = 20;

	private const int BatchSize = 500;
	private const int MaxSessionBatches = 20;

	public async Task<int> PurgeExpiredSessionsAsync(CancellationToken ct = default)
	{
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;
		int total = 0;
		for (int batch = 0; batch < MaxSessionBatches; batch++)
		{
			int removed = await db.Database.ExecuteSqlInterpolatedAsync($"""
				DELETE FROM "SyncSessions" WHERE "Id" IN (
					SELECT "Id" FROM "SyncSessions" WHERE "ExpiresAtUtc" <= {now}
					ORDER BY "ExpiresAtUtc", "Id" LIMIT {BatchSize} FOR UPDATE SKIP LOCKED)
				""", ct);
			total += removed;
			if (removed < BatchSize) break;
		}
		return total;
	}

	public async Task PurgeFinishedWorkAsync(CancellationToken ct = default)
	{
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;
		// Approval inserts reference the challenge. Lock it first and recheck the handoff in
		// a fresh statement, since a cascade must never discard an unacknowledged handoff.
		await using (IDbContextTransaction cleanup = await db.Database.BeginTransactionAsync(ct))
		{
			var challenges = await db.Database.SqlQuery<string>($"""
				SELECT c."Id" AS "Value" FROM "SyncDeviceChallenges" c
				WHERE c."ExpiresAtUtc" <= {now} AND NOT EXISTS (
					SELECT 1 FROM "SyncAuthorKeyHandoffs" h WHERE h."ChallengeId" = c."Id" AND h."DeliveredAtUtc" IS NULL)
				ORDER BY c."ExpiresAtUtc", c."Id" LIMIT {BatchSize} FOR UPDATE SKIP LOCKED
				""").ToListAsync(ct);
			if (challenges.Count > 0)
			{
				await db.SyncDeviceChallenges.Where(c => challenges.Contains(c.Id)
					&& !db.SyncAuthorKeyHandoffs.Any(h => h.ChallengeId == c.Id && h.DeliveredAtUtc == null))
					.ExecuteDeleteAsync(ct);
			}
			await cleanup.CommitAsync(ct);
		}

		// A resumed rotation may have issued an access token just before refresh expiry.
		DateTime expiredBefore = now.AddMinutes(-ISessionTokenIssuer.AccessTokenLifetimeMinutes);
		await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
		List<string> sessions = await db.Database.SqlQuery<string>($"""
			SELECT s."Id" AS "Value" FROM "SyncDeviceSessions" s
			WHERE (s."EndedAtUtc" IS NOT NULL OR s."RefreshTokenExpiresAtUtc" <= {expiredBefore})
				AND NOT EXISTS (SELECT 1 FROM "SyncSessions" x WHERE x."DeviceSessionId" = s."Id")
				AND NOT EXISTS (SELECT 1 FROM "SyncDeviceApprovalGrants" g WHERE g."ApprovingSessionId" = s."Id"
					AND g."ConsumedAtUtc" IS NULL AND g."ExpiresAtUtc" > {now})
			ORDER BY s."Id" LIMIT {BatchSize} FOR UPDATE SKIP LOCKED
			""").ToListAsync(ct);
		if (sessions.Count > 0)
		{
			// A long rotation chain can span batches. Close the family before dropping any
			// reuse evidence, even when the session itself survives until a later sweep.
			await db.SyncDeviceSessions.Where(s => sessions.Contains(s.Id) && s.EndedAtUtc == null)
				.ExecuteUpdateAsync(u => u.SetProperty(s => s.EndedAtUtc, s => s.CreatedAtUtc > now ? s.CreatedAtUtc : now)
					.SetProperty(s => s.CurrentRefreshTokenHash, (byte[]?)null)
					.SetProperty(s => s.RefreshTokenExpiresAtUtc, (DateTime?)null), ct);
			await db.SyncRefreshTokenRotations.Where(r => sessions.Contains(r.SessionId))
				.OrderBy(r => r.SessionId).ThenBy(r => r.RefreshOperationId).Take(BatchSize).ExecuteDeleteAsync(ct);
			await db.SyncDeviceSessions.Where(s => sessions.Contains(s.Id)
				&& !db.SyncRefreshTokenRotations.Any(r => r.SessionId == s.Id)).ExecuteDeleteAsync(ct);
		}

		long[] tasks = await db.SyncPushTasks.Where(t => t.Status == SyncPushTaskStatus.Completed)
			.OrderBy(t => t.Id).Select(t => t.Id).Take(BatchSize).ToArrayAsync(ct);
		if (tasks.Length > 0)
		{
			await db.SyncPushTaskRecipients.Where(r => tasks.Contains(r.TaskId)).ExecuteDeleteAsync(ct);
			await db.SyncPushTasks.Where(t => tasks.Contains(t.Id)).ExecuteDeleteAsync(ct);
		}
		await tx.CommitAsync(ct);
	}

	private IQueryable<SyncSessionBoundaryEntity> LiveReaders(DateTime now) =>
		db.SyncSessionBoundaries.Where(b => b.Session.EndedAtUtc == null && b.Session.ExpiresAtUtc > now
			&& (!b.IsFrozen || (b.AcknowledgedSequence ?? b.UploadedSequence ?? 0) < b.ThroughChangeSequence));

	public async Task<JournalPruneOutcome> PruneJournalsAsync(CancellationToken ct = default)
	{
		DateTime horizon = timeProvider.GetUtcNow().UtcDateTime - Retention;
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;

		// Exclude pinned prefixes before taking the limit. Recheck the floor under the counter lock.
		var readers = LiveReaders(now);
		List<string> chats = await db.SyncChatChanges.AsNoTracking()
			.Where(c => c.OccurredAtUtc < horizon && !readers.Any(b => b.ChatId == c.ChatId
				&& (b.AcknowledgedSequence ?? b.UploadedSequence ?? 0) < c.ChangeSequence))
			.GroupBy(c => c.ChatId)
			.OrderBy(g => g.Min(c => c.OccurredAtUtc)).ThenBy(g => g.Key)
			.Select(g => g.Key)
			.Take(MaxStreamsPerSweep)
			.ToListAsync(ct);

		List<string> accounts = await db.SyncCatalogEntries.AsNoTracking()
			.Where(e => e.OccurredAtUtc < horizon && !db.SyncSessions.Any(s => s.AccountId == e.AccountId
				&& s.EndedAtUtc == null && s.ExpiresAtUtc > now
				&& (s.CatalogAcknowledgedSequence ?? s.CatalogUploadedSequence ?? 0) < e.CatalogSequence))
			.GroupBy(e => e.AccountId)
			.OrderBy(g => g.Min(e => e.OccurredAtUtc)).ThenBy(g => g.Key)
			.Select(g => g.Key)
			.Take(MaxStreamsPerSweep)
			.ToListAsync(ct);

		int chatRows = 0;
		foreach (string chatId in chats)
		{
			chatRows += await PruneChatAsync(chatId, horizon, now, ct);
		}

		int catalogRows = 0;
		foreach (string accountId in accounts)
		{
			catalogRows += await PruneCatalogAsync(accountId, horizon, now, ct);
		}

		if (chatRows > 0 || catalogRows > 0)
		{
			logger.LogInformation(
				"Pruned {ChatRows} chat change(s) and {CatalogRows} catalog entry(ies) older than {Horizon:o}.",
				chatRows, catalogRows, horizon);
		}

		return new JournalPruneOutcome(chatRows, catalogRows, chats.Count + accounts.Count);
	}

	private async Task<int> PruneChatAsync(string chatId, DateTime horizon, DateTime now, CancellationToken ct)
	{
		await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);

		// The chat's own counter row - the one every allocation and every boundary read goes through -
		// so the watermark and the deletion cannot straddle a concurrent write, and a reader can never
		// observe rows that are gone with a watermark that has not moved yet.
		List<Database.Entities.Sync.SyncChatSequenceCounterEntity> counters = await db.SyncChatSequenceCounters
			.FromSqlInterpolated($"""SELECT * FROM "SyncChatSequenceCounters" WHERE "ChatId" = {chatId} FOR UPDATE""")
			.ToListAsync(ct);

		if (counters.Count != 1)
		{
			await tx.RollbackAsync(ct);
			return 0;
		}

		// The lowest position any LIVE session of this chat might still have to read. A session that has
		// told the server nothing yet (no uploaded position) pins the journal at zero, i.e. nothing is
		// pruned while it is in flight.
		long? floor = await LiveReaders(now)
			.Where(b => b.ChatId == chatId)
			.Select(b => (long?)(b.AcknowledgedSequence ?? b.UploadedSequence ?? 0))
			.MinAsync(ct);

		long newest = await db.SyncChatChanges.AsNoTracking()
			.Where(c => c.ChatId == chatId && c.OccurredAtUtc < horizon)
			.Select(c => (long?)c.ChangeSequence)
			.MaxAsync(ct) ?? 0;

		long through = floor is long pinned ? Math.Min(newest, pinned) : newest;
		if (through == 0)
		{
			await tx.RollbackAsync(ct);
			return 0;
		}

		// The additions below are about to lose their only other record of the position.
		foreach ((DateTime at, long? start) in await UnrecordedMembershipStarts.ReadAsync(db, chatId, ct))
		{
			await db.SyncMemberships
				.Where(m => m.ChatId == chatId && m.StartedAtChangeSequence == null && m.CreatedAtUtc == at)
				.ExecuteUpdateAsync(set => set.SetProperty(m => m.StartedAtChangeSequence, start), ct);
		}

		int removed = await db.SyncChatChanges
			.Where(c => c.ChatId == chatId && c.ChangeSequence <= through && c.OccurredAtUtc < horizon)
			.ExecuteDeleteAsync(ct);

		await db.SyncChatSequenceCounters
			.Where(c => c.ChatId == chatId && c.PrunedThroughChangeSequence < through)
			.ExecuteUpdateAsync(set => set.SetProperty(c => c.PrunedThroughChangeSequence, through), ct);

		await tx.CommitAsync(ct);
		return removed;
	}

	private async Task<int> PruneCatalogAsync(string accountId, DateTime horizon, DateTime now, CancellationToken ct)
	{
		await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);

		List<Database.Entities.Sync.SyncAccountCatalogCounterEntity> counters = await db.SyncAccountCatalogCounters
			.FromSqlInterpolated($"""SELECT * FROM "SyncAccountCatalogCounters" WHERE "AccountId" = {accountId} FOR UPDATE""")
			.ToListAsync(ct);

		if (counters.Count != 1)
		{
			await tx.RollbackAsync(ct);
			return 0;
		}

		long? floor = await db.SyncSessions.AsNoTracking()
			.Where(s => s.AccountId == accountId && s.EndedAtUtc == null && s.ExpiresAtUtc > now)
			.Select(s => (long?)(s.CatalogAcknowledgedSequence ?? s.CatalogUploadedSequence ?? 0))
			.MinAsync(ct);

		long newest = await db.SyncCatalogEntries.AsNoTracking()
			.Where(e => e.AccountId == accountId && e.OccurredAtUtc < horizon)
			.Select(e => (long?)e.CatalogSequence)
			.MaxAsync(ct) ?? 0;

		long through = floor is long pinned ? Math.Min(newest, pinned) : newest;
		if (through == 0)
		{
			await tx.RollbackAsync(ct);
			return 0;
		}

		int removed = await db.SyncCatalogEntries
			.Where(e => e.AccountId == accountId && e.CatalogSequence <= through && e.OccurredAtUtc < horizon)
			.ExecuteDeleteAsync(ct);

		await db.SyncAccountCatalogCounters
			.Where(c => c.AccountId == accountId && c.PrunedThroughCatalogSequence < through)
			.ExecuteUpdateAsync(set => set.SetProperty(c => c.PrunedThroughCatalogSequence, through), ct);

		await tx.CommitAsync(ct);
		return removed;
	}
}
