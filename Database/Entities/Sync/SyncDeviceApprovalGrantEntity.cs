namespace Database.Entities.Sync;

public class SyncDeviceApprovalGrantEntity
{
	public SyncDeviceApprovalGrantEntity(
		string challengeId, string accountId, string pendingDeviceRegistrationId, string pendingKeyId,
		byte[] pendingPublicKeySpki, string pendingLocalInstanceId, string approvingDeviceRegistrationId,
		string approvingSessionId, byte[] signature, DateTime expiresAtUtc, DateTime createdAtUtc)
	{
		ChallengeId = challengeId;
		AccountId = accountId;
		PendingDeviceRegistrationId = pendingDeviceRegistrationId;
		PendingKeyId = pendingKeyId;
		PendingPublicKeySpki = pendingPublicKeySpki;
		PendingLocalInstanceId = pendingLocalInstanceId;
		ApprovingDeviceRegistrationId = approvingDeviceRegistrationId;
		ApprovingSessionId = approvingSessionId;
		Signature = signature;
		ExpiresAtUtc = expiresAtUtc;
		CreatedAtUtc = createdAtUtc;
	}

	private SyncDeviceApprovalGrantEntity() { }

	/// <summary>Primary key: one grant per pending request, because the challenge itself is one-use.</summary>
	public string ChallengeId { get; set; } = null!;

	public string AccountId { get; set; } = null!;

	public string PendingDeviceRegistrationId { get; set; } = null!;

	public string PendingKeyId { get; set; } = null!;

	/// <summary>The exact DER SubjectPublicKeyInfo the approver signed over - compared byte-for-byte with the challenge's own key at register time, so a requester cannot swap keys after being approved.</summary>
	public byte[] PendingPublicKeySpki { get; set; } = null!;

	/// <summary>The requesting local SQLite copy this approval was granted for; register refuses any other.</summary>
	public string PendingLocalInstanceId { get; set; } = null!;

	public string ApprovingDeviceRegistrationId { get; set; } = null!;

	public string ApprovingSessionId { get; set; } = null!;

	/// <summary>64-byte IEEE P1363 R||S ES256 signature over the pinned chat-device-approval-v1 array.</summary>
	public byte[] Signature { get; set; } = null!;

	/// <summary>Copied from the challenge: an approval can never outlive the request it approves.</summary>
	public DateTime ExpiresAtUtc { get; set; }

	public DateTime CreatedAtUtc { get; set; }

	public DateTime? ConsumedAtUtc { get; set; }

	public virtual SyncAccountEntity Account { get; set; } = null!;
	public virtual SyncDeviceChallengeEntity Challenge { get; set; } = null!;
}
