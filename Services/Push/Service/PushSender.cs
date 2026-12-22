using Database.Enums;
using FirebaseAdmin.Messaging;
using Services.NotificationDispatch.Interface;
using Services.NotificationDispatch.Models;
using Services.Push.Interface;
using Services.Push.Models;

namespace Services.Push.Service;

/// <summary>See <see cref="IPushSender"/>. Both providers receive the same root data keys: <c>route</c>, <c>chatId</c> and <c>accountContextId</c>.</summary>
public sealed class PushSender(IAppleService appleService) : IPushSender
{
	public async Task<PushSendResult> SendAsync(OperatingSystemType platform, string token, PushMessage message, CancellationToken ct = default)
	{
		try
		{
			return platform switch
			{
				OperatingSystemType.ios => await appleService.SendPushNotification(token, ApplePayload(message), message.CollapseId),
				OperatingSystemType.android => await SendToFirebaseAsync(token, message, ct),
				_ => PushSendResult.Failed($"Unsupported platform {platform}."),
			};
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			return PushSendResult.Failed(ex.Message);
		}
	}

	private static AppleNotificationPayload ApplePayload(PushMessage message) => new()
	{
		Aps = new ApplePushNotification
		{
			Alert = new Alert { Title = message.Title, Body = message.Body },
			Sound = "default",
		},
		Route = message.Route,
		ChatId = message.ChatId ?? string.Empty,
		AccountContextId = message.AccountContextId,
	};

	private static async Task<PushSendResult> SendToFirebaseAsync(string token, PushMessage message, CancellationToken ct)
	{
		FirebaseMessaging? messaging = FirebaseMessaging.DefaultInstance;
		if (messaging is null)
		{
			return PushSendResult.Failed("Firebase is not initialized (AndroidPrivateKeyPath).");
		}

		Message firebaseMessage = new()
		{
			Token = token,
			Notification = new Notification { Title = message.Title, Body = message.Body },
			Data = new Dictionary<string, string>
			{
				["route"] = message.Route,
				["chatId"] = message.ChatId ?? string.Empty,
				["accountContextId"] = message.AccountContextId,
			},
			Android = new AndroidConfig
			{
				CollapseKey = message.CollapseId,
				Notification = new AndroidNotification { Tag = message.CollapseId },
			},
		};

		try
		{
			await messaging.SendAsync(firebaseMessage, ct);
			return PushSendResult.Sent;
		}
		catch (FirebaseMessagingException ex) when (ex.MessagingErrorCode is MessagingErrorCode.Unregistered or MessagingErrorCode.SenderIdMismatch)
		{
			return PushSendResult.Unregistered;
		}
	}
}
