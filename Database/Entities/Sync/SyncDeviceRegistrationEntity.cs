using Database.Enums.Sync;

namespace Database.Entities.Sync;

public class SyncDeviceRegistrationEntity
{
	public SyncDeviceRegistrationEntity(
		string id, string accountId, DateTime createdAtUtc,
		string keyId, byte[] publicKeySpki, bool isFirstDevice, string? approvedByDeviceRegistrationId)
	{
		Id = id;
		AccountId = accountId;
		CreatedAtUtc = createdAtUtc;
		KeyId = keyId;
		PublicKeySpki = publicKeySpki;
		TrustState = DeviceTrustState.Pending;
		TrustVersion = 1;
		IsFirstDevice = isFirstDevice;
		ApprovedByDeviceRegistrationId = approvedByDeviceRegistrationId;
	}

	private SyncDeviceRegistrationEntity() { }

	public string Id { get; set; } = null!;

	public string AccountId { get; set; } = null!;

	public DateTime CreatedAtUtc { get; set; }

	public int? UserDeviceId { get; set; }

	/// <summary>Opaque id for <see cref="PublicKeySpki"/>, chosen by the client (the chat-device-proof-v1 array's own "keyId" field) - not a hardware identifier, per docs/sync-contract-v1.md: "DeviceRegistrationId denotes a registration with a verified possession key, not a hardware ID."</summary>
	public string KeyId { get; set; } = null!;

	/// <summary>DER SubjectPublicKeyInfo for the P-256 device key this registration is bound to. The server-authorized source of truth for every device-proof/refresh-proof verification - never trusted from a request body's own embedded key.</summary>
	public byte[] PublicKeySpki { get; set; } = null!;

	public DeviceTrustState TrustState { get; set; }

	/// <summary>The trust epoch embedded in every token minted for this device. Incremented on revoke; never decremented or reused.</summary>
	public long TrustVersion { get; set; }

	public DateTime? RevokedAtUtc { get; set; }

	public bool IsFirstDevice { get; set; }

	public string? ApprovedByDeviceRegistrationId { get; set; }

	public virtual SyncAccountEntity Account { get; set; } = null!;
	public virtual ICollection<SyncLocalInstanceEntity> LocalInstances { get; set; } = [];
	public virtual SyncDeviceRegistrationEntity? ApprovedByDevice { get; set; }
}
