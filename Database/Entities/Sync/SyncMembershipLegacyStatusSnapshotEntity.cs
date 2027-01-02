namespace Database.Entities.Sync;

public class SyncMembershipLegacyStatusSnapshotEntity
{
	public SyncMembershipLegacyStatusSnapshotEntity(
		string membershipId, int legacyMessageId, int recipientLegacyUserId, long capturedAtChangeSequence)
	{
		MembershipId = membershipId;
		LegacyMessageId = legacyMessageId;
		RecipientLegacyUserId = recipientLegacyUserId;
		CapturedAtChangeSequence = capturedAtChangeSequence;
	}

	private SyncMembershipLegacyStatusSnapshotEntity() { }

	/// <summary>The frozen stint whose archive this status belongs to.</summary>
	public string MembershipId { get; set; } = null!;

	public int LegacyMessageId { get; set; }

	/// <summary>The person this status is about - never the device: the public mark is per recipient.</summary>
	public int RecipientLegacyUserId { get; set; }

	public DateTime? ReceivedAtUtc { get; set; }

	public DateTime? SeenAtUtc { get; set; }

	/// <summary>The chat change sequence of the removal/leave event this snapshot was captured at.</summary>
	public long CapturedAtChangeSequence { get; set; }

	public virtual SyncMembershipEntity Membership { get; set; } = null!;
	public virtual MessageEntity Message { get; set; } = null!;
	public virtual UserEntity RecipientUser { get; set; } = null!;
}
