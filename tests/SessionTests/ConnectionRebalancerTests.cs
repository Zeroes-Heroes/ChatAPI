using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Services.Extensions;
using Services.Health.Service;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using StackExchange.Redis;
using Xunit;

namespace SessionTests;

/// <summary>
/// Automatic rebalancing between replicas built from the production registrations over a real Redis.
/// Only the background workers of the rollout module run. A moved connection goes to the routed replica
/// with the fewest connections, as the balancer sends it. Every test has its own key prefix and removes its
/// own key.
/// </summary>
public sealed class ConnectionRebalancerTests : IAsyncLifetime
{
	private const int PortionSize = 5;
	private static readonly TimeSpan SeveralPasses = TimeSpan.FromSeconds(4);

	private readonly string _prefix = $"sessiontests:rebalance:{Guid.NewGuid():N}:";
	private readonly List<Replica> _replicas = [];
	private readonly ConcurrentQueue<(DateTime AtUtc, string ConnectionId)> _moved = new();
	private int _created;

	public Task InitializeAsync() => Task.CompletedTask;

	public async Task DisposeAsync()
	{
		foreach (Replica replica in _replicas)
		{
			await replica.StopAsync();
		}

		if (Environment.GetEnvironmentVariable(RedisFactAttribute.EnvironmentVariable) is string connection && connection.Length > 0)
		{
			await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(connection);
			await redis.GetDatabase().KeyDeleteAsync($"{_prefix}replicas");
		}
	}

	[RedisFact]
	public async Task AddedReplica_TakesOverEstablishedConnections_InLimitedPortions_WithoutAnyRequest()
	{
		Replica busy = await StartAsync();
		Connect(busy, 40);
		Replica added = await StartAsync();

		await WaitForAsync(() => added.Count >= 15);
		await Task.Delay(SeveralPasses);

		Assert.Equal(40, busy.Count + added.Count);
		// 25 and 15: the rest is below the least excess worth a reconnect.
		Assert.Equal(25, busy.Count);
		Assert.Equal(_moved.Count, _moved.Select(m => m.ConnectionId).Distinct().Count());
		(DateTime AtUtc, string ConnectionId)[] moves = [.. _moved];
		Assert.All(moves, move => Assert.InRange(
			moves.Count(m => m.AtUtc >= move.AtUtc && m.AtUtc < move.AtUtc.AddMilliseconds(300)), 1, PortionSize));
	}

	[RedisFact]
	public async Task ReplicaTheBalancerDoesNotRouteTo_StopsCausingMoves_AndTakesItsPartOnceItIsRoutedTo()
	{
		Replica busy = await StartAsync(minConnectionAgeSeconds: 1);
		Connect(busy, 40);
		Replica unrouted = await StartAsync(minConnectionAgeSeconds: 1, routed: false);

		await WaitForAsync(() => _moved.Count >= 3 * PortionSize);
		await Task.Delay(SeveralPasses);

		Assert.Equal(3 * PortionSize, _moved.Count);
		Assert.Equal((40, 0), (busy.Count, unrouted.Count));

		unrouted.Routed = true;
		Connect(unrouted, 1);
		await WaitForAsync(() => unrouted.Count >= 11);
		await Task.Delay(SeveralPasses);

		Assert.Equal(41, busy.Count + unrouted.Count);
		Assert.InRange(busy.Count - unrouted.Count, 0, 20);
	}

	[RedisFact]
	public async Task ReplicaTheBalancerDoesNotRouteTo_DoesNotKeepARealNewOneFromTakingItsPart()
	{
		Replica busy = await StartAsync();
		Connect(busy, 60);
		Replica unrouted = await StartAsync(routed: false);
		await WaitForAsync(() => _moved.Count >= 3 * PortionSize);
		await Task.Delay(SeveralPasses);
		// A tenth of 60 is more than the configured portion.
		Assert.Equal(3 * 6, _moved.Count);

		Replica added = await StartAsync();
		await WaitForAsync(() => added.Count >= 20);
		await Task.Delay(SeveralPasses);

		Assert.Equal(0, unrouted.Count);
		Assert.Equal(60, busy.Count + added.Count);
		Assert.InRange(busy.Count - added.Count, 0, 20);
	}

	[RedisFact]
	public async Task SingleReplica_KeepsEveryConnection_AlsoAfterTheOtherOneLeft()
	{
		Replica other = await StartAsync();
		Replica only = await StartAsync();
		await Task.Delay(TimeSpan.FromSeconds(2));
		await other.StopAsync();

		Connect(only, 40);
		await Task.Delay(SeveralPasses);

		Assert.Equal(40, only.Count);
	}

