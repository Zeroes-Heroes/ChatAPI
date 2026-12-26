namespace Database.Entities.Sync;

/// <summary>
/// Unread tracking for one membership stint. Keyed 1:1 by MembershipId (not account+chat), so a
/// rejoin naturally starts a fresh unread row on the new stint while the old stint's row stops
/// being written to and stands as its own frozen value - no separate freeze step is needed for unread.
/// ChatId is denormalized from Membership (same pattern as every other message-pointer table in
/// this model) so OldestUnreadMessageId/LatestUnreadMessageId and the membership itself can be
/// pinned to this row's chat via composite FKs, instead of being able to reference a message or
/// membership from any chat in the database.
/// </summary>
public class SyncUnreadStateEntity
{
	public SyncUnreadStateEntity(string membershipId, string chatId, long version, long count)
	{
		MembershipId = membershipId;
		ChatId = chatId;
		Version = version;
		Count = count;
	}

	private SyncUnreadStateEntity() { }

	public string MembershipId { get; set; } = null!;

	/// <summary>Denormalized from Membership for the composite FKs below.</summary>
	public string ChatId { get; set; } = null!;

	public long Version { get; set; }

	public long Count { get; set; }

	public string? OldestUnreadMessageId { get; set; }

	public string? LatestUnreadMessageId { get; set; }

	public DateTime? LatestUnreadCreatedAtUtc { get; set; }

	/// <summary>
	/// Stage 10: the same two pointers over the LEGACY <c>Messages</c> table, which is where every real
	/// message lives until stage 11. Deliberately two more columns on THIS row rather than a legacy twin
	/// table (the shape stage 08 used for its snapshots): a stint has exactly one unread counter, and a
	/// second table would mean two counters for one membership - the one thing this row must never allow.
	/// Both stay null while the sequence-space pointers are in use, and vice versa.
	/// </summary>
	public int? OldestUnreadLegacyMessageId { get; set; }

	public int? LatestUnreadLegacyMessageId { get; set; }

	/// <summary>
	/// Part 4d: the chat change position this <see cref="Count"/> ACCOUNTS FOR - exactly, in both
	/// directions. Every writer of this row runs under the chat's own counter row (taken by
	/// <c>LockChatAndAuthorizeAsync</c> or by the sequence allocator itself), so it records the chat's
	/// highest COMMITTED change position as it stands inside that transaction. Positions are handed out
	/// strictly serially under that lock, which makes both halves true: every change-stream commit at or
	/// below this position had already committed when the count was computed, and no commit above it
	/// had.
	///
	/// That exactness is the point. A device's local unread effect turns on one question - "does the
	/// count I am holding still include the message I read?" - and the answer is a comparison of two
	/// positions in this one space: the message's own <c>ChangeSequence</c> (its arrival) and its
	/// stint row's <c>SeenScopeSequence</c> (its exclusion). A freshness BOUND, in either direction,
	/// leaves an interval in which neither answer can be given; an exact marker leaves none.
	///
	/// A write that changes only the LEGACY half of the count updates it too, and legitimately: legacy
	/// messages have no change-stream position at all, so "accounts for every change-stream commit at or
	/// below this one" stays exactly true. Null means "stated by nobody" - a row written before this
	/// column existed - and a reader must treat that as unknown, never as zero.
	/// </summary>
	public long? AccountedThroughChangeSequence { get; set; }

	/// <summary>
	/// Version of this counter for which the marker was written. An older replica updates Version but
	/// does not know these columns, so its write invalidates provenance rather than preserving a stale
	/// non-null marker. Readers expose the marker only when this equals Version.
	/// </summary>
	public long? AccountedThroughUnreadVersion { get; set; }

	public virtual SyncMembershipEntity Membership { get; set; } = null!;
	public virtual SyncMessageEntity? OldestUnreadMessage { get; set; }
	public virtual SyncMessageEntity? LatestUnreadMessage { get; set; }
	public virtual MessageEntity? OldestUnreadLegacyMessage { get; set; }
	public virtual MessageEntity? LatestUnreadLegacyMessage { get; set; }
}
