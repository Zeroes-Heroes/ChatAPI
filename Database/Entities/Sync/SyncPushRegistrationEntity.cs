using Database.Enums;

namespace Database.Entities.Sync;

/// <summary>
/// The push binding of one device registration, i.e. of one account–device pair: a registration belongs to
/// exactly one account context. <see cref="NotificationsEnabled"/> is the explicit per-device setting and
/// survives token rotation, re-registration and <see cref="EndedAtUtc"/>; only the device itself changes it.
/// </summary>
public class SyncPushRegistrationEntity
{
	public SyncPushRegistrationEntity(string deviceRegistrationId, OperatingSystemType platform, string token, DateTime createdAtUtc)
	{
		DeviceRegistrationId = deviceRegistrationId;
		Platform = platform;
		Token = token;
		NotificationsEnabled = true;
		CreatedAtUtc = createdAtUtc;
		UpdatedAtUtc = createdAtUtc;
	}

	private SyncPushRegistrationEntity() { }

	public string DeviceRegistrationId { get; set; } = null!;

	public OperatingSystemType Platform { get; set; }

	public string Token { get; set; } = null!;

	public bool NotificationsEnabled { get; set; }

	public DateTime CreatedAtUtc { get; set; }

	public DateTime UpdatedAtUtc { get; set; }

	/// <summary>Null while the binding is active. Set by logout, by the same token registering under another registration, or by the provider reporting the token as unregistered.</summary>
	public DateTime? EndedAtUtc { get; set; }

	public virtual SyncDeviceRegistrationEntity DeviceRegistration { get; set; } = null!;
}
