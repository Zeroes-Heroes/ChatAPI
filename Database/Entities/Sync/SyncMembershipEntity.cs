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

	/// <summary>
	/// Stage 07: who added this member - the actor of the stint's own MembershipEvent.Added, the exact
	/// counterpart of <see cref="EndedByAccountId"/>. Null for a founding member (the chat's creation is
	/// the event, not an addition) and for a stint projected from a pre-stage-07 legacy chat, where no
	/// actor was ever recorded. Keeping the actor on the stint row is what lets the wire event's
	/// ActorAccountContextId be derived per recipient (it must be null for a Removed event delivered to
	/// the removed subject) without storing a second, unconstrained copy on the change journal.
	/// </summary>
	public string? AddedByAccountId { get; set; }

	/// <summary>
	/// Stage 07: the lower bound of the legacy message history this stint may read, i.e. the
	/// legacy-stream equivalent of a <see cref="SyncMembershipHistoryGrantEntity"/> range start while
	/// real messages still live in the legacy <c>Messages</c> table (sequence-numbered SyncMessages
	/// arrive in stage 11). Set to the add time for a member added after creation - the conservative
	/// "no previous history" default, since choosing a shared period is stage 08 - and null for a
	/// founding/projected stint, which means "from the beginning of this chat". The upper bound is
	/// <see cref="EndedAtUtc"/>: a frozen stint keeps exactly what existed at its removal.
	/// </summary>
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

	/// <summary>Stage 08: the older history shared with this stint when it was added, as disjoint legacy-time windows. Empty for "no previous history" and for a founding/projected stint (whose participation window already starts at the beginning of the chat).</summary>
	public virtual ICollection<SyncMembershipSharedHistoryWindowEntity> SharedHistoryWindows { get; set; } = [];

	/// <summary>Stage 08: the public statuses of this stint's permitted legacy messages, frozen at its removal/leave.</summary>
	public virtual ICollection<SyncMembershipLegacyStatusSnapshotEntity> LegacyStatusSnapshots { get; set; } = [];

	/// <summary>Stage 08: private per-device progress of downloading this stint's archive. Never part of any public status.</summary>
	public virtual ICollection<SyncArchiveDeviceDeliveryEntity> ArchiveDeviceDeliveries { get; set; } = [];

	public virtual SyncMembershipMetadataSnapshotEntity? MetadataSnapshot { get; set; }
	public virtual SyncUnreadStateEntity? Unread { get; set; }
}
