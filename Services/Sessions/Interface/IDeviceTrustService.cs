using Database.Context;
using Services.Sessions.Models;
using WireContracts = Services.Sync.Contracts;

namespace Services.Sessions.Interface;

public interface IDeviceTrustService
{
	/// <summary>
	/// Reads the account's current trusted-device count and <see cref="Database.Entities.Sync.SyncAccountEntity.RevocationBarrierActive"/>
	/// together, plus whether <paramref name="deviceRegistrationId"/> ITSELF is already trusted (see
	/// <see cref="EnrollmentRequirementKind.AlreadyTrustedReauthentication"/>). Callers that will act on
	/// this (enroll a device) must re-run it again at commit under a row lock on the account
	/// (<see cref="TryTrustPendingDeviceAsync"/> does this itself) - this standalone read is for the
	/// earlier "what challenge purpose should I even issue" decision, which is inherently advisory (a
	/// concurrent revocation between this call and commit is exactly what the commit-time re-check
	/// exists to catch).
	/// </summary>
	Task<EnrollmentRequirement> DetermineEnrollmentRequirementAsync(AppDbContext db, string accountId, string deviceRegistrationId, CancellationToken ct = default);

	/// <summary>
	/// Whether a verified recovery proof alone may authorize this registration right now, i.e. the
	/// account's sticky barrier is down. Checked BEFORE the sealed recovery envelope is released (a
	/// blocked device must not even receive openable authorship material) and again, under the commit
	/// locks, by <see cref="TryTrustPendingDeviceAsync"/> - one rule, two enforcement points.
	/// </summary>
	Task<bool> IsRecoverySufficientAsync(AppDbContext db, string accountId, string deviceRegistrationId, CancellationToken ct = default);

	Task<EnrollmentRequirement> TryTrustPendingDeviceAsync(
		AppDbContext db, string accountId, string deviceRegistrationId, ApprovalAssertion? approval,
		bool recoveryProofVerified, DateTime now, CancellationToken ct = default);

	/// <summary>
	/// The account context's currently trusted devices, newest first - what the person chooses from when
	/// revoking one. Pending and revoked registrations are not listed.
	/// </summary>
	Task<IReadOnlyList<WireContracts.TrustedDevice>> ListTrustedDevicesAsync(
		AppDbContext db, string accountId, string currentDeviceRegistrationId, CancellationToken ct = default);

	Task<IReadOnlyList<string>> RevokeDeviceAsync(
		AppDbContext db, string accountId, string actingDeviceRegistrationId, long actingTrustVersion,
		string targetDeviceRegistrationId, DateTime now, string actingSessionId, CancellationToken ct = default);

	Task<IReadOnlyList<string>> LogOutDeviceAsync(
		AppDbContext db, string accountId, string deviceRegistrationId, string actingSessionId, DateTime now, CancellationToken ct = default);
}
