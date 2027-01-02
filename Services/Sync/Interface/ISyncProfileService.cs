using System.Security.Claims;
using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Interface;

public interface ISyncProfileService
{
	Task<SyncResult<ProfilePage>> ResolveAsync(ClaimsPrincipal caller, ProfileQuery query, CancellationToken ct = default);
}
