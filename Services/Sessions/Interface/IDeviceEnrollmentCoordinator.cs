using Database.Context;
using Services.Sessions.Authorization;
using WireContracts = Services.Sync.Contracts;

namespace Services.Sessions.Interface;

/// <summary>
/// Thin orchestration over the focused primitives (<see cref="IDeviceChallengeService"/>,
/// <see cref="IDeviceProofVerifier"/>, <see cref="IDeviceTrustService"/>,
/// <see cref="IRefreshTokenService"/>, <see cref="ISessionTokenIssuer"/>,
/// <see cref="ISyncAccountProvisioningService"/>) for the two device-enrollment HTTP endpoints. Holds
/// no business rules of its own beyond call ordering and transaction boundaries - every actual
/// decision/invariant lives in one of the composed services.
/// </summary>
public interface IDeviceEnrollmentCoordinator
{
	Task<WireContracts.DeviceChallenge> RequestEnrollmentChallengeAsync(
		AppDbContext db, int legacyUserId, string deviceRegistrationId, string keyId, byte[] spki,
		string localInstanceId, CancellationToken ct = default);

	Task<WireContracts.SessionTokens> RegisterDeviceAsync(
		AppDbContext db, BootstrapCredential credential, string localInstanceId,
		WireContracts.DeviceProof proof, WireContracts.DeviceApproval? approval, CancellationToken ct = default);
}
