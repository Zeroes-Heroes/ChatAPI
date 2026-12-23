using Database.Entities.Sync;
using Database.Enums.Sync;
using Database.Sequencing;
using Microsoft.EntityFrameworkCore;
using Services.Delivery;

namespace Services.Statuses.Service;

public sealed partial class MessageStatusService
{
	/// <summary>
	/// Copies - or, for a genuinely first mark, establishes - the ONE public Seen fact of a person for a
	/// message onto the row of the stint being written.
	///
	/// The chat lock orders every logical writer, so "first" is a commit order, not a clock comparison:
	/// <see cref="SyncMessageRecipientStateEntity.SeenAcceptedSequence"/> is a real chat change sequence
	/// allocated under that lock. A later stint (or a later device) therefore COPIES the person's first
	/// committed mark - its instant, its reason, its acceptance position and its original client instant -
	/// rather than competing with it by reported time. That is what makes an offline observation that is
	/// delivered late, with an EARLIER clock reading, unable to replace a public time somebody is already
	/// being shown.
	///
	/// The migration assigns sequence zero to logical marks written before acceptance order existed; their
	/// existing deterministic timestamp/reason tie-break remains the order among themselves, and zero sorts
	/// them ahead of everything accepted afterwards, which is what they are. No new FIRST mark may use
	/// zero: the allocator never hands it out (a counter starts at
	/// <see cref="SyncSequenceConventions.FirstSequence"/>), the guard below refuses it outright, and the
	/// table's CHECK constraint refuses a Seen without a non-negative acceptance marker. Copying a migrated
	/// zero forward onto a later stint's row is the one legitimate way one is ever written again - it is
	/// the same canonical fact, not a new acceptance.
	///
	/// Nothing here writes <see cref="SyncMessageRecipientStateEntity.ReceivedAtUtc"/>: in the sequence
	/// space a LOGICAL Seen (HistoryShared, OwnSend) is not evidence that any device of that person ever
	/// held the message, and "Received изисква устойчив запис, ключ и успешна криптографска проверка"
	/// (plan/10). Only a real Received receipt, or an OBSERVED Seen - which does come from a device that
	/// holds the copy - sets it.
	/// </summary>
	private async Task ApplyFirstSyncSeenAsync(SyncMessageRecipientStateEntity state, DateTime selectedAt,
		SyncSeenReason reason, long acceptedSequence, DateTime? originalAt, CancellationToken ct)
	{
		if (state.SeenAtUtc is not null)
		{
			// The first accepted transition owns this row for good; a repeat is a no-op, never a revision.
			return;
		}

		// Every row this person holds for this message, across all of their stints - the change tracker
		// included, because a mark this same operation made a moment ago (a share marking several
		// messages, a send marking several older ones) is not in the database yet.
		List<SyncMessageRecipientStateEntity> stored = await db.SyncMessageRecipientStates
			.Where(s => s.MessageId == state.MessageId && s.AccountId == state.AccountId && s.SeenAtUtc != null)
			.ToListAsync(ct);

		SyncMessageRecipientStateEntity? first = stored
			.Concat(db.SyncMessageRecipientStates.Local
				.Where(s => s.MessageId == state.MessageId && s.AccountId == state.AccountId && s.SeenAtUtc != null))
			// A Seen instant without its reason is not a usable mark - the pair always travels together.
			.Where(s => s.SeenReason != null)
			// One row per stint: a tracked row is also in the list read above.
			.DistinctBy(s => s.MembershipId)
			.OrderBy(s => s.SeenAcceptedSequence ?? 0)
			// The historical tie-break, which is all the migrated zeros have between themselves. The
			// membership id makes the order total, so the answer cannot depend on how the rows were read.
			.ThenBy(s => s.SeenAtUtc)
			.ThenBy(s => s.SeenReason)
			.ThenBy(s => s.MembershipId, StringComparer.Ordinal)
			.FirstOrDefault();

		if (first is null && acceptedSequence < SyncSequenceConventions.FirstSequence)
		{
			// A genuinely first mark must carry a real acceptance position. Zero means "accepted before
			// acceptance order was recorded", which nothing written today can honestly claim - and it would
			// outrank every mark accepted since.
			throw new ArgumentOutOfRangeException(
				nameof(acceptedSequence), acceptedSequence,
				$"A first public Seen must carry an allocated chat change sequence (>= {SyncSequenceConventions.FirstSequence}).");
		}

		state.SeenAtUtc = first?.SeenAtUtc ?? selectedAt;
		state.SeenReason = first?.SeenReason ?? reason;
		state.SeenAcceptedSequence = first is null ? acceptedSequence : first.SeenAcceptedSequence ?? 0;
		state.SeenClientReportedAtUtc = first is null ? originalAt : first.SeenClientReportedAtUtc;
		// Part 4d, and deliberately NOT copied: this is THIS row's own transition, the position allocated
		// by the transaction that is writing it right now. The canonical fields above are one fact about a
		// PERSON and travel from stint to stint; this one is a fact about this STINT's row, and it is the
		// only thing that says from which committed position onwards this stint's counter stopped counting
		// the message. Every caller passes a position its own transaction allocated under the chat lock
		// (the receipt's fresh sequence, the share's fresh sequence, the send's own ChangeSequence), so a
		// counter value that accounts for that position necessarily already excludes this message.
		state.SeenScopeSequence = acceptedSequence;
		state.SeenScopeNeverCounted = reason == SyncSeenReason.HistoryShared;
	}

