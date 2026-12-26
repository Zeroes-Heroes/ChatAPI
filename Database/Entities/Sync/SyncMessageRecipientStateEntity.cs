using Database.Enums.Sync;

namespace Database.Entities.Sync;

/// <summary>
/// Logical per-person status for one message (received/seen + reason), excluding the sender.
/// Keyed by the recipient's MembershipId rather than a bare account id: composite FKs below pin
/// this row's chat to both the message's chat and the membership's chat, and pin the membership to
/// the stated account, so no cross-chat or cross-account association can be stored.
/// </summary>
public class SyncMessageRecipientStateEntity
{
	public SyncMessageRecipientStateEntity(string messageId, string chatId, string membershipId, string accountId, long version)
	{
		MessageId = messageId;
		ChatId = chatId;
		MembershipId = membershipId;
		AccountId = accountId;
		Version = version;
	}

	private SyncMessageRecipientStateEntity() { }

	public string MessageId { get; set; } = null!;

	/// <summary>Denormalized from Message/Membership for the composite FKs.</summary>
	public string ChatId { get; set; } = null!;

	public string MembershipId { get; set; } = null!;

	/// <summary>Denormalized from Membership for the composite FK and for query convenience.</summary>
	public string AccountId { get; set; } = null!;

	public long Version { get; set; }

	public DateTime? ReceivedAtUtc { get; set; }

	public DateTime? SeenAtUtc { get; set; }

	public SyncSeenReason? SeenReason { get; set; }

	/// <summary>Commit order of the first public Seen, independent of the reported clock. Zero denotes pre-Seen-receipt marks.</summary>
	public long? SeenAcceptedSequence { get; set; }

	/// <summary>
	/// Part 4d: the chat change position allocated by the transaction that wrote THIS ROW's own Seen -
	/// the stint's actual exclusion transition, as opposed to <see cref="SeenAcceptedSequence"/>, which is
	/// the person-wide CANONICAL first mark and is deliberately COPIED forward onto later stints'
	/// rows (see <c>ApplyFirstSyncSeenAsync</c>).
	///
	/// The two answer different questions and only this one answers "from which committed position
	/// onwards has this stint's unread counter stopped counting the message": a copied canonical marker
	/// belongs to a transaction that never touched this stint at all, and is always LOWER than the
	/// transition, so using it would retire a reader's local effect before the authoritative count
	/// actually dropped.
	///
	/// Null for rows written before this column existed (an honest "cannot be proved"; it is never read
	/// as "not seen"), and null whenever <see cref="SeenAtUtc"/> is. Nothing orders, decides or displays
	/// by it - the canonical first-Seen rule, its instant, its reason and its order are untouched.
	/// </summary>
	public long? SeenScopeSequence { get; set; }

	/// <summary>
	/// Whether this stint's actual first transition was HistoryShared, which grants old history without
	/// ever adding it to this stint's unread set. Unlike canonical SeenReason, this is never copied from
	/// an older stint. Null preserves uncertainty for historical rows written without this provenance.
	/// </summary>
	public bool? SeenScopeNeverCounted { get; set; }

	/// <summary>Original client observation of the first public Seen; null for logical marks.</summary>
	public DateTime? SeenClientReportedAtUtc { get; set; }

	public virtual SyncMessageEntity Message { get; set; } = null!;
	public virtual SyncMembershipEntity Membership { get; set; } = null!;
}
