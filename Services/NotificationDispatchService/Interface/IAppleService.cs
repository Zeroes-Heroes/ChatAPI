using Services.NotificationDispatch.Models;
using Services.Push.Models;

namespace Services.NotificationDispatch.Interface
{
	public interface IAppleService
	{
		Task<PushSendResult> SendPushNotification(string deviceToken, AppleNotificationPayload payload, string collapseId, CancellationToken ct = default);
	}
}
