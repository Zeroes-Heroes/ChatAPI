using System.Text;
using Database.Context;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Services.Keys.Interface;
using Services.Keys.Models;
using Services.Recovery.Service;

namespace Services.Keys.Service;

/// <summary>See <see cref="IMasterSecretCheck"/>.</summary>
public sealed class MasterSecretCheck(
	IMasterSecretProvider masterSecrets, TimeProvider clock, ILogger<MasterSecretCheck> logger) : IMasterSecretCheck
{
	/// <summary>Records tried per table when a version has no check record yet.</summary>
	private const int SampleSize = 20;

	private const string Owner = "server";

	private static readonly byte[] KnownText = Encoding.ASCII.GetBytes("chat-server-master-secret-check");

	public async Task EstablishAsync(AppDbContext db, CancellationToken ct = default)
	{
		string current = masterSecrets.CurrentVersion;
		SyncMasterKeyCheckEntity? check = await FindAsync(db, current, ct);
		if (check is null)
		{
			Sample sample = await SampleAsync(db, current, ct);
			if (sample is { Tried: > 0, Opened: false })
			{
				throw new MasterSecretMismatchException(current);
			}

			// Read back: of two replicas that start together with different bytes only the first one is right.
			await RecordAsync(db, current, ct);
			check = await FindAsync(db, current, ct)
				?? throw new InvalidOperationException("The master secret check record was not stored.");
			await EstablishOlderAsync(db, current, ct);
		}

		if (!Opens(check))
		{
			throw new MasterSecretMismatchException(current);
		}
	}

	public async Task<bool> IsRightSecretAsync(AppDbContext db, string version, CancellationToken ct = default)
	{
		bool right;
		if (await FindAsync(db, version, ct) is { } check)
		{
			right = Opens(check);
		}
		else
		{
			// One record alone cannot tell its own damage from a wrong secret, like a version that a single
			// record carries (IProtectedMessageKeyStore.IsKnownVersionAsync).
			Sample sample = await SampleAsync(db, version, ct);
			right = sample.Opened || sample.Tried < 2;
		}

		if (!right)
		{
			masterSecrets.Reload(version);
		}
		return right;
	}

	/// <summary>Best effort: a version whose secret is missing or opens nothing keeps being judged by its records.</summary>
	private async Task EstablishOlderAsync(AppDbContext db, string current, CancellationToken ct)
	{
		List<string> versions = await db.SyncMessageKeys.Select(k => k.KeyVersion)
			.Union(db.SyncRecoveryEnvelopes.Select(e => e.MasterKeyVersion))
			.Union(db.SyncAuthorKeyEscrows.Select(e => e.MasterKeyVersion))
			.Where(v => v != current)
			.ToListAsync(ct);

		foreach (string version in versions)
		{
			try
			{
				if ((await SampleAsync(db, version, ct)).Opened)
				{
					await RecordAsync(db, version, ct);
				}
				else
				{
					logger.LogError("The mounted master secret version {Version} opens none of the records tried.", version);
				}
			}
			catch (MasterSecretUnavailableException ex)
			{
				logger.LogWarning(ex, "Master secret version {Version} still protects records, but it is not available.", version);
			}
		}
	}

	private static Task<SyncMasterKeyCheckEntity?> FindAsync(AppDbContext db, string version, CancellationToken ct) =>
		db.SyncMasterKeyChecks.AsNoTracking().FirstOrDefaultAsync(c => c.Version == version, ct);

	private async Task RecordAsync(AppDbContext db, string version, CancellationToken ct)
	{
		ProtectedKeyMaterial material = new AesGcmMessageKeyProtector(new PinnedVersion(masterSecrets, version))
			.Protect(KnownText, ContextOf(version));
		DateTime now = clock.GetUtcNow().UtcDateTime;
		await db.Database.ExecuteSqlInterpolatedAsync($"""
			INSERT INTO "SyncMasterKeyChecks" ("Version", "Ciphertext", "Nonce", "Tag", "CreatedAtUtc")
			VALUES ({version}, {material.Ciphertext}, {material.Nonce}, {material.Tag}, {now})
			ON CONFLICT DO NOTHING
			""", ct);
	}

	private bool Opens(SyncMasterKeyCheckEntity check) =>
		Opens(new ProtectedKeyMaterial(check.Version, check.Nonce, check.Ciphertext, check.Tag), ContextOf(check.Version));

	private bool Opens(ProtectedKeyMaterial material, KeyProtectionContext context)
	{
		try
		{
			new AesGcmMessageKeyProtector(masterSecrets).Unprotect(material, context);
			return true;
		}
		catch (KeyProtectionIntegrityException)
		{
			return false;
		}
	}

	private async Task<Sample> SampleAsync(AppDbContext db, string version, CancellationToken ct)
	{
		List<SyncMessageKeyEntity> messageKeys = await db.SyncMessageKeys.AsNoTracking()
			.Where(k => k.KeyVersion == version).Take(SampleSize).ToListAsync(ct);
		List<SyncRecoveryEnvelopeEntity> envelopes = await db.SyncRecoveryEnvelopes.AsNoTracking()
			.Where(e => e.MasterKeyVersion == version).Take(SampleSize).ToListAsync(ct);
		List<SyncAuthorKeyEscrowEntity> escrows = await db.SyncAuthorKeyEscrows.AsNoTracking()
			.Where(e => e.MasterKeyVersion == version).Take(SampleSize).ToListAsync(ct);

		IEnumerable<(ProtectedKeyMaterial Material, KeyProtectionContext Context)> records =
		[
			.. messageKeys.Select(k => (
				new ProtectedKeyMaterial(version, k.Nonce, k.ProtectedKey, k.Tag),
				new KeyProtectionContext(k.FormatVersion, k.Purpose, k.ChatId, k.MessageId))),
			.. envelopes.Select(e => (
				new ProtectedKeyMaterial(version, e.Nonce, e.ProtectedEnvelope, e.Tag),
				RecoveryEnvelopeService.ContextFor(e.AccountId, e.RecoveryVersion))),
			.. escrows.Select(e => (
				new ProtectedKeyMaterial(version, e.Nonce, e.ProtectedPayload, e.Tag),
				RecoveryEnvelopeService.EscrowContextFor(e.AccountId, e.RecoveryVersion, e.AuthorKeyId))),
		];
		return new Sample(
			messageKeys.Count + envelopes.Count + escrows.Count,
			records.Any(record => Opens(record.Material, record.Context)));
	}

	private static KeyProtectionContext ContextOf(string version) =>
		new(KeyProtectionFormatVersions.V1, KeyProtectionPurposes.MasterSecretCheck, Owner, version);

	private readonly record struct Sample(int Tried, bool Opened);

	/// <summary>The same secrets with another version as the one to protect with.</summary>
	private sealed class PinnedVersion(IMasterSecretProvider secrets, string version) : IMasterSecretProvider
	{
		public string CurrentVersion => version;

		public byte[] GetKey(string requested) => secrets.GetKey(requested);
	}
}
