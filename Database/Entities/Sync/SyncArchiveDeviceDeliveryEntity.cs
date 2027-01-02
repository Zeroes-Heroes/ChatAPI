namespace Database.Entities.Sync;

public class SyncArchiveDeviceDeliveryEntity
{
	public SyncArchiveDeviceDeliveryEntity(string membershipId, string localInstanceId, int legacyMessageId, DateTime storedAtUtc)
	{
		MembershipId = membershipId;
		LocalInstanceId = localInstanceId;
		LegacyMessageId = legacyMessageId;
		StoredAtUtc = storedAtUtc;
	}

	private SyncArchiveDeviceDeliveryEntity() { }

	public string MembershipId { get; set; } = null!;

	public string LocalInstanceId { get; set; } = null!;

	public int LegacyMessageId { get; set; }

	public DateTime StoredAtUtc { get; set; }

	public virtual SyncMembershipEntity Membership { get; set; } = null!;
	public virtual SyncLocalInstanceEntity LocalInstance { get; set; } = null!;
	public virtual MessageEntity Message { get; set; } = null!;
}
