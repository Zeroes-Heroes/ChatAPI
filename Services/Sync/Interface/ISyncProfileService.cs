using System.Security.Claims;
using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Interface;

/// <summary>
/// v1 member identities by account context, resolved through <see cref="Services.Contacts.Interface.IProfileVisibility"/>
/// from the caller's own point of view ("Неприятел се представя като unknown, без снимка, телефон и
/// лични данни"). Only people who hold, or held, a membership in a chat the caller holds or held one in
/// can be known; any other id answers Unknown, exactly like a stranger, so the answer is no oracle for
/// whether an id exists.
/// </summary>
public interface ISyncProfileService
{
	Task<SyncResult<ProfilePage>> ResolveAsync(ClaimsPrincipal caller, ProfileQuery query, CancellationToken ct = default);
}
