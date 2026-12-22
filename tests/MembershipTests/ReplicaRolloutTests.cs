using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Services.Health.Interface;
using Services.Health.Service;
using Services.Hubs;
using Services.Presence.Interface;
using Services.Rollout;
using Services.Rollout.Interface;
using Services.Rollout.Service;
using Services.Sessions;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Models;
using Turbo.Controllers.Operations.Controller;
using Turbo.Controllers.Operations.Filters;
using Turbo.Health;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The replica surface over a real Kestrel host on a loopback port: the health endpoints, the operations
/// secret, and the stop order a rolling update depends on - readiness off first, then every connection
/// notified with <c>Draining</c> before it is closed, and only then the host's own stop, which is where
/// SignalR closes whatever is left.
/// </summary>
public class ReplicaRolloutTests
{
	private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

	private const string SessionId = "sess-drain";

	private sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
		: AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
	{
		public const string SchemeName = "Test";

		protected override Task<AuthenticateResult> HandleAuthenticateAsync()
		{
			ClaimsIdentity identity = new(
			[
				new Claim(ClaimTypes.NameIdentifier, "7"),
				new Claim(SessionClaimTypes.SessionId, SessionId),
				new Claim(SessionClaimTypes.AccountContextId, "acct-drain"),
				new Claim(SessionClaimTypes.DeviceRegistrationId, "dev-drain"),
				new Claim(SessionClaimTypes.TrustVersion, "1"),
				new Claim(JwtRegisteredClaimNames.Exp, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString()),
			], SchemeName);
			return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
		}
	}

	private sealed class TrustingChecker : ISessionTrustChecker
	{
		public Task<TrustCheckResult> CheckAsync(ClaimsPrincipal principal, CancellationToken ct = default) =>
			Task.FromResult(TrustCheckResult.Trusted);

		public Task<TrustCheckResult> CheckAndLockDeviceForMutationAsync(ClaimsPrincipal principal, CancellationToken ct = default) =>
			CheckAsync(principal, ct);
	}

	/// <summary>The real registry, recording when the drain closes a connection.</summary>
	private sealed class AbortRecordingRegistry(ConcurrentQueue<string> serverOrder) : ISessionConnectionRegistry
	{
		private readonly SessionConnectionRegistry _inner = new();

		public void Register(LiveSessionConnection connection) =>
			_inner.Register(connection with
			{
				Abort = () =>
				{
					serverOrder.Enqueue("abort");
					connection.Abort();
				},
			});

		public void Unregister(string connectionId) => _inner.Unregister(connectionId);

		public int AbortSession(string sessionId) => _inner.AbortSession(sessionId);

		public IReadOnlyCollection<LiveSessionConnection> Snapshot() => _inner.Snapshot();
	}

	/// <summary>A <c>sync-readiness</c> answer that waits until the test lets it finish, recording whether it was cancelled first.</summary>
	private sealed class GatedSyncSessions : ISyncSessionService
	{
		public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public bool CancelledBeforeFinishing { get; private set; }

		public async Task<SyncResult<SyncReadiness>> GetReadinessAsync(ClaimsPrincipal caller, string connectionId, string syncSessionId, CancellationToken ct = default)
		{
			Entered.TrySetResult();
			await Release.Task;
			CancelledBeforeFinishing = ct.IsCancellationRequested;
			return new SyncResult<SyncReadiness>(new SyncReadiness(syncSessionId, connectionId, "rights-1", true, true), null);
		}

		public Task<SyncResult<SyncHandshakeResponse>> HandshakeAsync(ClaimsPrincipal caller, string connectionId, SyncHandshakeRequest request, CancellationToken ct = default) =>
			throw new NotSupportedException();

		public Task<SyncResult<SyncBoundaryPage>> GetBoundaryPageAsync(ClaimsPrincipal caller, SyncBoundaryPageRequest request, CancellationToken ct = default) =>
			throw new NotSupportedException();

		public Task<SyncResult<SyncPositionBatchResult>> ExchangePositionsAsync(ClaimsPrincipal caller, string connectionId, SyncPositionBatch batch, CancellationToken ct = default) =>
			throw new NotSupportedException();
	}

