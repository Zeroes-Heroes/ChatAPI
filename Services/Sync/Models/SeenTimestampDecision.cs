namespace Services.Sync.Models;

public enum SeenClockFallbackReason
{
	InvalidObservation,
	OutsideMessageLifetime,
	MissingEvidence,
	UntrustedEvidence,
	UnreliableSample,
	InvalidSampleOrder,
	WrongConnection
}

public sealed record SeenTimestampDecision(DateTime SeenAtUtc, DateTime? ClientObservedAtUtc,
	SeenClockFallbackReason? FallbackReason)
{
	public bool UsesClientTime => FallbackReason is null;
}
