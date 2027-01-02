using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Services.Push.Interface;
using Services.Push.Models;

namespace Services.Push.Service;

/// <summary>See <see cref="IPushTaskStore"/>.</summary>
public sealed class PushTaskStore(AppDbContext db, IOptions<PushOptions> options, TimeProvider timeProvider) : IPushTaskStore
{
	private const int Pending = (int)SyncPushTaskStatus.Pending;
	private const int Leased = (int)SyncPushTaskStatus.Leased;
	private const int Completed = (int)SyncPushTaskStatus.Completed;
	private const int Failed = (int)SyncPushTaskStatus.Failed;

	// Above this the doubling already exceeds any sane RetryMaxSeconds; uncapped, power(2, n) overflows a double
	// past ~1024 failures and the release itself fails.
	private const int MaxBackoffExponent = 30;

	public async Task<IReadOnlyList<PushTaskClaim>> ClaimAsync(string owner, int max, CancellationToken ct = default)
	{
		if (max <= 0)
		{
			return [];
		}

		DateTime now = timeProvider.GetUtcNow().UtcDateTime;
		DateTime leasedUntil = now.AddSeconds(options.Value.LeaseSeconds);

		await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct);

		List<SyncPushTaskEntity> rows = await db.SyncPushTasks.FromSqlInterpolated($"""
			SELECT * FROM "SyncPushTasks"
			WHERE ("Status" = {Pending} AND "DueAtUtc" <= {now} AND ("NextAttemptAtUtc" IS NULL OR "NextAttemptAtUtc" <= {now}))
			   OR ("Status" = {Leased} AND "LeasedUntilUtc" IS NOT NULL AND "LeasedUntilUtc" <= {now})
			ORDER BY "Id"
			LIMIT {max}
			FOR UPDATE SKIP LOCKED
			""").ToListAsync(ct);

		foreach (SyncPushTaskEntity row in rows)
		{
			row.Status = SyncPushTaskStatus.Leased;
			row.LeaseOwner = owner;
			row.LeasedUntilUtc = leasedUntil;
			row.AttemptCount += 1;
		}

		await db.SaveChangesAsync(ct);
		await transaction.CommitAsync(ct);

