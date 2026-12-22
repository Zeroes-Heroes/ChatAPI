using System.Net;
using System.Security.Claims;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums;
using Microsoft.EntityFrameworkCore;
using Services.DeviceNotificationConfig.Interface;
using Services.DeviceNotificationConfig.Models;
using Services.Membership;
using Services.Sessions;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Utilities;

namespace Services.DeviceNotificationConfig.Service
{
	/// <inheritdoc/>
	public class DeviceNotificationConfigService(AppDbContext db, ISessionTrustChecker trustChecker, TimeProvider timeProvider) : IDeviceNotificationConfig
	{
		private const int MaxTokenLength = 512;

		public async Task<Result> SubscribeDeviceForNotification(ClaimsPrincipal caller, DeviceNotificationDTO deviceData, CancellationToken ct = default)
		{
			if (string.IsNullOrWhiteSpace(deviceData?.Token) || deviceData.Token.Length > MaxTokenLength)
			{
				return Result.Failure("A device token is required.");
			}

			if (!Enum.TryParse(deviceData.OS, true, out OperatingSystemType platform) || !Enum.IsDefined(platform))
			{
				return Result.Failure($"This operating system {deviceData.OS} is not supported");
			}

			if (DeviceRegistrationOf(caller) is not string deviceRegistrationId)
			{
				return Untrusted();
			}

			DateTime now = timeProvider.GetUtcNow().UtcDateTime;
			TrustCheckResult trust = await TrustedMutation.RunAsync(db, trustChecker, caller, async () =>
			{
				await SyncChatIdentity.LockKeyAsync(db, $"push-token:{deviceData.Token}", ct);

				// Ended in its own statement first: the active-token unique index is checked per statement, and
				// EF would order these updates and the caller's re-pointed binding by key, not by that index.
				await db.SyncPushRegistrations
					.Where(r => r.Token == deviceData.Token && r.EndedAtUtc == null && r.DeviceRegistrationId != deviceRegistrationId)
					.ExecuteUpdateAsync(u => u
						.SetProperty(r => r.EndedAtUtc, now)
						.SetProperty(r => r.UpdatedAtUtc, now), ct);

				SyncPushRegistrationEntity? binding = await db.SyncPushRegistrations
					.FirstOrDefaultAsync(r => r.DeviceRegistrationId == deviceRegistrationId, ct);
				if (binding is null)
				{
					db.SyncPushRegistrations.Add(new SyncPushRegistrationEntity(deviceRegistrationId, platform, deviceData.Token, now));
				}
				else
				{
					binding.Platform = platform;
					binding.Token = deviceData.Token;
					binding.EndedAtUtc = null;
					binding.UpdatedAtUtc = now;
				}

				await db.SaveChangesAsync(ct);
			}, ct);

			return trust.IsTrusted ? Result.Success() : Untrusted();
		}

		public async Task<Result> ChangeDeviceNotificationStatus(ClaimsPrincipal caller, ChangeStatusRequest request, CancellationToken ct = default)
		{
			if (DeviceRegistrationOf(caller) is not string deviceRegistrationId)
			{
				return Untrusted();
			}

			bool found = false;
			TrustCheckResult trust = await TrustedMutation.RunAsync(db, trustChecker, caller, async () =>
			{
				SyncPushRegistrationEntity? binding = await db.SyncPushRegistrations
					.FirstOrDefaultAsync(r => r.DeviceRegistrationId == deviceRegistrationId && r.EndedAtUtc == null, ct);
				if (binding is null)
				{
					return;
				}

				found = true;
				if (binding.NotificationsEnabled != request.IsNotificationEnabled)
				{
					binding.NotificationsEnabled = request.IsNotificationEnabled;
					binding.UpdatedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
					await db.SaveChangesAsync(ct);
				}
			}, ct);

			if (!trust.IsTrusted)
			{
				return Untrusted();
			}

			return found ? Result.Success() : Result.Failure("Notification data not found", HttpStatusCode.NotFound);
		}

		public async Task<Result<DeviceNotificationResponseDeviceData>> GetDeviceDataForNotification(ClaimsPrincipal caller, CancellationToken ct = default)
		{
			if (DeviceRegistrationOf(caller) is not string deviceRegistrationId)
			{
				return Result<DeviceNotificationResponseDeviceData>.Failure("Session is not currently trusted.", HttpStatusCode.Unauthorized);
			}

			bool? enabled = await db.SyncPushRegistrations.AsNoTracking()
				.Where(r => r.DeviceRegistrationId == deviceRegistrationId && r.EndedAtUtc == null)
				.Select(r => (bool?)r.NotificationsEnabled)
				.FirstOrDefaultAsync(ct);

			return enabled is bool value
				? Result<DeviceNotificationResponseDeviceData>.Success(new DeviceNotificationResponseDeviceData(value))
				: Result<DeviceNotificationResponseDeviceData>.Failure("Notification data not found", HttpStatusCode.NotFound);
		}

		public async Task<Result> UnsubscribeDeviceFromNotification(ClaimsPrincipal caller, CancellationToken ct = default)
		{
			if (DeviceRegistrationOf(caller) is not string deviceRegistrationId)
			{
				return Untrusted();
			}

			DateTime now = timeProvider.GetUtcNow().UtcDateTime;
			TrustCheckResult trust = await TrustedMutation.RunAsync(db, trustChecker, caller, async () =>
			{
				SyncPushRegistrationEntity? binding = await db.SyncPushRegistrations
					.FirstOrDefaultAsync(r => r.DeviceRegistrationId == deviceRegistrationId && r.EndedAtUtc == null, ct);
				if (binding is not null)
				{
					binding.EndedAtUtc = now;
					binding.UpdatedAtUtc = now;
					await db.SaveChangesAsync(ct);
				}
			}, ct);

			return trust.IsTrusted ? Result.Success() : Untrusted();
		}

		private static string? DeviceRegistrationOf(ClaimsPrincipal caller) =>
			caller.FindFirstValue(SessionClaimTypes.DeviceRegistrationId);

		private static Result Untrusted() => Result.Failure("Session is not currently trusted.", HttpStatusCode.Unauthorized);
	}
}
