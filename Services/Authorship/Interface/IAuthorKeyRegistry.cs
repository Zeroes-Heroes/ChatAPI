using System.Security.Claims;
using Services.Authorship.Models;
using Services.Sync.Contracts;
using Services.Utilities;

namespace Services.Authorship.Interface;

public interface IAuthorKeyRegistry
{
	/// <summary>
	/// Binds <paramref name="spki"/> to <paramref name="reference"/>, or confirms the existing identical
	/// binding. Runs inside its own <see cref="Services.Sessions.Service.TrustedMutation"/>, so a device
	/// revoked while the call is in flight cannot publish an author context.
	/// </summary>
	Task<Result<AuthorKeyRegistration>> RegisterAsync(ClaimsPrincipal caller, AuthorKeyReference reference, byte[] spki, CancellationToken ct = default);

	/// <summary>
	/// The DER SubjectPublicKeyInfo bound to this exact reference, or null when nothing is bound. Takes
	/// no authorization decision of its own: the caller has already decided whose package this is
	/// supposed to be, and a reference that does not resolve must fail the package, never fall back to
	/// anything the package itself supplied.
	/// </summary>
	Task<byte[]?> FindSpkiAsync(AuthorKeyReference reference, CancellationToken ct = default);
}