	/// <summary>The production hub and the production drain, health and lifetime; only authentication, trust and presence are stand-ins.</summary>
	private static WebApplication BuildReplica(
		int graceSeconds = 0, string? operationsSecret = null, ConcurrentQueue<string>? serverOrder = null, ISyncSessionService? syncSessions = null)
	{
		WebApplicationBuilder builder = WebApplication.CreateBuilder();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		builder.Logging.ClearProviders();

		builder.Services.AddAuthentication(TestAuthHandler.SchemeName)
			.AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
		builder.Services.AddAuthorization();
		builder.Services.AddSignalR(options => options.AddFilter<HubInvocationTracker>());
		builder.Services.AddControllers().AddApplicationPart(typeof(OperationsController).Assembly);
		builder.Services
			.AddSingleton(TimeProvider.System)
			.AddSingleton<ISessionConnectionRegistry>(new AbortRecordingRegistry(serverOrder ?? new()))
			.AddSingleton<ISessionTrustChecker, TrustingChecker>()
			.AddSingleton<IPresenceService, FakePushPresence>()
			.AddSingleton<DependencyHealth>()
			.AddSingleton<IDependencyHealth>(provider => provider.GetRequiredService<DependencyHealth>())
			.AddSingleton<HubInvocationTracker>()
			.AddSingleton<IConnectionDrain, ConnectionDrain>()
			.AddSingleton<IHostLifetime, ReplicaHostLifetime>()
			.Configure<RolloutOptions>(options =>
			{
				options.ReadinessGraceSeconds = graceSeconds;
				options.PortionIntervalMs = 10;
			})
			.Configure<OperationsOptions>(options => options.Secret = operationsSecret)
			.AddReplicaHealthChecks();
		if (syncSessions is not null)
		{
			builder.Services.AddSingleton(syncSessions);
		}

		WebApplication app = builder.Build();
		app.UseAuthentication();
		app.UseAuthorization();
		app.MapControllers();
		app.MapHub<BaseHub>("/chatHub");
		app.MapReplicaHealth();
		return app;
	}

	private static async Task<ClientWebSocket> ConnectAsync(string baseUrl)
	{
		ClientWebSocket socket = new();
		await socket.ConnectAsync(new Uri(baseUrl.Replace("http://", "ws://") + "/chatHub"), CancellationToken.None);
		await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, CancellationToken.None);

