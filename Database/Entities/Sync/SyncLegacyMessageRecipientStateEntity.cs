using Database.Enums.Sync;

namespace Database.Entities.Sync;

public class SyncLegacyMessageRecipientStateEntity
{
	public SyncLegacyMessageRecipientStateEntity(string membershipId, int legacyMessageId, string chatId, string accountId, long version)
	{
		MembershipId = membershipId;
		LegacyMessageId = legacyMessageId;
		ChatId = chatId;
		AccountId = accountId;
		Version = version;
	}

	private SyncLegacyMessageRecipientStateEntity() { }

	/// <summary>The recipient's own membership stint - the access period this status belongs to.</summary>
	public string MembershipId { get; set; } = null!;

	public int LegacyMessageId { get; set; }

	/// <summary>Denormalized from Membership for the composite FK below, which pins this row to the stint's true chat.</summary>
	public string ChatId { get; set; } = null!;

	/// <summary>Denormalized from Membership; the person this status is about, never a device.</summary>
	public string AccountId { get; set; } = null!;

	/// <summary>Monotonic per row: incremented on every accepted change, and returned to the device as the receipt's StateVersion.</summary>
	public long Version { get; set; }

	public DateTime? ReceivedAtUtc { get; set; }

	public DateTime? SeenAtUtc { get; set; }

	public SyncSeenReason? SeenReason { get; set; }

	public DateTime? SeenClientReportedAtUtc { get; set; }

	public virtual SyncMembershipEntity Membership { get; set; } = null!;
	public virtual MessageEntity Message { get; set; } = null!;
}
