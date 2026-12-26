using Database.Enums;
using Services.Push.Models;

namespace Services.Push.Interface;

/// <summary>The provider seam: APNs for iOS, Firebase Cloud Messaging for Android. Never throws for a provider answer.</summary>
public interface IPushSender
{
	Task<PushSendResult> SendAsync(OperatingSystemType platform, string token, PushMessage message, CancellationToken ct = default);
}
