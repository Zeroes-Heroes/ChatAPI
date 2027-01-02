using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Crypto;
using Services.Sessions.Authorization;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using WireContracts = Services.Sync.Contracts;

namespace Services.Sessions.Service;

public sealed class DeviceEnrollmentCoordinator(
	TimeProvider timeProvider,
	ISyncAccountProvisioningService accountProvisioning,
	IDeviceChallengeService challengeService,
	IDeviceProofVerifier proofVerifier,
	IDeviceTrustService trustService,
	IRefreshTokenService refreshTokenService,
	ISessionTokenIssuer tokenIssuer) : IDeviceEnrollmentCoordinator
{
	public async Task<WireContracts.DeviceChallenge> RequestEnrollmentChallengeAsync(
		AppDbContext db, int legacyUserId, string deviceRegistrationId, string keyId, byte[] spki,
		string localInstanceId, CancellationToken ct = default)
	{
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;
		SyncAccountEntity account = await accountProvisioning.GetOrCreateActiveAccountAsync(db, legacyUserId, now, ct);

		EnrollmentRequirement requirement = await trustService.DetermineEnrollmentRequirementAsync(db, account.Id, deviceRegistrationId, ct);
		if (requirement.Kind == EnrollmentRequirementKind.BlockedNoTrustedDeviceAvailable)
		{
			throw new DeviceApprovalRequiredException("No currently trusted device is available to approve this registration.");
		}

		return await challengeService.IssueEnrollmentChallengeAsync(db, account.Id, deviceRegistrationId, keyId, spki, localInstanceId, requirement.Purpose, ct);
	}

	public async Task<WireContracts.SessionTokens> RegisterDeviceAsync(
		AppDbContext db, BootstrapCredential credential, string localInstanceId,
		WireContracts.DeviceProof proof, WireContracts.DeviceApproval? approval, CancellationToken ct = default)
	{
		int legacyUserId = credential.UserId;
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;

		await using var tx = await db.Database.BeginTransactionAsync(ct);

		// The account row comes before the challenge and the approval grant: RevokeDeviceAsync holds it while
		// it ends both, so the other order deadlocks with it.
		await db.SyncAccounts
			.FromSqlInterpolated(
				$"""
				SELECT * FROM "SyncAccounts"
				WHERE "Id" = (SELECT "AccountId" FROM "SyncDeviceChallenges" WHERE "Id" = {proof.ChallengeId}) FOR UPDATE
				""")
			.AsNoTracking()
			.ToListAsync(ct);

		SyncDeviceChallengeEntity challenge = await challengeService.ConsumeAsync(db, proof.ChallengeId, ct);

		if (challenge.Purpose != ChallengePurpose.Enrollment && challenge.Purpose != ChallengePurpose.DeviceApproval)
		{
			throw new ChallengeInvalidException("Challenge purpose is not valid for device registration.");
		}

		SyncAccountEntity account = await db.SyncAccounts.AsNoTracking().SingleAsync(a => a.Id == challenge.AccountId, ct);
		if (account.LegacyUserId != legacyUserId || account.EndedAtUtc is not null)
		{
			throw new SessionNotTrustedException("Challenge does not belong to the authenticated bootstrap identity's current context.");
		}

		await credential.RequireCurrentAsync(db, challenge.DeviceRegistrationId, ct);

		DeviceProofBinding binding = new(
			challenge.Id, challenge.Purpose.ToString(), challenge.AccountId, challenge.DeviceRegistrationId,
			challenge.KeyId, challenge.PublicKeySpki, challenge.Nonce, RfcTimestamp.Format(challenge.ExpiresAtUtc));

		if (!Base64Url.TryDecode(proof.Signature, out byte[] proofSignature))
		{
			throw new DeviceProofInvalidException("Signature is not canonical base64url.");
		}
		proofVerifier.VerifyDeviceProof(binding, challenge.PublicKeySpki, proofSignature);

		if (challenge.LocalInstanceId is null || !string.Equals(challenge.LocalInstanceId, localInstanceId, StringComparison.Ordinal))
		{
			throw new ChallengeInvalidException("Challenge was not issued for this local instance.");
		}

		ApprovalAssertion? assertion = approval is not null
			? await VerifySuppliedApprovalAsync(db, challenge, binding, approval, ct)
			: await ConsumeRecordedApprovalAsync(db, challenge, binding, now, ct);

		// Re-decides and mutates under an account row lock, re-reading the approver's own trust and
		// session liveness there - the authoritative, commit-time check.
		await trustService.TryTrustPendingDeviceAsync(db, challenge.AccountId, challenge.DeviceRegistrationId, assertion, recoveryProofVerified: false, now, ct);

		long trustVersion = await db.SyncDeviceRegistrations.AsNoTracking()
			.Where(d => d.AccountId == challenge.AccountId && d.Id == challenge.DeviceRegistrationId)
			.Select(d => d.TrustVersion)
			.SingleAsync(ct);

		await LocalInstanceRegistrar.EnsureRecordedAsync(db, challenge.AccountId, challenge.DeviceRegistrationId, localInstanceId, now, ct);

		NewSession newSession = await refreshTokenService.CreateSessionAsync(
			db, challenge.AccountId, challenge.DeviceRegistrationId, localInstanceId, trustVersion, now, ct);

		await db.SaveChangesAsync(ct);
		await tx.CommitAsync(ct);

		SessionIdentity identity = new(legacyUserId, challenge.AccountId, newSession.SessionId, challenge.DeviceRegistrationId, localInstanceId, newSession.TrustVersion);
		return tokenIssuer.IssueTokens(identity, newSession.RawRefreshToken, newSession.RefreshTokenExpiresAtUtc, now);
	}

	/// <summary>
	/// The approval travelled with the registering device itself. The approving device's key is still
	/// read fresh from the database - never from <c>ApprovingSession</c>'s own claims - per
	/// docs/sync-contract-v1.md: "supplied ApprovingSession is not authority". An unverifiable signature
	/// yields <c>SignatureVerified = false</c> rather than an exception, so the commit-time decision
	/// (which may not need an approval at all) stays the single place that refuses.
	/// </summary>
	private async Task<ApprovalAssertion> VerifySuppliedApprovalAsync(
		AppDbContext db, SyncDeviceChallengeEntity challenge, DeviceProofBinding binding,
		WireContracts.DeviceApproval approval, CancellationToken ct)
	{
		if (!string.Equals(approval.ChallengeId, challenge.Id, StringComparison.Ordinal))
		{
			throw new DeviceProofInvalidException("Approval is not bound to the challenge being registered.");
		}

		string approverId = approval.ApprovingSession.Device.DeviceRegistrationId;
		SyncDeviceRegistrationEntity? approver = await db.SyncDeviceRegistrations.AsNoTracking()
			.SingleOrDefaultAsync(d => d.AccountId == challenge.AccountId && d.Id == approverId, ct);

		bool verified = false;
		if (approver is not null && Base64Url.TryDecode(approval.Signature, out byte[] approvalSignature))
		{
			try
			{
				proofVerifier.VerifyDeviceApproval(binding, approver.PublicKeySpki, approvalSignature);
				verified = true;
			}
			catch (DeviceProofInvalidException)
			{
				verified = false;
			}
		}

		return new ApprovalAssertion(approverId, approval.ApprovingSession.SessionId, verified);
	}

	private async Task<ApprovalAssertion?> ConsumeRecordedApprovalAsync(
		AppDbContext db, SyncDeviceChallengeEntity challenge, DeviceProofBinding binding, DateTime now, CancellationToken ct)
	{
		SyncDeviceApprovalGrantEntity? grant = await db.SyncDeviceApprovalGrants.AsNoTracking()
			.FirstOrDefaultAsync(g => g.ChallengeId == challenge.Id, ct);
		if (grant is null)
		{
			return null;
		}

		bool bindsThisRequest = grant.AccountId == challenge.AccountId
			&& grant.PendingDeviceRegistrationId == challenge.DeviceRegistrationId
			&& grant.PendingKeyId == challenge.KeyId
			&& grant.PendingPublicKeySpki.SequenceEqual(challenge.PublicKeySpki)
			&& grant.PendingLocalInstanceId == challenge.LocalInstanceId
			&& grant.ExpiresAtUtc == challenge.ExpiresAtUtc;
		if (!bindsThisRequest || grant.ExpiresAtUtc <= now)
		{
			return null;
		}

		SyncDeviceRegistrationEntity? approver = await db.SyncDeviceRegistrations.AsNoTracking()
			.SingleOrDefaultAsync(d => d.AccountId == grant.AccountId && d.Id == grant.ApprovingDeviceRegistrationId, ct);
		if (approver is null)
		{
			return null;
		}

		try
		{
			proofVerifier.VerifyDeviceApproval(binding, approver.PublicKeySpki, grant.Signature);
		}
		catch (DeviceProofInvalidException)
		{
			return null;
		}

		// One atomic conditional claim, exactly like the challenge's own consumption: two concurrent
		// register attempts carrying the same grant can never both consume it. Participates in this
		// method's caller's ambient transaction, so an abandoned registration rolls the claim back
		// together with everything else rather than burning the approval. An approval this registration
		// waited for is newer than `now`, and the schema refuses an earlier end.
		int claimed = await db.Database.ExecuteSqlInterpolatedAsync(
			$"""
			UPDATE "SyncDeviceApprovalGrants" SET "ConsumedAtUtc" = GREATEST({now}, "CreatedAtUtc")
			WHERE "ChallengeId" = {grant.ChallengeId} AND "ConsumedAtUtc" IS NULL
			""", ct);
		if (claimed != 1)
		{
			return null;
		}

		return new ApprovalAssertion(grant.ApprovingDeviceRegistrationId, grant.ApprovingSessionId, true);
	}
}
