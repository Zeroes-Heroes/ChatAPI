using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Interface;

/// <summary>Resolves persisted evidence for an already authenticated device. Does not authorize or
/// accept a receipt. The caller must hold its trust/rights transaction when using a decision to write.
/// Online proof must belong to receiptConnectionId; offline proof can outlive further reconnects.</summary>
public interface ISeenTimestampSelector
{
    Task<SeenTimestampDecision> SelectAsync(DeviceContext device, string? receiptConnectionId,
        DateTime messageCreatedAtUtc, DateTime serverReceivedAtUtc, SeenObservation? observation,
        CancellationToken ct = default);
}
