using Database.Context;
using Services.Sessions.Authorization;
using WireContracts = Services.Sync.Contracts;

namespace Services.Recovery.Interface;

public interface IRecoveryEnrollmentCoordinator
{
	/// <summary>Issues a Recovery-purpose challenge for this exact device/key/local instance and returns the sealed candidates to try the secret against.</summary>
	/// <exception cref="RecoveryEnvelopeInvalidException">This account context has no recovery envelope at all.</exception>
	Task<WireContracts.RecoveryBootstrapChallenge> RequestRecoveryChallengeAsync(
		AppDbContext db, int legacyUserId, string deviceRegistrationId, string keyId, byte[] spki,
		string localInstanceId, CancellationToken ct = default);

	/// <summary>Consumes the challenge, verifies the device proof AND the recovery proof, applies the trust decision and issues a session - one transaction.</summary>
	/// <exception cref="Services.Sessions.ChallengeInvalidException">Unknown/expired/consumed challenge, wrong purpose, or a different local instance.</exception>
	/// <exception cref="Services.Sessions.DeviceProofInvalidException">Either proof fails, or they are not bound to the same challenge.</exception>
	/// <exception cref="Services.Sessions.DeviceApprovalRequiredException">The account's revocation barrier makes another trusted device's approval mandatory, even with a valid recovery proof.</exception>
	Task<WireContracts.SessionTokens> RegisterWithRecoveryAsync(
		AppDbContext db, BootstrapCredential credential, WireContracts.RecoveryRegisterRequest request, CancellationToken ct = default);
}