	[RedisFact]
	public async Task DrainingReplica_IsNotATarget()
	{
		Replica busy = await StartAsync();
		Replica draining = await StartAsync();
		await Task.Delay(TimeSpan.FromSeconds(2));
		draining.Services.GetRequiredService<DependencyHealth>().BeginDraining();
		await Task.Delay(TimeSpan.FromSeconds(2));

		Connect(busy, 40);
		await Task.Delay(SeveralPasses);

		Assert.Equal(40, busy.Count);
	}

	[RedisFact]
	public async Task YoungConnections_AndASmallExcess_StayWhereTheyAre()
	{
		Replica busy = await StartAsync();
		await StartAsync();
		Connect(busy, 10);
		await Task.Delay(SeveralPasses);
		Assert.Equal(10, busy.Count);

		Connect(busy, 40, age: TimeSpan.FromSeconds(1));
		await WaitForAsync(() => busy.Count == 40);
		await Task.Delay(SeveralPasses);

		// Only the ten old ones were movable.
		Assert.Equal(40, busy.Count);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("127.0.0.1:1,abortConnect=false,connectTimeout=200,connectRetry=0,syncTimeout=200,asyncTimeout=200")]
	public async Task WithoutAReachableRedis_NothingMoves_AndTheWorkerDoesNotFail(string? redis)
	{
		Replica replica = await StartAsync(redis);
		Connect(replica, 40);
		await Task.Delay(SeveralPasses);

		Assert.Equal(40, replica.Count);
		Assert.False(Assert.IsAssignableFrom<BackgroundService>(Assert.Single(replica.Workers)).ExecuteTask!.IsFaulted);
	}

	private Task<Replica> StartAsync(int minConnectionAgeSeconds = 300, bool routed = true) =>
		StartAsync(Environment.GetEnvironmentVariable(RedisFactAttribute.EnvironmentVariable), minConnectionAgeSeconds, routed);

	private async Task<Replica> StartAsync(string? redis, int minConnectionAgeSeconds = 300, bool routed = true)
	{
		IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
		{
			["RedisConnection"] = redis,
			["Presence:KeyPrefix"] = _prefix,
			["Rollout:RebalanceIntervalSeconds"] = "1",
			["Rollout:PortionSize"] = PortionSize.ToString(),
			["Rollout:MinConnectionAgeSeconds"] = minConnectionAgeSeconds.ToString(),
		}).Build();
		ServiceCollection services = new();
		services.AddSingleton(configuration).AddLogging(logging => logging.ClearProviders());
		services.ConfigureAppSettings(configuration).AddCaching(configuration).AddServices(configuration);
		foreach (ServiceDescriptor worker in services
			.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Namespace != "Services.Rollout.Service")
			.ToArray())
		{
			services.Remove(worker);
		}

		Replica replica = new(services.BuildServiceProvider()) { Routed = routed };
		_replicas.Add(replica);
		replica.Services.GetRequiredService<DependencyHealth>().Report(postgres: true, redis: true, broker: true);
		foreach (IHostedService worker in replica.Workers)
		{
			await worker.StartAsync(CancellationToken.None);
		}

		return replica;
	}

	private void Connect(Replica replica, int count, TimeSpan? age = null)
	{
		for (int i = 0; i < count; i++)
		{
			Connect(replica, DateTimeOffset.UtcNow - (age ?? TimeSpan.FromMinutes(10)));
		}
	}

	private void Connect(Replica replica, DateTimeOffset connectedAtUtc)
	{
		string id = $"rebalance-{Guid.NewGuid():N}-{Interlocked.Increment(ref _created)}";
		replica.Registry.Register(new LiveSessionConnection(
			id, "acct", $"sess-{id}", "dev", 1, 1, DateTimeOffset.UtcNow.AddHours(1), connectedAtUtc,
			() =>
			{
				_moved.Enqueue((DateTime.UtcNow, id));
				replica.Registry.Unregister(id);
				lock (_moved)
				{
					Connect(_replicas.Where(r => r.Routed && !r.Stopped).MinBy(r => r.Count)!, DateTimeOffset.UtcNow);
				}
			}));
	}

	/// <summary>Returns when the condition holds or the time is up; the caller asserts the outcome.</summary>
	private static async Task WaitForAsync(Func<bool> condition)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(20);
		while (!condition() && DateTime.UtcNow < deadline)
		{
			await Task.Delay(50);
		}
	}

	private sealed class Replica(ServiceProvider services)
	{
		public ServiceProvider Services => services;

		public IReadOnlyList<IHostedService> Workers { get; } = [.. services.GetServices<IHostedService>()];

		public ISessionConnectionRegistry Registry { get; } = services.GetRequiredService<ISessionConnectionRegistry>();

		public int Count => Registry.Snapshot().Count;

		public bool Routed { get; set; }

		public bool Stopped { get; private set; }

		public async Task StopAsync()
		{
			if (Stopped)
			{
				return;
			}

			Stopped = true;
			foreach (IHostedService worker in Workers)
			{
				await worker.StopAsync(CancellationToken.None);
			}

			await services.DisposeAsync();
		}
	}
}