	/// <summary>
	/// The sequence-space half of "Споделените стари съобщения се маркират логически Seen за новия
	/// участник, без unread и известия за ново входящо".
	///
	/// <paramref name="messageIds"/> are the EXACT v1 ids the membership mutation already selected from the
	/// adder's own authorized windows. They are not re-derived here, and the new stint's own grants are
	/// deliberately not queried: at this point in the mutation the stint and its grants may still be
	/// tracked-only, so a database query would answer about a membership that does not exist yet and share
	/// nothing. This method therefore runs independently of its legacy twin - a chat whose history is
	/// entirely v1 has no legacy ids at all, and the legacy pass returns early for it.
	///
	/// No unread movement in either direction (the new stint's counter starts at zero), and no public
	/// Received: a share is a rights decision, never proof that the added member's devices hold anything.
	/// </summary>
	public async Task MarkSyncHistorySharedSeenAsync(string membershipId, string accountId, string chatId,
		DateTime atUtc, IReadOnlyCollection<string> messageIds, CancellationToken ct = default)
	{
		RequireTransaction(nameof(MarkSyncHistorySharedSeenAsync));

		if (messageIds.Count == 0)
		{
			return;
		}

		// A member is never its own recipient, not even for history it was just given.
		List<SyncMessageEntity> messages = await db.SyncMessages.AsNoTracking()
			.Where(m => m.ChatId == chatId && messageIds.Contains(m.Id) && m.SenderAccountId != accountId)
			.OrderBy(m => m.MessageSequence)
			.ToListAsync(ct);

		List<(SyncMessageEntity Message, SyncMessageRecipientStateEntity State)> unmarked = [];
		foreach (SyncMessageEntity message in messages)
		{
			SyncMessageRecipientStateEntity state = await SyncRecipientStateAsync(
				membershipId, accountId, chatId, message.Id, ct);
			// A mark already there is a repeated share over the same period.
			if (state.SeenAtUtc is null)
			{
				unmarked.Add((message, state));
			}
		}

		for (int i = 0; i < unmarked.Count; i++)
		{
			(SyncMessageEntity message, SyncMessageRecipientStateEntity state) = unmarked[i];

			// Allocated under the chat row this mutation already holds, so every logical writer orders
			// against the others by commit position rather than by reported clock.
			long sequence = await SyncSequenceAllocator.AllocateChangeSequenceAsync(db, chatId, ct);
			await ApplyFirstSyncSeenAsync(state, atUtc, SyncSeenReason.HistoryShared, sequence, originalAt: null, ct);
			state.Version++;

			// The row is new even when the fact it carries was copied from an older stint, so the other
			// members' permitted status views owe one journal position for it - at the sequence allocated
			// above, never a second one.
			await AppendStatusChangeAsync(message, SyncChangeKind.RecipientState, accountId, atUtc, ct, sequence,
				live: LiveStatusRun.IsLive(i, unmarked.Count));
		}
	}
}
