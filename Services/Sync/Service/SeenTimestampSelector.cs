using Database.Context;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Crypto;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Models;

namespace Services.Sync.Service;

/// <summary>At most two indexed sample reads, scoped to the authenticated device. Infrastructure
/// failures propagate; they are not silently reinterpreted as missing evidence or a terminal receipt.</summary>
public sealed class SeenTimestampSelector(AppDbContext db) : ISeenTimestampSelector
{
    public async Task<SeenTimestampDecision> SelectAsync(DeviceContext device, string? receiptConnectionId,
        DateTime messageCreatedAtUtc, DateTime serverReceivedAtUtc, SeenObservation? observation,
        CancellationToken ct = default)
    {
        string[] ids = new[] { observation?.BeforeDisconnect?.SampleId, observation?.AfterReconnect?.SampleId }
            .Where(IsSampleId).Select(id => id!).Distinct(StringComparer.Ordinal).ToArray();
        Dictionary<string, SyncClockSampleEntity> evidence = ids.Length == 0
            ? new(StringComparer.Ordinal)
            : await db.SyncClockSamples.AsNoTracking()
                .Where(s => ids.Contains(s.Id) && s.AccountId == device.AccountContextId
                    && s.DeviceRegistrationId == device.DeviceRegistrationId && s.LocalInstanceId == device.LocalInstanceId)
                .ToDictionaryAsync(s => s.Id, StringComparer.Ordinal, ct);
        return SeenClockPolicy.Select(device, receiptConnectionId, messageCreatedAtUtc, serverReceivedAtUtc, observation, evidence);
    }

    private static bool IsSampleId(string? id) => id is { Length: 43 }
        && Base64Url.TryDecode(id, out byte[] bytes) && bytes.Length == 32;
}
