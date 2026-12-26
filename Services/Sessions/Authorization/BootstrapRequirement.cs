using System.Security.Claims;
using Database.Context;
using Database.Entities.Sync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Services.Extensions;

namespace Services.Sessions.Authorization;

public sealed class BootstrapRequirement : IAuthorizationRequirement
{
	public static readonly BootstrapRequirement Instance = new();
	private BootstrapRequirement() { }
}

public sealed class SmsVerificationRequiredException() : Exception("SmsVerificationRequired");

public sealed record BootstrapCredential(int UserId, string DeviceId, Guid VerificationId)
{
	public const string RejectionHeader = "X-SMS-Verification-Required";

	public static BootstrapCredential From(ClaimsPrincipal caller) =>
		new(caller.Id(), caller.DeviceId(), Guid.Parse(caller.FindFirstValue(SessionClaimTypes.VerificationId)!));

	// The account lock serializes this recheck with revoke. Hold the verification through commit
	// as well, so a concurrent SMS cannot replace it between the check and the write.
	public async Task RequireCurrentAsync(AppDbContext db, string? registrationId, CancellationToken ct)
	{
		int? deviceId = await db.UserDevices.FromSqlInterpolated(
			$"""SELECT * FROM "UserDevices" WHERE "UserId" = {UserId} AND "DeviceId" = {DeviceId} AND "VerificationId" = {VerificationId} AND "IsVerified" FOR SHARE""")
			.AsNoTracking().Select(d => (int?)d.Id).SingleOrDefaultAsync(ct);
		if (deviceId is null)
			throw new SmsVerificationRequiredException();

		if (registrationId is not null)
		{
			SyncDeviceRegistrationEntity registration = await db.SyncDeviceRegistrations.SingleAsync(d => d.Id == registrationId, ct);
			if (registration.UserDeviceId is not null && registration.UserDeviceId != deviceId)
				throw new SessionNotTrustedException("Registration belongs to another verified device.");
			registration.UserDeviceId = deviceId;
		}
	}
}

public sealed class BootstrapAuthorizationHandler(AppDbContext db) : AuthorizationHandler<BootstrapRequirement>
{
	protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, BootstrapRequirement requirement)
	{
		if (context.User.FindFirstValue(SessionClaimTypes.TokenPurpose) != SessionClaimTypes.BootstrapPurpose)
			return;

		HttpContext? http = context.Resource as HttpContext;
		if (int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out int userId)
			&& context.User.FindFirstValue(CustomClaimTypes.DeviceId) is string deviceId
			&& Guid.TryParse(context.User.FindFirstValue(SessionClaimTypes.VerificationId), out Guid verificationId)
			&& await db.UserDevices.AnyAsync(d => d.UserId == userId && d.DeviceId == deviceId
				&& d.IsVerified && d.VerificationId == verificationId, http?.RequestAborted ?? default))
		{
			context.Succeed(requirement);
		}
		else if (http is not null)
		{
			http.Response.Headers[BootstrapCredential.RejectionHeader] = "true";
		}
	}
}
