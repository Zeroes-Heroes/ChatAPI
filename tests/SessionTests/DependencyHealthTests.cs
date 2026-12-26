using Database.Context;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.Delivery;
using Services.Delivery.Interface;
using Services.Delivery.Models;
using Services.Extensions;
using Services.Health;
using Services.Health.Service;
using Services.Rollout.Interface;
using Services.Rollout.Models;
using Services.Rollout.Service;
using StackExchange.Redis;
using Xunit;
using WireContracts = Services.Sync.Contracts;

namespace SessionTests;

/// <summary>
/// D-14: readiness needs PostgreSQL alone; Redis and the broker consumer, when configured, decide only the
/// live path; draining turns both off. Redis is probed only at an unreachable address, so nothing is
/// written to the shared Redis.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class DependencyHealthTests(DatabaseFixture fixture)
{
	private sealed class TestBroker : IDeliveryBroker
	{
		public bool IsConsumerConnected { get; set; }

		public Task PublishAsync(DeliveryTask task, CancellationToken ct = default) => throw new NotSupportedException();

		public Task RunConsumerAsync(Func<DeliveryTask, CancellationToken, Task<bool>> handler, CancellationToken ct) => throw new NotSupportedException();
	}

	private sealed class RecordingDrain : IConnectionDrain
	{
		public List<WireContracts.SessionControlReason> Notices { get; } = [];

		public ConnectionCount Count() => new(0, 0, false);

		public Task DrainReplicaAsync(CancellationToken ct = default) => throw new NotSupportedException();

		public bool TryStartDrain(out int connections) => throw new NotSupportedException();

		public bool TryStartRebalance(int count, out int selected) => throw new NotSupportedException();

		public Task NotifyAllAsync(WireContracts.SessionControlReason reason)
		{
			Notices.Add(reason);
			return Task.CompletedTask;
		}
	}

	private sealed record Monitor(DependencyHealthMonitor Probe, DependencyHealth Health, TestBroker Broker, RecordingDrain Drain);

	private static AppDbContext UnreachableContext() =>
		new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Username=postgres;Database=none;Timeout=2").Options);

	private Monitor Create(string? brokerUri = null, IConnectionMultiplexer? redis = null, bool postgresReachable = true)
	{
		ServiceCollection services = new();
		services.AddScoped(_ => postgresReachable ? fixture.CreateContext() : UnreachableContext());

		DependencyHealth health = new();
		TestBroker broker = new();
		RecordingDrain drain = new();
		DependencyHealthMonitor probe = new(
			health,
			services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
			broker,
			Options.Create(new DeliveryOptions { ConnectionUri = brokerUri }),
			Options.Create(new HealthOptions { ProbeTimeoutSeconds = 3 }),
			drain,
			NullLogger<DependencyHealthMonitor>.Instance,
			redis);
		return new Monitor(probe, health, broker, drain);
	}

	private static Task<ConnectionMultiplexer> UnreachableRedisAsync()
	{
		ConfigurationOptions options = ConfigurationOptions.Parse("127.0.0.1:1,abortConnect=false,connectTimeout=200,connectRetry=0");
		options.BacklogPolicy = BacklogPolicy.FailFast;
		return ConnectionMultiplexer.ConnectAsync(options);
	}

	[Theory]
	[InlineData(6379)]
	[InlineData(5672)]
	[InlineData(15672)]
	public void Compose_PublishesInfrastructureOnlyOnLoopback(int port)
	{
		string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "docker-compose.yml"));
		string mapping = Assert.Single(File.ReadLines(path), line => line.EndsWith($":{port}\""));
		Assert.Equal($"- \"127.0.0.1:{port}:{port}\"", mapping.Trim());
	}

	[Fact]
	public void State_IsNeitherReadyNorLive_BeforeTheFirstProbe_AndDrainingTurnsBothOff()
	{
		DependencyHealth health = new();
		Assert.False(health.IsReady);
		Assert.False(health.IsLiveAvailable);

		health.Report(postgres: true, redis: true, broker: true);
		Assert.True(health.IsReady);
		Assert.True(health.IsLiveAvailable);

		health.BeginDraining();
		Assert.False(health.IsReady);
		Assert.False(health.IsLiveAvailable);
		Assert.True(health.IsDraining);
	}

	[Fact]
	public async Task Probe_WithNoRedisAndNoBrokerConfigured_NeedsOnlyPostgres()
	{
		Monitor monitor = Create();

		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);

		Assert.True(monitor.Health.IsReady);
		Assert.True(monitor.Health.IsLiveAvailable);
	}

	[Fact]
	public async Task Probe_UnreachablePostgres_IsNotReady()
	{
		Monitor monitor = Create(postgresReachable: false);

		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);

		Assert.False(monitor.Health.IsReady);
	}

	[Fact]
	public async Task Probe_UnreachableRedis_KeepsReadiness_ButTheLivePathIsUnavailable()
	{
		await using ConnectionMultiplexer unreachable = await UnreachableRedisAsync();
		Monitor monitor = Create(redis: unreachable);

		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);

		Assert.True(monitor.Health.IsReady);
		Assert.False(monitor.Health.IsLiveAvailable);
	}

	[Fact]
	public async Task SignalRBackplane_UsesTheMultiplexerTheProbePings()
	{
		IConfiguration configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> { ["RedisConnection"] = "127.0.0.1:1,connectTimeout=200,connectRetry=0" })
			.Build();
		ServiceCollection services = new();
		services.AddLogging();
		services.AddCaching(configuration);
		services.AddServices(configuration);
		await using ServiceProvider provider = services.BuildServiceProvider();

		RedisOptions backplane = provider.GetRequiredService<IOptions<RedisOptions>>().Value;

		Assert.NotNull(backplane.ConnectionFactory);
		Assert.Same(provider.GetRequiredService<IConnectionMultiplexer>(), await backplane.ConnectionFactory(TextWriter.Null));
	}

	[Fact]
	public async Task Probe_ConfiguredBroker_IsLiveOnlyWhileTheConsumerIsConnected()
	{
		Monitor monitor = Create(brokerUri: "amqp://placeholder/");

		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);
		Assert.True(monitor.Health.IsReady);
		Assert.False(monitor.Health.IsLiveAvailable);

		monitor.Broker.IsConsumerConnected = true;
		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);
		Assert.True(monitor.Health.IsLiveAvailable);
	}

	[Fact]
	public async Task LosingTheLivePath_NotifiesLocalConnectionsOnce_WithDependencyUnavailable()
	{
		Monitor monitor = Create(brokerUri: "amqp://placeholder/");

		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);
		monitor.Broker.IsConsumerConnected = true;
		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);
		Assert.Empty(monitor.Drain.Notices);

		monitor.Broker.IsConsumerConnected = false;
		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);
		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);

		Assert.Equal([WireContracts.SessionControlReason.DependencyUnavailable], monitor.Drain.Notices);
	}

	[Fact]
	public async Task Draining_IsNotReportedAsADependencyOutage()
	{
		Monitor monitor = Create();
		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);

		monitor.Health.BeginDraining();
		await monitor.Probe.ProbeOnceAsync(CancellationToken.None);

		Assert.Empty(monitor.Drain.Notices);
	}

	private sealed class RecordingLifetime(List<string> order) : IHostApplicationLifetime
	{
		public CancellationToken ApplicationStarted => CancellationToken.None;
		public CancellationToken ApplicationStopping => CancellationToken.None;
		public CancellationToken ApplicationStopped => CancellationToken.None;
		public void StopApplication() => order.Add("stop-application");
	}

	private sealed class OrderedDrain(List<string> order, bool fail) : IConnectionDrain
	{
		public ConnectionCount Count() => new(0, 0, false);

		public async Task DrainReplicaAsync(CancellationToken ct = default)
		{
			await Task.Yield();
			order.Add("drain");
			if (fail)
			{
				throw new InvalidOperationException("simulated drain failure");
			}
		}

		public bool TryStartDrain(out int connections) => throw new NotSupportedException();

		public bool TryStartRebalance(int count, out int selected) => throw new NotSupportedException();

		public Task NotifyAllAsync(WireContracts.SessionControlReason reason) => throw new NotSupportedException();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StopRequest_TurnsReadinessOffBeforeReturning_DrainsBeforeStoppingTheHost_StopsEvenIfTheDrainFails_AndRunsOnce(bool drainFails)
	{
		List<string> order = [];
		DependencyHealth health = new();
		health.Report(postgres: true, redis: true, broker: true);
		ReplicaHostLifetime lifetime = new(new RecordingLifetime(order), new OrderedDrain(order, drainFails), health, NullLogger<ReplicaHostLifetime>.Instance);

		Task stop = lifetime.RequestStopAsync();
		Assert.False(health.IsReady);
		await stop;
		await lifetime.RequestStopAsync();

		Assert.Equal(["drain", "stop-application"], order);
	}
}
