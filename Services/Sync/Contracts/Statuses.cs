namespace Services.Sync.Contracts;

public sealed record ClockSample(
	string SampleId,
	string ServerReceivedAtUtc,
	string ServerSentAtUtc,
	string ClientSentAtUtc,
	string ClientReceivedAtUtc);

public sealed record SeenObservation(
	string ClientObservedAtUtc,
	bool WasOffline,
	ClockSample? BeforeDisconnect,
	ClockSample? AfterReconnect);

public sealed record ReceiptRequest(
	int ProtocolVersion,
	OperationIdentity Operation,
	MembershipScope Scope,
	string MessageId,
	ReceiptKind Kind,
	SeenObservation? Observation);

public sealed record ReceiptResult(
	OperationIdentity Operation,
	string MessageId,
	ReceiptDisposition Disposition,
	string? StateVersion,
	string ServerReceivedAtUtc,
	string? UnreadVersion = null);

public sealed record MessageDeviceState(
	string MessageId,
	DeviceContext Device,
	string Version,
	string? CiphertextStoredAtUtc,
	string? ReceivedAtUtc,
	string? ObservedSeenAtUtc);

public sealed record RecipientSeen(
	SeenReason Reason,
	string SeenAtUtc);

public sealed record ScopeSeenProvenance(
	string MembershipId,
	bool Seen,
	string? CommittedSequence,
	// Independent per-stint row version. The public fold's Version cannot order this statement.
	string? Version = null,
	// True only when this stint's actual transition granted shared history without counting it.
	// Null on historical Seen rows whose original transition provenance was not stored.
	bool? NeverCounted = null);

public sealed record MessageRecipientState(
	string MessageId,
	string RecipientAccountContextId,
	string Version,
	string? ReceivedAtUtc,
	RecipientSeen? Seen,
	ScopeSeenProvenance? ScopeSeen = null,
	// Only on the author's own scope: this recipient's earlier, superseded account contexts in the chat,
	// which the author's device stops counting as separate people.
	IReadOnlyList<string>? SupersededAccountContextIds = null);

public sealed record UnreadState(
	string ChatId,
	string AccountContextId,
	string MembershipId,
	string Version,
	string Count,
	string? OldestUnreadMessageId,
	string? LatestUnreadMessageId,
	string? LatestUnreadCreatedAtUtc,
	string? AccountedThroughSequence = null);