		return [.. rows.Select(r => new PushTaskClaim(r.Id, owner))];
	}

	public async Task<bool> RenewAsync(PushTaskClaim claim, CancellationToken ct = default)
	{
		DateTime leasedUntil = timeProvider.GetUtcNow().UtcDateTime.AddSeconds(options.Value.LeaseSeconds);

		return await db.Database.ExecuteSqlInterpolatedAsync($"""
			UPDATE "SyncPushTasks"
			SET "LeasedUntilUtc" = {leasedUntil}
			WHERE "Id" = {claim.Id} AND "Status" = {Leased} AND "LeaseOwner" = {claim.Owner}
			""", ct) == 1;
	}

	public async Task<bool> CompleteAsync(PushTaskClaim claim, CancellationToken ct = default)
	{
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;

		return await db.Database.ExecuteSqlInterpolatedAsync($"""
			UPDATE "SyncPushTasks"
			SET "Status" = {Completed}, "CompletedAtUtc" = {now}, "NextAttemptAtUtc" = NULL,
				"LeaseOwner" = NULL, "LeasedUntilUtc" = NULL, "LastError" = NULL
			WHERE "Id" = {claim.Id} AND "Status" = {Leased} AND "LeaseOwner" = {claim.Owner}
			""", ct) == 1;
	}

	public async Task<bool> DeferAsync(PushTaskClaim claim, CancellationToken ct = default)
	{
		DateTime next = timeProvider.GetUtcNow().UtcDateTime.AddSeconds(options.Value.PresenceRetrySeconds);

		return await db.Database.ExecuteSqlInterpolatedAsync($"""
			UPDATE "SyncPushTasks"
			SET "Status" = {Pending}, "NextAttemptAtUtc" = {next}, "LeaseOwner" = NULL, "LeasedUntilUtc" = NULL,
				"LastError" = 'presence unavailable'
			WHERE "Id" = {claim.Id} AND "Status" = {Leased} AND "LeaseOwner" = {claim.Owner}
			""", ct) == 1;
	}

	public async Task<bool> ReleaseForRetryAsync(PushTaskClaim claim, string reason, CancellationToken ct = default)
	{
		PushOptions config = options.Value;
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;

		// Decided over the row's own FailureCount in one statement, so the limit and the backoff come from
		// the value the database holds.
		return await db.Database.ExecuteSqlInterpolatedAsync($"""
			UPDATE "SyncPushTasks"
			SET "FailureCount" = "FailureCount" + 1,
				"Status" = CASE WHEN "FailureCount" + 1 >= {config.MaxAttempts} THEN {Failed} ELSE {Pending} END,
				"NextAttemptAtUtc" = CASE
					WHEN "FailureCount" + 1 >= {config.MaxAttempts} THEN NULL
					ELSE {now} + make_interval(secs => LEAST(
						{(double)config.RetryMaxSeconds},
						{(double)config.RetryBaseSeconds} * power(2, LEAST("FailureCount", {MaxBackoffExponent}))))
				END,
				"LeaseOwner" = NULL, "LeasedUntilUtc" = NULL, "LastError" = {Truncate(reason)}
			WHERE "Id" = {claim.Id} AND "Status" = {Leased} AND "LeaseOwner" = {claim.Owner}
			""", ct) == 1;
	}

	public async Task<bool> ReleaseForRetryKeepingPendingAsync(PushTaskClaim claim, string reason, CancellationToken ct = default)
	{
		PushOptions config = options.Value;
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;

		return await db.Database.ExecuteSqlInterpolatedAsync($"""
			UPDATE "SyncPushTasks"
			SET "FailureCount" = "FailureCount" + 1,
				"Status" = {Pending},
				"NextAttemptAtUtc" = {now} + make_interval(secs => LEAST(
					{(double)config.RetryMaxSeconds},
					{(double)config.RetryBaseSeconds} * power(2, LEAST("FailureCount", {MaxBackoffExponent})))),
				"LeaseOwner" = NULL, "LeasedUntilUtc" = NULL, "LastError" = {Truncate(reason)}
			WHERE "Id" = {claim.Id} AND "Status" = {Leased} AND "LeaseOwner" = {claim.Owner}
			""", ct) == 1;
	}

	public async Task<int> ReleaseFailedAsync(int max, CancellationToken ct = default)
	{
		await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct);

		List<SyncPushTaskEntity> failed = await db.SyncPushTasks.FromSqlInterpolated($"""
			SELECT * FROM "SyncPushTasks"
			WHERE "Status" = {Failed}
			ORDER BY "Id"
			LIMIT {max}
			FOR UPDATE SKIP LOCKED
			""").AsNoTracking().ToListAsync(ct);
		List<long> ids = [.. failed.Select(t => t.Id)];

		await db.SyncPushTaskRecipients
			.Where(r => ids.Contains(r.TaskId) && r.Outcome == SyncPushOutcome.SentToSome)
			.ExecuteUpdateAsync(u => u.SetProperty(r => r.Outcome, SyncPushOutcome.Sent), ct);

		int released = await db.SyncPushTasks
			.Where(t => ids.Contains(t.Id))
			.ExecuteUpdateAsync(u => u
				.SetProperty(t => t.Status, SyncPushTaskStatus.Pending)
				.SetProperty(t => t.FailureCount, 0)
				.SetProperty(t => t.NextAttemptAtUtc, (DateTime?)null), ct);

		await transaction.CommitAsync(ct);
		return released;
	}

	private static string Truncate(string reason) =>
		reason.Length <= 500 ? reason : reason[..500];
}
