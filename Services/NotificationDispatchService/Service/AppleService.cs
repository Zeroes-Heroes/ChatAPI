using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.NotificationDispatch.Interface;
using Services.NotificationDispatch.Models;
using Services.Push.Models;
using Services.Token.Interface;
using Services.Utilities.Models;

namespace Services.NotificationDispatch.Service
{
	public class AppleService(
		IAppleTokenService appleTokenService,
		IOptions<NotificationSettings> notificationSettings,
		ILogger<AppleService> logger,
		[FromKeyedServices(AppleService.HttpClientKey)] HttpClient httpClient) : IAppleService
	{
		/// <summary>
		/// The one long-lived HTTP/2 client every send shares: Apple asks providers to keep their connections open
		/// and treats repeated connect/disconnect as abuse.
		/// </summary>
		public const string HttpClientKey = "apns";

		private readonly NotificationSettings notificationSettings = notificationSettings.Value;

		public async Task<PushSendResult> SendPushNotification(string deviceToken, AppleNotificationPayload payload, string collapseId, CancellationToken ct = default)
		{
			string token = await appleTokenService.GetPushNotificationToken();
			string jsonPayload = System.Text.Json.JsonSerializer.Serialize(payload);
			string deviceHash = DeviceHash(deviceToken);

			logger.LogDebug("Sending Apple push notification to device {DeviceHash}. Payload: {Payload}", deviceHash, jsonPayload);

			using HttpRequestMessage request = new(HttpMethod.Post, notificationSettings.ApplePushNotificationUrl + deviceToken)
			{
				// APNs requires HTTP/2; RequestVersionOrHigher ensures it is not downgraded
				Version = HttpVersion.Version20,
				VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
				Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
			};
			request.Headers.Authorization = new AuthenticationHeaderValue("bearer", token);
			request.Headers.Add("apns-topic", notificationSettings.AppleBundleId);
			request.Headers.Add("apns-push-type", "alert");
			request.Headers.Add("apns-collapse-id", collapseId);

			using HttpResponseMessage response = await httpClient.SendAsync(request, ct);

			logger.LogInformation("APNs response: {StatusCode} {ReasonPhrase}", (int)response.StatusCode, response.ReasonPhrase);

			if (response.IsSuccessStatusCode)
			{
				return PushSendResult.Sent;
			}

			string body = await response.Content.ReadAsStringAsync(ct);
			logger.LogError("APNs error. Status: {StatusCode}, Body: {Body}", (int)response.StatusCode, body);

			bool unregistered = response.StatusCode == HttpStatusCode.Gone
				|| (response.StatusCode == HttpStatusCode.BadRequest && body.Contains("BadDeviceToken", StringComparison.Ordinal));

			return unregistered ? PushSendResult.Unregistered : PushSendResult.Failed($"APNs {(int)response.StatusCode}: {body}");
		}

		private static string DeviceHash(string deviceToken) =>
			Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceToken)), 0, 4);
	}
}
