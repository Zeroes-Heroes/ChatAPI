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

/// <summary>A decision only: no Seen/unread mutation. Part 4 must persist the original client instant
/// alongside the first accepted Seen. Null original means the wire value was not a valid UTC instant.</summary>
public sealed record SeenTimestampDecision(DateTime SeenAtUtc, DateTime? ClientObservedAtUtc,
    SeenClockFallbackReason? FallbackReason)
{
    public bool UsesClientTime => FallbackReason is null;
}
