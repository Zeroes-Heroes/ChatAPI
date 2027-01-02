using Database.Enums.Sync;

namespace Database.Entities.Sync;

/// <summary>
/// One join-to-leave "stint" of an account's membership in a chat. Rejoining creates a new row
/// with a new Id rather than reusing the old one, so the old stint can stay Frozen with its own
/// history grants (the archive) while the new stint gets its own current rights.
/// </summary>
public class SyncMembershipEntity
{
	public SyncMembershipEntity(string id, string chatId, string accountId, SyncMembershipState state, long rightsVersion, DateTime createdAtUtc)
	{
		Id = id;
		ChatId = chatId;
		AccountId = accountId;
		State = state;
		RightsVersion = rightsVersion;
		CreatedAtUtc = createdAtUtc;
	}

	private SyncMembershipEntity() { }

	public string Id { get; set; } = null!;

	public string ChatId { get; set; } = null!;

	public string AccountId { get; set; } = null!;

	public SyncMembershipState State { get; set; }

	public long RightsVersion { get; set; }

	public DateTime CreatedAtUtc { get; set; }

	public DateTime? EndedAtUtc { get; set; }

	public long? LastMessageSequenceAtAccountEnd { get; set; }

	public SyncMembershipEndReason? EndReason { get; set; }

	/// <summary>Who removed this member; null when the member left on their own or the stint is still active.</summary>
	public string? EndedByAccountId { get; set; }

	public string? AddedByAccountId { get; set; }

	public DateTime? LegacyHistoryFromUtc { get; set; }

	/// <summary>
	/// The chat change position at which the change that added this member began. Everyone added by one change
	/// shares it, so members added together are inside each other's period. The end of the period is
	/// <see cref="SyncMembershipMetadataSnapshotEntity.CapturedAtChangeSequence"/>. Null for a stint added
	/// by a replica that did not record positions: while its addition is in the change journal the position is
	/// read from there, and retention stores it here before removing the addition. A stint whose addition had
	/// left the journal earlier stays null, and its start is told by time.
	/// </summary>
	public long? StartedAtChangeSequence { get; set; }

	public virtual SyncChatEntity Chat { get; set; } = null!;
	public virtual SyncAccountEntity Account { get; set; } = null!;
	public virtual SyncAccountEntity? EndedByAccount { get; set; }
	public virtual SyncAccountEntity? AddedByAccount { get; set; }
	public virtual ICollection<SyncMembershipHistoryGrantEntity> HistoryGrants { get; set; } = [];

	public virtual ICollection<SyncMembershipSharedHistoryWindowEntity> SharedHistoryWindows { get; set; } = [];

	public virtual ICollection<SyncMembershipLegacyStatusSnapshotEntity> LegacyStatusSnapshots { get; set; } = [];

	public virtual ICollection<SyncArchiveDeviceDeliveryEntity> ArchiveDeviceDeliveries { get; set; } = [];

	public virtual SyncMembershipMetadataSnapshotEntity? MetadataSnapshot { get; set; }
	public virtual SyncUnreadStateEntity? Unread { get; set; }
}
