namespace Database.Entities.Sync;

public class SyncLegacyMessageDeviceStateEntity
{
	public SyncLegacyMessageDeviceStateEntity(
		int legacyMessageId, string localInstanceId, string deviceRegistrationId,
		string accountId, string membershipId, string chatId, long version)
	{
		LegacyMessageId = legacyMessageId;
		LocalInstanceId = localInstanceId;
		DeviceRegistrationId = deviceRegistrationId;
		AccountId = accountId;
		MembershipId = membershipId;
		ChatId = chatId;
		Version = version;
	}

	private SyncLegacyMessageDeviceStateEntity() { }

	public int LegacyMessageId { get; set; }

	public string LocalInstanceId { get; set; } = null!;

	public string DeviceRegistrationId { get; set; } = null!;

	/// <summary>Denormalized from Membership for the composite FK below; the owner of the device and of the stint must be the same account.</summary>
	public string AccountId { get; set; } = null!;

	/// <summary>The stint under which this device holds the message - an archive restore records progress against the frozen stint it is restoring.</summary>
	public string MembershipId { get; set; } = null!;

	/// <summary>Denormalized from Membership for the composite FK below.</summary>
	public string ChatId { get; set; } = null!;

	public long Version { get; set; }

	public DateTime? CiphertextStoredAtUtc { get; set; }

	public DateTime? ReceivedAtUtc { get; set; }

	public DateTime? ObservedSeenAtUtc { get; set; }

	public virtual SyncLocalInstanceEntity LocalInstance { get; set; } = null!;
	public virtual SyncMembershipEntity Membership { get; set; } = null!;
	public virtual MessageEntity Message { get; set; } = null!;
}
