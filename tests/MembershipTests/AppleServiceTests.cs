using System.Net;
using System.Security.Cryptography;
using System.Text;
using Database.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Extensions;
using Services.NotificationDispatch.Interface;
using Services.NotificationDispatch.Models;
using Services.NotificationDispatch.Service;
using Services.Push;
using Services.Push.Models;
using Services.Push.Service;
using Services.Token.Interface;
using Services.Utilities.Models;
using Xunit;

namespace MembershipTests;

/// <summary>The APNs sender against a stub HTTP handler: one shared client, per-request headers, no device token in any log line.</summary>
public class AppleServiceTests
{
	private const string DeviceToken = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

	private sealed class StubHandler : HttpMessageHandler
	{
		public List<HttpRequestMessage> Requests { get; } = [];

		public Queue<HttpResponseMessage> Responses { get; } = [];

		public bool NeverAnswers { get; set; }

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Requests.Add(request);
			if (NeverAnswers)
			{
				await Task.Delay(Timeout.Infinite, cancellationToken);
			}

			return Responses.Count > 0 ? Responses.Dequeue() : new HttpResponseMessage(HttpStatusCode.OK);
		}
	}

	private sealed class FixedAppleToken : IAppleTokenService
	{
		public Task<string> GetPushNotificationToken() => Task.FromResult("provider-jwt");
	}

	private sealed class CapturingLogger : ILogger<AppleService>
	{
		public List<(LogLevel Level, string Message)> Lines { get; } = [];

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Lines.Add((logLevel, formatter(state, exception)));
	}

	private readonly StubHandler _handler = new();
	private readonly CapturingLogger _logger = new();
	private readonly HttpClient _client;
	private readonly AppleService _service;

	public AppleServiceTests()
	{
		_client = new HttpClient(_handler);
		_service = new AppleService(
			new FixedAppleToken(),
			Options.Create(new NotificationSettings { ApplePushNotificationUrl = "https://apns.test/3/device/", AppleBundleId = "test.bundle" }),
			_logger,
			_client);
	}

	private static AppleNotificationPayload Payload() => new()
	{
		Aps = new ApplePushNotification { Alert = new Alert { Title = "title", Body = "Private" } },
		Route = "Chats",
		ChatId = "1",
		AccountContextId = "context",
	};

	[Fact]
	public async Task EverySend_UsesTheSharedClient_WithItsOwnHeadersOnTheRequest()
	{
		Assert.Equal(PushSendResult.Sent, await _service.SendPushNotification(DeviceToken, Payload(), "push-1"));
		Assert.Equal(PushSendResult.Sent, await _service.SendPushNotification(DeviceToken, Payload(), "push-2"));

		Assert.Equal(2, _handler.Requests.Count);
		Assert.Empty(_client.DefaultRequestHeaders);
		for (int i = 0; i < 2; i++)
		{
			HttpRequestMessage request = _handler.Requests[i];
			Assert.Equal(new Uri($"https://apns.test/3/device/{DeviceToken}"), request.RequestUri);
			Assert.Equal(HttpVersion.Version20, request.Version);
			Assert.Equal("bearer provider-jwt", request.Headers.Authorization!.ToString());
			Assert.Equal(["test.bundle"], request.Headers.GetValues("apns-topic"));
			Assert.Equal(["alert"], request.Headers.GetValues("apns-push-type"));
			Assert.Equal([$"push-{i + 1}"], request.Headers.GetValues("apns-collapse-id"));
		}
	}

	[Theory]
	[InlineData(HttpStatusCode.OK, "", PushSendStatus.Sent)]
	[InlineData(HttpStatusCode.Gone, "{\"reason\":\"Unregistered\"}", PushSendStatus.Unregistered)]
	[InlineData(HttpStatusCode.BadRequest, "{\"reason\":\"BadDeviceToken\"}", PushSendStatus.Unregistered)]
	[InlineData(HttpStatusCode.InternalServerError, "{\"reason\":\"InternalServerError\"}", PushSendStatus.Failed)]
	public async Task NoLogLine_ContainsTheDeviceToken_AndOnlyDebugCarriesItsShortHash(HttpStatusCode status, string body, PushSendStatus expected)
	{
		_handler.Responses.Enqueue(new HttpResponseMessage(status) { Content = new StringContent(body) });

		Assert.Equal(expected, (await _service.SendPushNotification(DeviceToken, Payload(), "push-1")).Status);

		string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DeviceToken)), 0, 4);
		Assert.NotEmpty(_logger.Lines);
		Assert.All(_logger.Lines, line => Assert.DoesNotContain(DeviceToken[..16], line.Message, StringComparison.OrdinalIgnoreCase));
		Assert.Equal(LogLevel.Debug, Assert.Single(_logger.Lines, line => line.Message.Contains(hash, StringComparison.Ordinal)).Level);
	}

	[Fact]
	public async Task AnApnsCallThatNeverAnswers_IsEndedByTheSendTimeout_AsAFailure()
	{
		_handler.NeverAnswers = true;
		PushSender sender = new(_service, Options.Create(new PushOptions { SendTimeoutSeconds = 1 }));
		PushMessage message = new("title", "Private", "Chats", "1", "context", "push-1");

		Task<PushSendResult> send = sender.SendAsync(OperatingSystemType.ios, DeviceToken, message);

		Assert.Same(send, await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(30))));
		Assert.Equal(PushSendStatus.Failed, (await send).Status);
		Assert.Single(_handler.Requests);
	}

	[Fact]
	public void TheProductionRegistrations_GiveEveryScopeTheSameClient()
	{
		ServiceCollection services = new();
		services.AddLogging();
		services.AddServices(new ConfigurationBuilder().Build());
		services.AddSingleton<IAppleTokenService, FixedAppleToken>();
		using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

		using IServiceScope first = provider.CreateScope();
		using IServiceScope second = provider.CreateScope();

		Assert.IsType<AppleService>(first.ServiceProvider.GetRequiredService<IAppleService>());
		Assert.Same(
			first.ServiceProvider.GetRequiredKeyedService<HttpClient>(AppleService.HttpClientKey),
			second.ServiceProvider.GetRequiredKeyedService<HttpClient>(AppleService.HttpClientKey));
	}
}
