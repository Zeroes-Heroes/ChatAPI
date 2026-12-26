using Database.Entities.Sync;
using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Service;

/// <summary>
/// Pure decision over server-authenticated evidence. A missing/unreliable proof changes the selected
/// time, never whether a future Seen receipt is applicable. It does not mutate any status.
///
/// The rules, in the order they are applied:
/// <list type="number">
/// <item>an observation that is not a canonical UTC instant is not an observation at all - server receipt
/// time, and no original is preserved because none was parsed;</item>
/// <item>every later refusal still returns the parsed original separately, so part 4 can persist what the
/// device claimed next to the time the server actually selected;</item>
/// <item>the observation must lie inside the message's own lifetime (created .. server receipt). Out of
/// range is REPLACED by server receipt time, never clamped: clamping would invent an instant nobody
/// observed and make a message read "instantly" to its author;</item>
/// <item>each cited sample must exist, belong to this exact (account, registration, local instance), echo
/// the three server-held instants unchanged, and have a conservative offset interval whose BOTH endpoints
/// lie within <see cref="SyncProtocol.MaxClockSkewMs"/>;</item>
/// <item>online: the one sample must come from the receipt's own physical connection, and the observation
/// must be after that sample. An <c>AfterReconnect</c> supplied alongside is simply unused - there is no
/// reconnect to bracket;</item>
/// <item>offline: two samples, two DIFFERENT physical connections, bracketing the observation in the
/// client's own clock and ordered on the server timeline. The later sample's connection is deliberately
/// NOT required to be today's: a legitimate old offline observation may be delivered after several
/// further reconnects, and age alone never invalidates it.</item>
/// </list>
///
/// Stated explicitly because it is a judgement call, not an oversight: when the stored server instants
/// are out of order relative to each other or to the receipt (a "raw chronological reversal"), the
/// episode falls back to server receipt time EVEN IF both samples pass the 60 s skew test individually.
/// Each endpoint being plausible on its own says nothing about an interval that runs backwards, and a
/// device whose wall clock moved mid-episode is exactly the case this part cannot otherwise detect.
/// </summary>
public static class SeenClockPolicy
{
    public static SeenTimestampDecision Select(DeviceContext device, string? receiptConnectionId,
        DateTime messageCreatedAtUtc, DateTime serverReceivedAtUtc, SeenObservation? observation,
        IReadOnlyDictionary<string, SyncClockSampleEntity> evidence)
    {
        if (observation is null || !ClockTimestamp.TryParse(observation.ClientObservedAtUtc, out DateTime observed))
            return new(serverReceivedAtUtc, null, SeenClockFallbackReason.InvalidObservation);

        SeenTimestampDecision Fallback(SeenClockFallbackReason reason) => new(serverReceivedAtUtc, observed, reason);
        if (observed < messageCreatedAtUtc || observed > serverReceivedAtUtc)
            return Fallback(SeenClockFallbackReason.OutsideMessageLifetime);

        SeenClockFallbackReason? failure = Verify(device, observation.BeforeDisconnect, evidence, out Verified? before);
        if (failure is not null) return Fallback(failure.Value);
        // A sample received after the observation cannot establish the clock before it. A wall-clock
        // correction that reverses this ordering makes the episode ambiguous, even if both offsets
        // happen to be in range; conservatively select server time in that case.
        if (before!.ClientReceived > observed || before.Row.ServerSentAtUtc > serverReceivedAtUtc)
            return Fallback(SeenClockFallbackReason.InvalidSampleOrder);

        if (!observation.WasOffline)
        {
            // BeforeDisconnect is the pinned wire slot for the current probe even while online.
            if (string.IsNullOrEmpty(receiptConnectionId)
                || !string.Equals(before.Row.ConnectionId, receiptConnectionId, StringComparison.Ordinal))
                return Fallback(SeenClockFallbackReason.WrongConnection);
            return new(observed, observed, null);
        }

        failure = Verify(device, observation.AfterReconnect, evidence, out Verified? after);
        if (failure is not null) return Fallback(failure.Value);
        if (before.Row.Id == after!.Row.Id
            || string.Equals(before.Row.ConnectionId, after.Row.ConnectionId, StringComparison.Ordinal))
            return Fallback(SeenClockFallbackReason.WrongConnection);
        if (observed > after.Row.ClientSentAtUtc
            || before.Row.ServerSentAtUtc > after.Row.ServerReceivedAtUtc
            || after.Row.ServerSentAtUtc > serverReceivedAtUtc)
            return Fallback(SeenClockFallbackReason.InvalidSampleOrder);

        // No age limit and no equality to today's connection: a valid old offline observation may be
        // delivered after several more reconnects, without changing its original before/after proof.
        return new(observed, observed, null);
    }

    private sealed record Verified(SyncClockSampleEntity Row, DateTime ClientReceived);

    private static SeenClockFallbackReason? Verify(DeviceContext device, ClockSample? sample,
        IReadOnlyDictionary<string, SyncClockSampleEntity> evidence, out Verified? verified)
    {
        verified = null;
        if (sample is null) return SeenClockFallbackReason.MissingEvidence;
        if (sample.SampleId is null || !evidence.TryGetValue(sample.SampleId, out SyncClockSampleEntity? row)
            || row.AccountId != device.AccountContextId || row.DeviceRegistrationId != device.DeviceRegistrationId
            || row.LocalInstanceId != device.LocalInstanceId
            || !ClockTimestamp.TryParse(sample.ClientSentAtUtc, out DateTime clientSent)
            || !ClockTimestamp.TryParse(sample.ServerReceivedAtUtc, out DateTime serverReceived)
            || !ClockTimestamp.TryParse(sample.ServerSentAtUtc, out DateTime serverSent)
            || !ClockTimestamp.TryParse(sample.ClientReceivedAtUtc, out DateTime clientReceived)
            || clientSent != row.ClientSentAtUtc || serverReceived != row.ServerReceivedAtUtc
            || serverSent != row.ServerSentAtUtc)
            return SeenClockFallbackReason.UntrustedEvidence;

        if (serverSent < serverReceived || clientReceived < clientSent
            || serverSent - serverReceived > clientReceived - clientSent)
            return SeenClockFallbackReason.UnreliableSample;

        // With nonnegative network delays, actual server-minus-client offset is in [lower, upper].
        // Require the WHOLE interval inside the inclusive bound. A midpoint alone could declare an
        // uncertain sample at the boundary reliable. Commit latency is included in the client RTT.
        TimeSpan lower = serverSent - clientReceived;
        TimeSpan upper = serverReceived - clientSent;
        TimeSpan bound = TimeSpan.FromMilliseconds(SyncProtocol.MaxClockSkewMs);
        if (lower > upper || lower < -bound || upper > bound)
            return SeenClockFallbackReason.UnreliableSample;

        verified = new(row, clientReceived);
        return null;
    }
}
