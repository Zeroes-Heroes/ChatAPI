using System.Security.Claims;
using Services.DeviceNotificationConfig.Models;
using Services.Utilities;

namespace Services.DeviceNotificationConfig.Interface
{
	/// <summary>
	/// The push binding of the caller's own device registration (account–device), inside a trusted mutation.
	/// Registering never changes the explicit setting; only <see cref="ChangeDeviceNotificationStatus"/> does.
	/// </summary>
	public interface IDeviceNotificationConfig
	{
		/// <summary>Binds or re-binds the token; a token active on another registration is ended there. A new binding starts enabled.</summary>
		Task<Result> SubscribeDeviceForNotification(ClaimsPrincipal caller, DeviceNotificationDTO deviceData, CancellationToken ct = default);

		Task<Result> ChangeDeviceNotificationStatus(ClaimsPrincipal caller, ChangeStatusRequest request, CancellationToken ct = default);

		/// <summary>404 when the registration has no active binding.</summary>
		Task<Result<DeviceNotificationResponseDeviceData>> GetDeviceDataForNotification(ClaimsPrincipal caller, CancellationToken ct = default);

		/// <summary>Ends the binding (logout); the setting is kept for a later re-registration. Idempotent.</summary>
		Task<Result> UnsubscribeDeviceFromNotification(ClaimsPrincipal caller, CancellationToken ct = default);
	}
}
