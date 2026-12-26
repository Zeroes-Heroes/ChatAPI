using System.Security.Claims;
using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Interface;

public interface IClockProbeService
{
    Task<SyncResult<ClockProbeResult>> ProbeAsync(ClaimsPrincipal caller, string connectionId,
        ClockProbeRequest request, CancellationToken ct = default);
}
