using System.Security.Claims;
using Database.Entities;
using Database.Entities.Sync;
using Services.Membership.Models;
using Services.Statuses.Models;
using Services.Utilities;

namespace Services.Statuses.Interface;

public interface IMessageStatusService
{
	/// <summary>
	/// ONE authenticated v1 receipt about ONE message in the SEQUENCE space, singular on the wire
	/// (<c>sync-receipt</c> takes one <c>ReceiptRequest</c>, not a batch).
	///
	/// All three kinds are accepted. A <see cref="Sync.Contracts.ReceiptKind.Seen"/> request MUST carry its
	/// observation and any other kind must not, or the request is
	/// <see cref="Sync.Contracts.SyncErrorCode.InvalidRequest"/>. The observation is resolved through
	/// <see cref="Services.Sync.Interface.ISeenTimestampSelector"/> against this device's own committed
	/// clock probes, using the HUB's physical connection id (<paramref name="receiptConnectionId"/>), never
	/// a value from the request body; a refused or unprovable observation selects the server's receipt time
	/// and the client's original instant is persisted beside it either way.
	///
	/// The FIRST accepted Seen of a person fixes time, reason and acceptance order and decrements that
	/// stint's unread exactly once. A second device, a repeat, or a later stint copies that same fact - a
	/// late offline observation with an earlier clock reading never replaces it.
	///
	/// The scope's membership is the NAMED stint and is authorized against that stint's own message
	/// sequence grants, so a frozen archive is a legitimate scope (it updates private device progress
	/// only) and a rejoin's overlapping period is unambiguous. A permanently irrelevant receipt - no
	/// readable chat, no such stint of this account, no such message, or a message outside the named
	/// stint's grants - answers <see cref="Sync.Contracts.ReceiptDisposition.NotApplicable"/>, which is
	/// terminal. An authorization or infrastructure failure answers a
	/// <see cref="Sync.Contracts.SyncFailure"/> instead, so the device keeps the receipt queued.
	/// </summary>
	Task<Sync.Models.SyncResult<ReceiptAcceptance>> AcceptSyncReceiptAsync(
		ClaimsPrincipal caller, Sync.Contracts.ReceiptRequest request, CancellationToken ct = default, string? receiptConnectionId = null);

	Task<Result<ReceiptBatchResult>> AcceptReceiptsAsync(
		ClaimsPrincipal caller, int legacyChatId, IReadOnlyCollection<MessageReceipt> receipts, CancellationToken ct = default);

	/// <summary>After commit, keep only messages whose authors see live statuses in history.</summary>
	Task<IReadOnlyList<RecipientStatusMark>> FilterLiveMarksAsync(
		int legacyChatId, IReadOnlyList<RecipientStatusMark> marks, CancellationToken ct = default);

	/// <summary>
	/// The status half of accepting a new message, called INSIDE the sender's own write transaction
	/// (which already holds the chat row): it increments every eligible recipient's unread and marks the
	/// sender's own older incoming messages logically Seen with reason OwnSend. It opens no transaction,
	/// broadcasts nothing and leaves the message/key rows alone - the caller publishes the returned
	/// marks after its commit.
	/// </summary>
	/// <exception cref="InvalidOperationException">No explicit transaction is open on the shared DbContext.</exception>
	Task<NewMessageStatusEffects> RecordNewMessageAsync(
		ClaimsPrincipal sender, ChatAccess senderAccess, int legacyChatId, MessageEntity message, CancellationToken ct = default);

	Task<NewMessageStatusEffects> RecordNewSyncMessageAsync(
		ClaimsPrincipal sender, ChatAccess senderAccess, int legacyChatId, SyncMessageEntity message, CancellationToken ct = default);

	Task<IReadOnlyList<RecipientStatusMark>> MarkHistorySharedSeenAsync(
		string membershipId, string accountId, int legacyChatId, int targetLegacyUserId, DateTime atUtc,
		IReadOnlyCollection<int> legacyMessageIds, CancellationToken ct = default);

	/// <summary>
	/// The SEQUENCE-space half of <see cref="MarkHistorySharedSeenAsync"/>, and an independent one: a chat
	/// whose history is entirely v1 has no legacy ids at all, so this must not be chained behind the legacy
	/// pass. <paramref name="messageIds"/> are the exact ids the membership mutation already selected from
	/// the adder's own authorized windows - the added stint and its grants may still be tracked-only at
	/// this point, so they are deliberately not re-queried here.
	///
	/// Logical Seen with reason HistoryShared, no unread movement in either direction, and no public
	/// Received: sharing history is a rights decision, never proof that the added member holds anything.
	/// Called INSIDE the membership mutation's own transaction, under the chat row it already holds.
	/// </summary>
	/// <exception cref="InvalidOperationException">No explicit transaction is open on the shared DbContext.</exception>
	Task MarkSyncHistorySharedSeenAsync(string membershipId, string accountId, string chatId,
		DateTime atUtc, IReadOnlyCollection<string> messageIds, CancellationToken ct = default);

	/// <summary>
	/// This caller's unread count per chat, from the authoritative per-stint counter. A chat the server
	/// keeps no counter for - no active stint, or none that has ever been incremented - is simply ABSENT
	/// from the answer rather than present as 0, so a surface can tell "the server says zero" from "the
	/// server has nothing to say" and leave the client's own count alone (see
	/// <c>GetChatsResponse.UnreadCount</c>). A rejoin answers its NEW stint's counter, so the old
	/// archive's unread is structurally outside it.
	/// </summary>
	Task<IReadOnlyDictionary<int, long>> UnreadCountsAsync(
		ClaimsPrincipal caller, IReadOnlyCollection<int> legacyChatIds, CancellationToken ct = default);

	/// <summary>
	/// The status view of messages the caller may read: who has the right to each one (author excluded)
	/// and each of those people's logical state. <paramref name="legacyMessageIds"/> must already be
	/// authorized by the caller's own windows - this answers about them, it does not grant them.
	/// </summary>
	Task<IReadOnlyDictionary<int, MessageStatusView>> DescribeAsync(
		int legacyChatId, IReadOnlyCollection<int> legacyMessageIds, CancellationToken ct = default);
}
