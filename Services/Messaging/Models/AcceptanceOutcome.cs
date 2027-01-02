using Services.Statuses.Models;
using Services.Sync.Contracts;

namespace Services.Messaging.Models;

public sealed record AcceptanceOutcome(
	OperationResult Result,
	IReadOnlyList<RecipientStatusMark> OwnSendSeen,
	long? OutboxId,
	bool SessionUntrusted)
{
	public static AcceptanceOutcome Of(OperationResult result) => new(result, [], null, SessionUntrusted: false);

	public static AcceptanceOutcome Untrusted(OperationResult result) => new(result, [], null, SessionUntrusted: true);
}
