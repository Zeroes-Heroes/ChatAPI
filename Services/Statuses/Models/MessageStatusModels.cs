using Services.Sync.Contracts;

namespace Services.Statuses.Models;

public sealed record MessageReceipt(int LegacyMessageId, ReceiptKind Kind, ReportedObservation? Observation = null);

public sealed record ReportedObservation(DateTime ClientObservedAtUtc, bool WasOffline);

/// <summary>The outcome of ONE receipt. <paramref name="StateVersion"/> is null exactly for <see cref="ReceiptDisposition.NotApplicable"/>, per the pinned contract.</summary>
public sealed record MessageReceiptOutcome(int LegacyMessageId, ReceiptDisposition Disposition, long? StateVersion);

/// <summary>
/// What accepting ONE v1 receipt committed: the wire answer, and whether it queued an outbox row. The
/// flag exists for the same reason <c>AcceptanceOutcome.OutboxId</c> does - the hub wakes this replica's
/// publisher after the commit instead of letting the status change wait for the next poll. It is latency
/// only: the committed row is what makes the change deliverable, from any replica, after any crash.
/// </summary>
public sealed record ReceiptAcceptance(ReceiptResult Result, bool QueuedForDelivery);

/// <summary>What one batch of receipts did, plus the public marks to publish AFTER the commit.</summary>
public sealed record ReceiptBatchResult(
	int ChatId,
	IReadOnlyList<MessageReceiptOutcome> Outcomes,
	IReadOnlyList<RecipientStatusMark> Marks);

public sealed record RecipientStatusMark(
	int AuthorLegacyUserId,
	int RecipientLegacyUserId,
	bool IsSeen,
	DateTime AtUtc,
	IReadOnlyList<int> LegacyMessageIds);

public sealed record NewMessageStatusEffects(
	int RecipientCount,
	IReadOnlyList<RecipientStatusMark> OwnSendSeen,
	IReadOnlyList<string> UnreadMembershipIds,
	IReadOnlyList<string> OwnSendSyncMessageIds)
{
	public NewMessageStatusEffects(int recipientCount, IReadOnlyList<RecipientStatusMark> ownSendSeen)
		: this(recipientCount, ownSendSeen, [], []) { }

	public static readonly NewMessageStatusEffects None = new(0, []);
}

/// <summary>One person's logical status for one message, as it is shown to the author and counted in the proportions.</summary>
public sealed record RecipientStatus(
	int RecipientLegacyUserId,
	DateTime? ReceivedAtUtc,
	DateTime? SeenAtUtc,
	SeenReason? SeenReason);

public sealed record MessageStatusView(
	int LegacyMessageId,
	int RecipientCount,
	IReadOnlyList<RecipientStatus> Recipients)
{
	public int ReceivedCount => Recipients.Count(r => r.ReceivedAtUtc is not null || r.SeenAtUtc is not null);

	public int SeenCount => Recipients.Count(r => r.SeenAtUtc is not null);
}
