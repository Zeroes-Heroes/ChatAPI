using System.Security.Claims;
using System.Security.Cryptography;
using Database.Context;
using Database.Entities.Sync;
using Services.Crypto;
using Services.Sessions;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Models;

namespace Services.Sync.Service;

public sealed class ClockProbeService(AppDbContext db, ISessionTrustChecker trustChecker,
    TimeProvider timeProvider) : IClockProbeService
{
    public async Task<SyncResult<ClockProbeResult>> ProbeAsync(ClaimsPrincipal caller, string connectionId,
        ClockProbeRequest request, CancellationToken ct = default)
    {
        DateTime received = ClockTimestamp.Milliseconds(timeProvider.GetUtcNow().UtcDateTime);
        if (request is null)
            return SyncResult<ClockProbeResult>.Fail(SyncErrorCode.InvalidRequest);
        if (request.ProtocolVersion != SyncProtocol.Version)
            return SyncResult<ClockProbeResult>.Fail(SyncErrorCode.UnsupportedVersion);
        if (request.Device is null || string.IsNullOrEmpty(connectionId) || connectionId.Length > 256
            || !ClockTimestamp.TryParse(request.ClientSentAtUtc, out DateTime clientSent))
            return SyncResult<ClockProbeResult>.Fail(SyncErrorCode.InvalidRequest);

        SyncResult<ClockProbeResult>? result = null;
        TrustCheckResult trust = await TrustedMutation.RunAsync(db, trustChecker, caller, async () =>
        {
            SyncCallerIdentity? identity = await SyncCallerIdentity.ResolveAsync(db, caller, ct);
            if (identity is null)
            {
                result = SyncResult<ClockProbeResult>.Fail(SyncErrorCode.SessionExpired);
                return;
            }
            if (request.Device != identity.Device)
            {
                result = SyncResult<ClockProbeResult>.Fail(SyncErrorCode.InvalidRequest);
                return;
            }

            DateTime sent = ClockTimestamp.Milliseconds(timeProvider.GetUtcNow().UtcDateTime);
            // A server clock step cannot mint evidence with reversed server time.
            if (sent < received)
            {
                result = SyncResult<ClockProbeResult>.Fail(SyncErrorCode.Unavailable);
                return;
            }
            string id = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
            db.SyncClockSamples.Add(new SyncClockSampleEntity(id, identity.AccountContextId,
                identity.DeviceRegistrationId, identity.LocalInstanceId, connectionId, clientSent, received, sent));
            await db.SaveChangesAsync(ct);
            result = SyncResult<ClockProbeResult>.Ok(new ClockProbeResult(identity.Device, id,
                RfcTimestamp.Format(clientSent), RfcTimestamp.Format(received), RfcTimestamp.Format(sent)));
        }, ct);

        // TrustedMutation commits before returning. Commit/transport latency widens the client's
        // conservative offset interval; it never makes an uncertain sample appear more precise.
        return !trust.IsTrusted
            ? SyncResult<ClockProbeResult>.Fail(SyncErrorCode.SessionExpired)
            : result ?? SyncResult<ClockProbeResult>.Fail(SyncErrorCode.Unavailable);
    }
}
