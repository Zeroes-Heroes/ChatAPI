namespace Services.Sync.Contracts;

public sealed record DevicePublicKey(
	string KeyId,
	string Spki);

public sealed record DeviceChallenge(
	string ChallengeId,
	ChallengePurpose Purpose,
	string AccountContextId,
	string DeviceRegistrationId,
	DevicePublicKey PublicKey,
	string Nonce,
	string ExpiresAtUtc);

public sealed record DeviceProof(
	string ChallengeId,
	string Signature);

public sealed record DeviceApproval(
	string ChallengeId,
	SessionContext ApprovingSession,
	string Signature);

public sealed record SessionTokens(
	SessionContext Session,
	string AccessToken,
	string AccessTokenExpiresAtUtc,
	string RefreshToken,
	string RefreshTokenExpiresAtUtc);

public sealed record RefreshSessionRequest(
	string SessionId,
	string RefreshOperationId,
	string RefreshToken,
	DeviceProof Proof);

public sealed record RefreshSessionResult(
	RefreshOutcome Outcome,
	SessionTokens? Tokens,
	int? RetryAfterMs);

public sealed record SessionBindingChallengeRequest(
	string SessionId,
	string RefreshOperationId);

public sealed record RevokeDeviceRequest(string TargetDeviceRegistrationId);

/// <summary>One currently trusted device of the caller's account context. <see cref="DeviceRegistrationId"/> is what a revoke names; <see cref="IsCurrent"/> marks the device that asked.</summary>
public sealed record TrustedDevice(
	string DeviceRegistrationId,
	string AddedAtUtc,
	bool IsCurrent);

public sealed record DeviceChallengeRequest(
	string DeviceRegistrationId,
	DevicePublicKey PublicKey,
	string LocalInstanceId);

public sealed record DeviceRegisterRequest(
	string LocalInstanceId,
	DeviceProof Proof,
	DeviceApproval? Approval);

public sealed record SessionControlEvent(
	int ProtocolVersion,
	string SessionId,
	SessionControlReason Reason);

public sealed record RecoveryKdf(
	string Algorithm,
	string Salt,
	int MemoryKiB,
	int Iterations,
	int Parallelism);

public sealed record RecoveryPackage(
	int ProtocolVersion,
	string AccountContextId,
	string Version,
	RecoveryKdf Kdf,
	EncryptedContent Content,
	string VerificationKeySpki);

public sealed record StoreRecoveryEnvelopeRequest(
	int ProtocolVersion,
	string Version,
	RecoveryKdf Kdf,
	EncryptedContent Content,
	string VerificationKeySpki);

public sealed record RecoveryEnvelopeView(
	string AccountContextId,
	string? ConfirmedVersion,
	string NextVersion,
	IReadOnlyList<RecoveryPackage> Candidates);

public sealed record ConfirmRecoveryEnvelopeRequest(string Version);

public sealed record RecoveryBootstrapChallenge(
	DeviceChallenge Challenge,
	IReadOnlyList<RecoveryPackage> Candidates,
	IReadOnlyList<AuthorKeyEscrowEntry> Escrows);

public sealed record AuthorKeyEscrowEntry(
	string RecoveryVersion,
	string AuthorKeyId,
	string ChatId,
	string AuthorKeyVersion,
	string EphemeralPublicKeySpki,
	EncryptedContent Content);

public sealed record StoreAuthorKeyEscrowRequest(
	int ProtocolVersion,
	IReadOnlyList<AuthorKeyEscrowEntry> Entries);

public sealed record RecoveryRegisterRequest(
	string LocalInstanceId,
	DeviceProof Proof,
	string RecoveryVersion,
	DeviceProof RecoveryProof);

public sealed record AuthorKeyHandoff(
	string EphemeralPublicKeySpki,
	EncryptedContent Content);

public sealed record AuthorKeyHandoffView(
	string ChallengeId,
	string EphemeralPublicKeySpki,
	EncryptedContent Content);

public sealed record AcknowledgeHandoffRequest(string ChallengeId);

public sealed record PendingApprovalRequest(
	string ChallengeId,
	ChallengePurpose Purpose,
	string AccountContextId,
	string DeviceRegistrationId,
	DevicePublicKey PublicKey,
	string LocalInstanceId,
	string Nonce,
	string RequestedAtUtc,
	string ExpiresAtUtc);

public sealed record ApproveDeviceRequest(
	string ChallengeId,
	string Signature,
	AuthorKeyHandoff? Handoff);

public sealed record ApproveDeviceResult(
	DeviceApprovalOutcome Outcome,
	string ChallengeId,
	string DeviceRegistrationId);

public sealed record StartNewAccountContextRequest(string OperationId);

public sealed record NewAccountContextResult(
	string AccountContextId,
	string PreviousAccountContextId);

