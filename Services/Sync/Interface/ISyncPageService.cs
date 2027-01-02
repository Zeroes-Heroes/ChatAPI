using System.Security.Claims;
using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Interface;

public interface ISyncPageService
{
	Task<SyncResult<SyncPage>> ReadCatalogAsync(ClaimsPrincipal caller, SyncPageRequest request, CancellationToken ct = default);

	Task<SyncResult<SyncPage>> ReadHistoryAsync(ClaimsPrincipal caller, SyncPageRequest request, CancellationToken ct = default);

	Task<SyncResult<SyncPage>> ReadDeltaAsync(ClaimsPrincipal caller, SyncPageRequest request, CancellationToken ct = default);
}
