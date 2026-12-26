using System.Security.Cryptography;
using Database.Context;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Services.Keys.Interface;
using Services.Keys.Models;
using Services.Recovery.Service;
using Services.Sessions.Interface;
using Services.Sessions.Models;

namespace Services.Keys.Service;

/// <summary>See <see cref="IMasterSecretRewrap"/>.</summary>
public sealed class MasterSecretRewrapService(
	AppDbContext db,
	IMasterSecretProvider masterSecrets,
	IMessageKeyProtector protector,
	IMessageKeyProvisioningService messageKeys,
	IReplayPayloadProtector replay,
	ILogger<MasterSecretRewrapService> logger) : IMasterSecretRewrap
{
	/// <summary>Rows locked and committed together.</summary>
	private const int PortionSize = 100;

	public async Task<RewrapResult> RewrapAsync(int max, CancellationToken ct = default)
	{
		string current = masterSecrets.CurrentVersion;
		Progress progress = new(max);

		await RewrapTableAsync<SyncRecoveryEnvelopeEntity>(
			progress,
			(after, take) => db.SyncRecoveryEnvelopes.FromSqlInterpolated($"""
				SELECT * FROM "SyncRecoveryEnvelopes"
				WHERE "MasterKeyVersion" <> {current}
					AND ("AccountId", "RecoveryVersion") > ({after?.AccountId ?? ""}, {after?.RecoveryVersion ?? 0L})
				ORDER BY "AccountId", "RecoveryVersion"
				LIMIT {take}
				FOR UPDATE SKIP LOCKED
				"""),
			row =>
			{
				ProtectedKeyMaterial moved = Move(
					new ProtectedKeyMaterial(row.MasterKeyVersion, row.Nonce, row.ProtectedEnvelope, row.Tag),
					RecoveryEnvelopeService.ContextFor(row.AccountId, row.RecoveryVersion));
				(row.MasterKeyVersion, row.Nonce, row.ProtectedEnvelope, row.Tag) =
					(moved.MasterKeyVersion, moved.Nonce, moved.Ciphertext, moved.Tag);
			},
			row => $"recovery envelope {row.AccountId}/{row.RecoveryVersion}",
			ct);

		await RewrapTableAsync<SyncAuthorKeyEscrowEntity>(
			progress,
			(after, take) => db.SyncAuthorKeyEscrows.FromSqlInterpolated($"""
				SELECT * FROM "SyncAuthorKeyEscrows"
				WHERE "MasterKeyVersion" <> {current}
					AND ("AccountId", "RecoveryVersion", "AuthorKeyId") > ({after?.AccountId ?? ""}, {after?.RecoveryVersion ?? 0L}, {after?.AuthorKeyId ?? ""})
				ORDER BY "AccountId", "RecoveryVersion", "AuthorKeyId"
				LIMIT {take}
				FOR UPDATE SKIP LOCKED
				"""),
			row =>
			{
				ProtectedKeyMaterial moved = Move(
					new ProtectedKeyMaterial(row.MasterKeyVersion, row.Nonce, row.ProtectedPayload, row.Tag),
					RecoveryEnvelopeService.EscrowContextFor(row.AccountId, row.RecoveryVersion, row.AuthorKeyId));
				(row.MasterKeyVersion, row.Nonce, row.ProtectedPayload, row.Tag) =
					(moved.MasterKeyVersion, moved.Nonce, moved.Ciphertext, moved.Tag);
			},
			row => $"author key escrow {row.AccountId}/{row.RecoveryVersion}/{row.AuthorKeyId}",
			ct);

		await RewrapTableAsync<SyncRefreshTokenRotationEntity>(
			progress,
			(after, take) => db.SyncRefreshTokenRotations.FromSqlInterpolated($"""
				SELECT * FROM "SyncRefreshTokenRotations"
				WHERE "ProtectedReplayMasterKeyVersion" <> {current}
					AND ("SessionId", "RefreshOperationId") > ({after?.SessionId ?? ""}, {after?.RefreshOperationId ?? ""})
				ORDER BY "SessionId", "RefreshOperationId"
				LIMIT {take}
				FOR UPDATE SKIP LOCKED
				""").Include(r => r.Session),
			row =>
			{
				ReplayProtectionContext context = new(row.Session.AccountId, row.SessionId, row.RefreshOperationId);
				byte[] raw = replay.Unprotect(new ProtectedReplayPayload(row.ProtectedReplayMasterKeyVersion!,
					row.ProtectedReplayNonce!, row.ProtectedReplayPayload!, row.ProtectedReplayTag!), context);
				try
				{
					ProtectedReplayPayload moved = replay.Protect(raw, context);
					row.ProtectedReplayMasterKeyVersion = moved.MasterKeyVersion;
					row.ProtectedReplayNonce = moved.Nonce;
					row.ProtectedReplayPayload = moved.Ciphertext;
					row.ProtectedReplayTag = moved.Tag;
				}
				finally
				{
					CryptographicOperations.ZeroMemory(raw);
				}
			},
			row => $"refresh rotation {row.SessionId}/{row.RefreshOperationId}",
			ct);

		await RewrapTableAsync<SyncMessageKeyEntity>(
			progress,
			(after, take) => db.SyncMessageKeys.FromSqlInterpolated($"""
				SELECT * FROM "SyncMessageKeys"
				WHERE "KeyVersion" <> {current} AND "MessageId" > {after?.MessageId ?? ""}
				ORDER BY "MessageId"
				LIMIT {take}
				FOR UPDATE SKIP LOCKED
				"""),
			row => messageKeys.Rewrap(row, new MessageKeyAccessContext(row.MessageId, row.ChatId)),
			row => $"message key {row.MessageId}",
			ct);

		long remaining =
			await db.SyncRecoveryEnvelopes.LongCountAsync(e => e.MasterKeyVersion != current, ct)
			+ await db.SyncAuthorKeyEscrows.LongCountAsync(e => e.MasterKeyVersion != current, ct)
			+ await db.SyncRefreshTokenRotations.LongCountAsync(r => r.ProtectedReplayMasterKeyVersion != null && r.ProtectedReplayMasterKeyVersion != current, ct)
			+ await db.SyncMessageKeys.LongCountAsync(k => k.KeyVersion != current, ct);

		logger.LogInformation(
			"Master secret rewrap to version {Version}: {Rewrapped} moved, {Failed} failed, {Remaining} remaining.",
			current, progress.Rewrapped, progress.Failed, remaining);
		return new RewrapResult(current, progress.Rewrapped, progress.Failed, remaining);
	}

	/// <summary>
	/// Walks one table in key order, so a record that cannot be opened is passed once per call instead of
	/// being selected again and again.
	/// </summary>
	private async Task RewrapTableAsync<TRow>(
		Progress progress, Func<TRow?, int, IQueryable<TRow>> nextRows, Action<TRow> rewrap, Func<TRow, string> describe,
		CancellationToken ct) where TRow : class
	{
		TRow? last = null;
		while (progress.Allowance > 0)
		{
			int take = Math.Min(PortionSize, progress.Allowance);
			await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(ct);
			List<TRow> rows = await nextRows(last, take).AsTracking().ToListAsync(ct);

			int rewrapped = 0;
			List<string> failed = [];
			Exception? firstFailure = null;
			foreach (TRow row in rows)
			{
				try
				{
					rewrap(row);
					rewrapped++;
				}
				catch (Exception ex) when (ex is KeyProtectionIntegrityException or MasterSecretUnavailableException)
				{
					failed.Add(describe(row));
					firstFailure ??= ex;
				}
			}

			await db.SaveChangesAsync(ct);
			await tx.CommitAsync(ct);
			db.ChangeTracker.Clear();

			progress.Rewrapped += rewrapped;
			progress.Failed += failed.Count;
			if (failed.Count > 0)
			{
				logger.LogWarning(firstFailure, "Records the master secret rewrap could not open: {Records}.", string.Join(", ", failed));
			}
			if (rows.Count < take)
			{
				return;
			}

			last = rows[^1];
		}
	}

	private ProtectedKeyMaterial Move(ProtectedKeyMaterial material, KeyProtectionContext context)
	{
		byte[] raw = protector.Unprotect(material, context);
		try
		{
			return protector.Protect(raw, context);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(raw);
		}
	}

	private sealed class Progress(int max)
	{
		public int Rewrapped { get; set; }

		public int Failed { get; set; }

		/// <summary>Failures do not use up the requested work, but have their own bound per call.</summary>
		public int Allowance => Math.Min(max - Rewrapped, IMasterSecretRewrap.MaxPerCall - Failed);
	}
}
