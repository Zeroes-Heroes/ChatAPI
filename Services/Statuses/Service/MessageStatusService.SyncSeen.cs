using Database.Entities.Sync;
using Database.Enums.Sync;
using Database.Sequencing;
using Microsoft.EntityFrameworkCore;
using Services.Delivery;

namespace Services.Statuses.Service;

public sealed partial class MessageStatusService
{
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
		state.SeenScopeSequence = acceptedSequence;
		state.SeenScopeNeverCounted = reason == SyncSeenReason.HistoryShared;
	}

	public async Task MarkSyncHistorySharedSeenAsync(string membershipId, string accountId, string chatId,
		DateTime atUtc, IReadOnlyCollection<string> messageIds, CancellationToken ct = default)
	{
		RequireTransaction(nameof(MarkSyncHistorySharedSeenAsync));

		if (messageIds.Count == 0)
		{
			return;
		}

		// A member is never its own recipient, not even for history it was just given.
		List<string> messages = await db.SyncMessages.AsNoTracking()
			.Where(m => m.ChatId == chatId && messageIds.Contains(m.Id) && m.SenderAccountId != accountId)
			.OrderBy(m => m.MessageSequence)
			.Select(m => m.Id)
			.ToListAsync(ct);

		List<SyncMessageRecipientStateEntity> unmarked = [];
		foreach (string messageId in messages)
		{
			SyncMessageRecipientStateEntity state = await SyncRecipientStateAsync(
				membershipId, accountId, chatId, messageId, ct);
			// A mark already there is a repeated share over the same period.
			if (state.SeenAtUtc is null)
			{
				unmarked.Add(state);
			}
		}

		for (int i = 0; i < unmarked.Count; i++)
		{
			SyncMessageRecipientStateEntity state = unmarked[i];

			// Allocated under the chat row this mutation already holds, so every logical writer orders
			// against the others by commit position rather than by reported clock.
			long sequence = await SyncSequenceAllocator.AllocateChangeSequenceAsync(db, chatId, ct);
			await ApplyFirstSyncSeenAsync(state, atUtc, SyncSeenReason.HistoryShared, sequence, originalAt: null, ct);
			state.Version++;

			// The row is new even when the fact it carries was copied from an older stint, so the other
			// members' permitted status views owe one journal position for it - at the sequence allocated
			// above, never a second one.
			await AppendStatusChangeAsync(chatId, state.MessageId, SyncChangeKind.RecipientState, accountId, atUtc, ct, sequence,
				live: LiveStatusRun.IsLive(i, unmarked.Count));
		}
	}
}
