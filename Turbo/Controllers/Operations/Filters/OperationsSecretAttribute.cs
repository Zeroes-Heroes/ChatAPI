using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Services.Rollout;

namespace Turbo.Controllers.Operations.Filters;

/// <summary>
/// Requires the configured <see cref="OperationsOptions.Secret"/> in <see cref="HeaderName"/>. With no
/// secret configured the endpoints do not exist (404). Both values are hashed first so the comparison
/// takes the same time whatever the supplied length.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class OperationsSecretAttribute : Attribute, IAuthorizationFilter
{
	public const string HeaderName = "X-Operations-Secret";

	public void OnAuthorization(AuthorizationFilterContext context)
	{
		string? secret = context.HttpContext.RequestServices.GetRequiredService<IOptions<OperationsOptions>>().Value.Secret;
		if (string.IsNullOrWhiteSpace(secret))
		{
			context.Result = new NotFoundResult();
			return;
		}

		string supplied = context.HttpContext.Request.Headers[HeaderName].ToString();
		if (!CryptographicOperations.FixedTimeEquals(
			SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
			SHA256.HashData(Encoding.UTF8.GetBytes(secret))))
		{
			context.Result = new UnauthorizedResult();
		}
	}
}
