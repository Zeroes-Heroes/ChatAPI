namespace Services.Hubs.Models;

public class MessageReceiptBatch
{
	public int ChatId { get; set; }

	public MessageReceiptItem[] Receipts { get; set; } = [];
}

public class MessageReceiptItem
{
	public int MessageId { get; set; }

	public int Kind { get; set; }

	public DateTime? ClientObservedAtUtc { get; set; }

	public bool WasOffline { get; set; }
}

public class MessageReceiptBatchResult
{
	public int ChatId { get; set; }

	public MessageReceiptOutcomeItem[] Outcomes { get; set; } = [];
}

/// <summary>
/// What became of ONE reported receipt. <see cref="Disposition"/> mirrors the wire contract's
/// ReceiptDisposition (0 = Applied, 1 = AlreadyApplied, 2 = NotApplicable); NotApplicable is terminal
/// and is the only one whose <see cref="StateVersion"/> is null.
/// </summary>
public class MessageReceiptOutcomeItem
{
	public int MessageId { get; set; }

	public int Disposition { get; set; }

	public long? StateVersion { get; set; }
}