		byte[] buffer = new byte[4096];
		WebSocketReceiveResult handshake = await socket.ReceiveAsync(buffer, CancellationToken.None);
		Assert.Equal("{}\u001e", Encoding.UTF8.GetString(buffer, 0, handshake.Count));
		return socket;
	}

	/// <summary>
	/// Records every hub invocation and completion the client receives, with the replica's readiness at that
	/// moment, and then the close, which it answers as a real client does.
	/// </summary>
	private static async Task ReadUntilClosedAsync(ClientWebSocket socket, ConcurrentQueue<string> order, IDependencyHealth health)
	{
		byte[] buffer = new byte[16 * 1024];
		try
		{
			while (true)
			{
				WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, CancellationToken.None);
				if (received.MessageType == WebSocketMessageType.Close)
				{
					await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
					break;
				}

				foreach (string frame in Encoding.UTF8.GetString(buffer, 0, received.Count).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
				{
					using JsonDocument message = JsonDocument.Parse(frame);
					int type = message.RootElement.GetProperty("type").GetInt32();
					if (type == 3)
					{
						order.Enqueue($"completion|{message.RootElement.GetProperty("invocationId").GetString()}");
					}
					else if (type == 1)
					{
						JsonElement payload = message.RootElement.GetProperty("arguments")[0];
						order.Enqueue(string.Join('|',
							"invocation",
							message.RootElement.GetProperty("target").GetString(),
							payload.GetProperty("sessionId").GetString(),
							payload.GetProperty("reason").GetString(),
							health.IsReady ? "ready" : "not-ready"));
					}
				}
			}
		}
		catch (WebSocketException)
		{
		}

		order.Enqueue("closed");
	}

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		using CancellationTokenSource timeout = new(Bound);
		while (!condition())
		{
			await Task.Delay(20, timeout.Token);
		}
	}

	[Fact]
	public async Task StopRequest_TurnsReadinessOff_NoticesTheConnectionWithDrainingBeforeClosingIt_AndOnlyThenStopsTheHost()
	{
		ConcurrentQueue<string> clientOrder = new();
		ConcurrentQueue<string> serverOrder = new();
		await using WebApplication app = BuildReplica(graceSeconds: 2, serverOrder: serverOrder);
		DependencyHealth health = app.Services.GetRequiredService<DependencyHealth>();
		health.Report(postgres: true, redis: true, broker: true);

		TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
		app.Lifetime.ApplicationStarted.Register(() => started.TrySetResult());
		app.Lifetime.ApplicationStopping.Register(() => serverOrder.Enqueue("application-stopping"));
		Task run = app.RunAsync();
		await started.Task.WaitAsync(Bound);

		string baseUrl = app.Urls.Single();
		using HttpClient http = new() { BaseAddress = new Uri(baseUrl) };
		Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/ready")).StatusCode);

		using ClientWebSocket socket = await ConnectAsync(baseUrl);
		ISessionConnectionRegistry registry = app.Services.GetRequiredService<ISessionConnectionRegistry>();
		await WaitUntilAsync(() => registry.Snapshot().Count == 1);
		Task reader = ReadUntilClosedAsync(socket, clientOrder, health);

		// The same call the stop signal makes.
		ReplicaHostLifetime lifetime = Assert.IsType<ReplicaHostLifetime>(app.Services.GetRequiredService<IHostLifetime>());
		Task stop = lifetime.RequestStopAsync();
		Assert.False(health.IsReady);

		// Grace period: out of rotation, still alive, still holding the connection.
		Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/health/ready")).StatusCode);
		Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live")).StatusCode);
		Assert.Single(registry.Snapshot());

		await reader.WaitAsync(Bound);
		await stop.WaitAsync(Bound);
		await run.WaitAsync(Bound);

		// The client got the notice, with readiness already off, before its socket closed; the drain closed
		// the connection before the host began to stop.
		Assert.Equal([$"invocation|session-control|{SessionId}|Draining|not-ready", "closed"], clientOrder.ToArray());
		Assert.Equal(["abort", "application-stopping"], serverOrder.ToArray());
	}

	[Fact]
	public async Task Drain_LetsAHubInvocationAlreadyRunningFinishAndAnswer_BeforeClosingTheConnection()
	{
		ConcurrentQueue<string> clientOrder = new();
		GatedSyncSessions syncSessions = new();
		await using WebApplication app = BuildReplica(syncSessions: syncSessions);
		DependencyHealth health = app.Services.GetRequiredService<DependencyHealth>();
		health.Report(postgres: true, redis: true, broker: true);
		await app.StartAsync();

		using ClientWebSocket socket = await ConnectAsync(app.Urls.Single());
		ISessionConnectionRegistry registry = app.Services.GetRequiredService<ISessionConnectionRegistry>();
		await WaitUntilAsync(() => registry.Snapshot().Count == 1);
		Task reader = ReadUntilClosedAsync(socket, clientOrder, health);

		await socket.SendAsync(
			Encoding.UTF8.GetBytes("{\"type\":1,\"invocationId\":\"1\",\"target\":\"sync-readiness\",\"arguments\":[\"sync-1\"]}\u001e"),
			WebSocketMessageType.Text, true, CancellationToken.None);
		await syncSessions.Entered.Task.WaitAsync(Bound);

		Task drain = app.Services.GetRequiredService<IConnectionDrain>().DrainReplicaAsync();
		string notice = $"invocation|session-control|{SessionId}|Draining|not-ready";
		await WaitUntilAsync(() => clientOrder.Contains(notice));
		await Task.Delay(200);
		Assert.Single(registry.Snapshot());
		Assert.False(reader.IsCompleted);

		syncSessions.Release.SetResult();
		await reader.WaitAsync(Bound);
		await drain.WaitAsync(Bound);

		Assert.Equal([notice, "completion|1", "closed"], clientOrder.ToArray());
		Assert.False(syncSessions.CancelledBeforeFinishing);
		await app.StopAsync();
	}

	[Fact]
	public async Task HealthEndpoints_AreAnonymous_LiveAlways_ReadyOnlyWithPostgresAndNotDraining()
	{
		await using WebApplication app = BuildReplica();
		DependencyHealth health = app.Services.GetRequiredService<DependencyHealth>();
		await app.StartAsync();
		using HttpClient http = new() { BaseAddress = new Uri(app.Urls.Single()) };

		async Task<(HttpStatusCode Live, HttpStatusCode Ready)> ProbeAsync() =>
			((await http.GetAsync("/health/live")).StatusCode, (await http.GetAsync("/health/ready")).StatusCode);

		// Nothing probed yet.
		Assert.Equal((HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable), await ProbeAsync());

		health.Report(postgres: true, redis: true, broker: true);
		Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), await ProbeAsync());

		// D-14: Redis and the broker consumer are the live path's, never readiness.
		health.Report(postgres: true, redis: false, broker: false);
		Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), await ProbeAsync());

		health.Report(postgres: false, redis: true, broker: true);
		Assert.Equal((HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable), await ProbeAsync());

		health.Report(postgres: true, redis: true, broker: true);
		health.BeginDraining();
		Assert.Equal((HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable), await ProbeAsync());

		await app.StopAsync();
	}

	[Fact]
	public async Task OperationsEndpoints_DoNotExistWithoutASecret()
	{
		await using WebApplication app = BuildReplica();
		await app.StartAsync();
		using HttpClient http = new() { BaseAddress = new Uri(app.Urls.Single()) };

		Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/operations/connections")).StatusCode);
		Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/operations/drain", null)).StatusCode);

		await app.StopAsync();
	}

	[Fact]
	public async Task OperationsEndpoints_AnswerOnlyTheConfiguredSecret_AndCountThisReplicasConnections()
	{
		await using WebApplication app = BuildReplica(operationsSecret: "test-operations-secret");
		app.Services.GetRequiredService<DependencyHealth>().Report(postgres: true, redis: true, broker: true);
		await app.StartAsync();
		using HttpClient http = new() { BaseAddress = new Uri(app.Urls.Single()) };

		Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/operations/connections")).StatusCode);

		using HttpRequestMessage wrong = new(HttpMethod.Get, "/operations/connections");
		wrong.Headers.Add(OperationsSecretAttribute.HeaderName, "test-operations-secret-but-longer");
		Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(wrong)).StatusCode);

		using ClientWebSocket socket = await ConnectAsync(app.Urls.Single());
		await WaitUntilAsync(() => app.Services.GetRequiredService<ISessionConnectionRegistry>().Snapshot().Count == 1);

		using HttpRequestMessage right = new(HttpMethod.Get, "/operations/connections");
		right.Headers.Add(OperationsSecretAttribute.HeaderName, "test-operations-secret");
		HttpResponseMessage answer = await http.SendAsync(right);
		Assert.Equal(HttpStatusCode.OK, answer.StatusCode);

		using JsonDocument count = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
		Assert.Equal(1, count.RootElement.GetProperty("connections").GetInt32());
		Assert.Equal(0, count.RootElement.GetProperty("movable").GetInt32());
		Assert.False(count.RootElement.GetProperty("draining").GetBoolean());

		using HttpRequestMessage rebalanceNothing = new(HttpMethod.Post, "/operations/rebalance")
		{
			Content = new StringContent("{\"count\":0}", Encoding.UTF8, "application/json"),
		};
		rebalanceNothing.Headers.Add(OperationsSecretAttribute.HeaderName, "test-operations-secret");
		Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(rebalanceNothing)).StatusCode);

		await app.StopAsync();
	}

	private static AuthorizationFilterContext FilterContext(string? secret, string? header)
	{
		ServiceCollection services = new();
		services.Configure<OperationsOptions>(options => options.Secret = secret);
		DefaultHttpContext http = new() { RequestServices = services.BuildServiceProvider() };
		if (header is not null)
		{
			http.Request.Headers[OperationsSecretAttribute.HeaderName] = header;
		}

		return new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
	}

	[Theory]
	[InlineData(null, "anything")]
	[InlineData("", "")]
	[InlineData("   ", "   ")]
	public void OperationsSecret_Unset_HidesTheEndpoints(string? secret, string header)
	{
		AuthorizationFilterContext context = FilterContext(secret, header);
		new OperationsSecretAttribute().OnAuthorization(context);
		Assert.IsType<NotFoundResult>(context.Result);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("configured")]
	[InlineData("configured-secret-extra")]
	[InlineData("CONFIGURED-SECRET")]
	public void OperationsSecret_AnythingButTheConfiguredValue_IsUnauthorized(string? header)
	{
		AuthorizationFilterContext context = FilterContext("configured-secret", header);
		new OperationsSecretAttribute().OnAuthorization(context);
		Assert.IsType<UnauthorizedResult>(context.Result);
	}

	[Fact]
	public void OperationsSecret_TheConfiguredValue_Passes()
	{
		AuthorizationFilterContext context = FilterContext("configured-secret", "configured-secret");
		new OperationsSecretAttribute().OnAuthorization(context);
		Assert.Null(context.Result);
	}
}
