using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Extensions;
using Services.Hubs;
using Services.Keys.Interface;
using Services.Presence.Interface;
using Services.Rollout;
using Services.Sessions.Interface;
using Turbo.Controllers.Operations.Controller;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The hub and the controllers over the production registrations and a real PostgreSQL, on a loopback port.
/// Only the token, presence and the master secret are stand-ins,
/// and no background worker runs.
/// </summary>
internal static class TestReplica
{
	public const string OperationsSecret = "test-operations-secret";

	public static async Task<WebApplication> StartAsync(
		DatabaseFixture fixture, TimeProvider clock, ClaimsPrincipal? caller = null,
		IPresenceService? presence = null, IMasterSecretProvider? masterSecrets = null,
		ISessionRevocationNotifier? notifier = null)
	{
		WebApplicationBuilder builder = WebApplication.CreateBuilder();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		builder.Logging.ClearProviders();

		builder.Services.AddServices(builder.Configuration);
		foreach (ServiceDescriptor worker in builder.Services
			.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Assembly == typeof(BaseHub).Assembly)
			.ToArray())
		{
			builder.Services.Remove(worker);
		}

		builder.Services.AddDistributedMemoryCache();
		builder.Services.AddSingleton(new Caller(caller ?? new ClaimsPrincipal()));
		builder.Services.AddAuthenticationConfigured(builder.Configuration);
		builder.Services.AddAuthentication(options =>
		{
			options.DefaultAuthenticateScheme = CallerHandler.SchemeName;
			options.DefaultChallengeScheme = CallerHandler.SchemeName;
		})
			.AddScheme<AuthenticationSchemeOptions, CallerHandler>(CallerHandler.SchemeName, null);
		builder.Services.AddAuthorization(options => options.AddPolicy("Bootstrap", policy => policy.RequireAuthenticatedUser()));
		builder.Services.AddControllers().AddApplicationPart(typeof(OperationsController).Assembly);
		builder.Services
			.AddScoped(_ => fixture.CreateContext())
			.Replace(ServiceDescriptor.Singleton(clock))
			.Replace(ServiceDescriptor.Singleton(presence ?? new FakePushPresence()))
			.Replace(ServiceDescriptor.Singleton(masterSecrets ?? new FixedMasterSecretProvider()))
			.Configure<OperationsOptions>(options => options.Secret = OperationsSecret);

		if (notifier is not null)
		{
			builder.Services.Replace(ServiceDescriptor.Singleton(notifier));
		}

		WebApplication app = builder.Build();
		app.UseAuthentication();
		app.UseAuthorization();
		app.MapControllers();
		app.MapHub<BaseHub>("/chatHub");
		await app.StartAsync();
		return app;
	}

	/// <summary>Invokes one hub method over a real connection and returns the error of its completion, or null when it succeeded.</summary>
	public static async Task<string?> InvokeAsync(WebApplication app, string method, object argument)
	{
		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
		using ClientWebSocket socket = new();
		await socket.ConnectAsync(new Uri(app.Urls.Single().Replace("http://", "ws://") + "/chatHub"), timeout.Token);
		await SendAsync("""{"protocol":"json","version":1}""");
		await SendAsync(JsonSerializer.Serialize(new { type = 1, invocationId = "1", target = method, arguments = new[] { argument } }));

		StringBuilder received = new();
		byte[] buffer = new byte[16 * 1024];
		while (true)
		{
			WebSocketReceiveResult part = await socket.ReceiveAsync(buffer, timeout.Token);
			Assert.NotEqual(WebSocketMessageType.Close, part.MessageType);
			received.Append(Encoding.UTF8.GetString(buffer, 0, part.Count));
			string[] frames = received.ToString().Split('\u001e');
			received.Clear().Append(frames[^1]);
			foreach (string frame in frames[..^1])
			{
				using JsonDocument message = JsonDocument.Parse(frame);
				if (message.RootElement.TryGetProperty("type", out JsonElement type) && type.GetInt32() == 3)
				{
					return message.RootElement.TryGetProperty("error", out JsonElement error) ? error.GetString() : null;
				}
			}
		}

		Task SendAsync(string frame) =>
			socket.SendAsync(Encoding.UTF8.GetBytes(frame + "\u001e"), WebSocketMessageType.Text, true, timeout.Token);
	}

	private sealed record Caller(ClaimsPrincipal Principal);

	private sealed class CallerHandler(
		IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, Caller caller)
		: AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
	{
		public const string SchemeName = "Test";

		protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
			Task.FromResult(caller.Principal.Identity is null
				? AuthenticateResult.NoResult()
				: AuthenticateResult.Success(new AuthenticationTicket(caller.Principal, SchemeName)));
	}
}
