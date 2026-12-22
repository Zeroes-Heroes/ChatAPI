using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.Presence;
using Services.Presence.Models;
using Services.Presence.Service;
using Services.Sessions.Models;
using StackExchange.Redis;
using Xunit;

namespace SessionTests;

/// <summary>Runs only when <c>SESSIONTESTS_REDIS</c> names a Redis (StackExchange.Redis connection string).</summary>
public sealed class RedisFactAttribute : FactAttribute
{
	public const string EnvironmentVariable = "SESSIONTESTS_REDIS";

	public RedisFactAttribute()
	{
		if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable)))
		{
			Skip = $"{EnvironmentVariable} is not set.";
		}
	}
}

/// <summary>
/// Expiry is decided by the Redis server clock, so the expiry tests wait real time against a TTL of a few
/// seconds. Every run writes under its own unique key prefix with a short key TTL and, at the end,
/// removes exactly the keys it created - nothing else on the shared Redis.
/// </summary>
public sealed class PresenceServiceTests : IAsyncLifetime
{
	private const int TtlSeconds = 30;
	private const int ShortTtlSeconds = 2;

	private readonly string _prefix = $"sessiontests:presence:{Guid.NewGuid():N}:";
	private readonly HashSet<int> _usedUserIds = [];
	private ConnectionMultiplexer? _redis;
	private bool _wroteToRedis;

	public async Task InitializeAsync()
	{
		string? connection = Environment.GetEnvironmentVariable(RedisFactAttribute.EnvironmentVariable);
		if (!string.IsNullOrWhiteSpace(connection))
		{
			_redis = await ConnectionMultiplexer.ConnectAsync(connection);
		}
	}

	public async Task DisposeAsync()
	{
		if (_redis is null)
		{
			return;
		}

		if (_wroteToRedis)
		{
			IDatabase db = _redis.GetDatabase();
			foreach (int userId in _usedUserIds)
			{
				await db.KeyDeleteAsync([(RedisKey)$"{_prefix}u:{{{userId}}}", (RedisKey)$"{_prefix}u:{{{userId}}}:chat"]);
			}
		}

		await _redis.DisposeAsync();
	}

	private PresenceService Service(IConnectionMultiplexer? redis, int ttlSeconds = TtlSeconds) => new(
		Options.Create(new PresenceOptions { KeyPrefix = _prefix, TtlSeconds = ttlSeconds }),
		NullLogger<PresenceService>.Instance,
		redis);

	private PresenceService Live(int ttlSeconds = TtlSeconds)
	{
		_wroteToRedis = true;
		return Service(_redis ?? throw new InvalidOperationException("Redis is not configured."), ttlSeconds);
	}

	private static Task<ConnectionMultiplexer> UnreachableAsync()
	{
		ConfigurationOptions options = ConfigurationOptions.Parse("127.0.0.1:1,abortConnect=false,connectTimeout=200,connectRetry=0");
		options.BacklogPolicy = BacklogPolicy.FailFast;
		return ConnectionMultiplexer.ConnectAsync(options);
	}

	private LiveSessionConnection Connection(int userId, string deviceId, string connectionId)
	{
		_usedUserIds.Add(userId);
		return new(connectionId, "acct", "sess", deviceId, userId, 1, DateTimeOffset.MaxValue, DateTimeOffset.UtcNow, () => { });
	}

	private static async Task<PresenceState> StateOf(PresenceService presence, int userId) =>
		(await presence.GetRecipientPresenceAsync([userId]))[userId];

	[Fact]
	public async Task UnreachableStore_WritesDoNotThrow_AndReadsReportUnavailableNeverOffline()
	{
		await using ConnectionMultiplexer unreachable = await UnreachableAsync();
		PresenceService presence = Service(unreachable);
		LiveSessionConnection connection = Connection(1, "dev-1", "conn-1");

		await presence.ConnectionOpenedAsync(connection);
		await presence.RenewAsync([connection]);
		await presence.ChatEnteredAsync(1, "dev-1", "conn-1", 7);
		await presence.ChatExitedAsync(1, "dev-1", "conn-1", 7);
		await presence.ConnectionClosedAsync(1, "dev-1", "conn-1");

		IReadOnlyDictionary<int, PresenceState> states = await presence.GetRecipientPresenceAsync([1, 2]);
		Assert.Equal(PresenceState.Unavailable, states[1]);
		Assert.Equal(PresenceState.Unavailable, states[2]);
		Assert.Equal(PresenceState.Unavailable, await presence.GetChatPresenceAsync(1, 7));
	}

	[Fact]
	public async Task UnconfiguredStore_ReportsUnavailable()
	{
		PresenceService presence = Service(null);

		await presence.ConnectionOpenedAsync(Connection(1, "dev-1", "conn-1"));

		Assert.Equal(PresenceState.Unavailable, await StateOf(presence, 1));
		Assert.Equal(PresenceState.Unavailable, await presence.GetChatPresenceAsync(1, 7));
	}

	[Fact]
	public async Task RecipientPresence_LeavesOutTheSkippedUser_WithoutTouchingTheStore()
	{
		IReadOnlyDictionary<int, PresenceState> states = await Service(null).GetRecipientPresenceAsync([9, 9], skipUserId: 9);

		Assert.Empty(states);
	}

	[RedisFact]
	public async Task TwoDevices_OneDisconnecting_KeepsTheUserOnline_UntilBothAreGone()
	{
		PresenceService presence = Live();
		await presence.ConnectionOpenedAsync(Connection(1, "dev-a", "conn-a"));
		await presence.ConnectionOpenedAsync(Connection(1, "dev-b", "conn-b"));

		await presence.ConnectionClosedAsync(1, "dev-a", "conn-a");
		Assert.Equal(PresenceState.Online, await StateOf(presence, 1));

		await presence.ConnectionClosedAsync(1, "dev-b", "conn-b");
		Assert.Equal(PresenceState.Offline, await StateOf(presence, 1));
	}

	[RedisFact]
	public async Task TwoConnectionsOfOneDevice_OneDisconnecting_KeepsTheUserOnline()
	{
		PresenceService presence = Live();
		await presence.ConnectionOpenedAsync(Connection(1, "dev-a", "conn-1"));
		await presence.ConnectionOpenedAsync(Connection(1, "dev-a", "conn-2"));

		await presence.ConnectionClosedAsync(1, "dev-a", "conn-1");

		Assert.Equal(PresenceState.Online, await StateOf(presence, 1));
	}

	[RedisFact]
	public async Task ClosingAnUnknownOrForeignConnection_RemovesNothingElse()
	{
		PresenceService presence = Live();
		await presence.ConnectionOpenedAsync(Connection(1, "dev-a", "conn-a"));
		Connection(2, "dev-x", "conn-x");

		await presence.ConnectionClosedAsync(1, "dev-a", "conn-unknown");
		await presence.ConnectionClosedAsync(1, "dev-other", "conn-a");
		await presence.ConnectionClosedAsync(2, "dev-a", "conn-a");

		Assert.Equal(PresenceState.Online, await StateOf(presence, 1));
	}

	[RedisFact]
	public async Task WithoutRenewal_AConnectionExpires_AndRenewalExtendsIt()
	{
		PresenceService presence = Live(ShortTtlSeconds);
		LiveSessionConnection renewed = Connection(1, "dev-a", "conn-a");
		LiveSessionConnection abandoned = Connection(2, "dev-b", "conn-b");
		await presence.ConnectionOpenedAsync(renewed);
		await presence.ConnectionOpenedAsync(abandoned);

		await Task.Delay(TimeSpan.FromSeconds(ShortTtlSeconds * 0.6));
		await presence.RenewAsync([renewed]);
		await Task.Delay(TimeSpan.FromSeconds(ShortTtlSeconds * 0.6));

		Assert.Equal(PresenceState.Online, await StateOf(presence, 1));
		Assert.Equal(PresenceState.Offline, await StateOf(presence, 2));
	}

	[RedisFact]
	public async Task AConnectWriteDuringAnOutage_IsRepairedByTheNextRenewal()
	{
		await using ConnectionMultiplexer unreachable = await UnreachableAsync();
		LiveSessionConnection connection = Connection(1, "dev-a", "conn-a");

		await Service(unreachable).ConnectionOpenedAsync(connection);
		PresenceService presence = Live();
		Assert.Equal(PresenceState.Offline, await StateOf(presence, 1));

		await presence.RenewAsync([connection]);
		Assert.Equal(PresenceState.Online, await StateOf(presence, 1));
	}

	[RedisFact]
	public async Task ARenewalLandingAfterTheDisconnect_IsUndoneByTheSecondRemoval()
	{
		PresenceService presence = Live();
		LiveSessionConnection connection = Connection(1, "dev-a", "conn-a");
		await presence.ConnectionOpenedAsync(connection);

		await presence.ConnectionClosedAsync(1, "dev-a", "conn-a");
		await presence.RenewAsync([connection]);
		Assert.Equal(PresenceState.Online, await StateOf(presence, 1));
		await presence.ConnectionClosedAsync(1, "dev-a", "conn-a");

		Assert.Equal(PresenceState.Offline, await StateOf(presence, 1));
	}

	[RedisFact]
	public async Task ChatPresence_IsPerConnection()
	{
		PresenceService presence = Live();
		await presence.ConnectionOpenedAsync(Connection(1, "dev-a", "conn-a"));
		await presence.ConnectionOpenedAsync(Connection(1, "dev-b", "conn-b"));
		await presence.ChatEnteredAsync(1, "dev-a", "conn-a", 10);
		await presence.ChatEnteredAsync(1, "dev-b", "conn-b", 20);

		await presence.ChatExitedAsync(1, "dev-a", "conn-a", 20);
		Assert.Equal(PresenceState.Online, await presence.GetChatPresenceAsync(1, 10));

		await presence.ChatExitedAsync(1, "dev-a", "conn-a", 10);
		Assert.Equal(PresenceState.Offline, await presence.GetChatPresenceAsync(1, 10));
		Assert.Equal(PresenceState.Online, await presence.GetChatPresenceAsync(1, 20));

		await presence.ConnectionClosedAsync(1, "dev-b", "conn-b");
		Assert.Equal(PresenceState.Offline, await presence.GetChatPresenceAsync(1, 20));
	}

	[RedisFact]
	public async Task ChatPresence_OfAnExpiredConnection_IsNotCounted()
	{
		PresenceService presence = Live(ShortTtlSeconds);
		await presence.ConnectionOpenedAsync(Connection(1, "dev-a", "conn-a"));
		await presence.ChatEnteredAsync(1, "dev-a", "conn-a", 10);

		await Task.Delay(TimeSpan.FromSeconds(ShortTtlSeconds * 0.6));
		await presence.ConnectionOpenedAsync(Connection(1, "dev-b", "conn-b"));
		await Task.Delay(TimeSpan.FromSeconds(ShortTtlSeconds * 0.6));

		Assert.Equal(PresenceState.Online, await StateOf(presence, 1));
		Assert.Equal(PresenceState.Offline, await presence.GetChatPresenceAsync(1, 10));
	}

	[RedisFact]
	public async Task BatchRead_ReportsEachUser_AndSkipsTheSender()
	{
		PresenceService presence = Live();
		await presence.ConnectionOpenedAsync(Connection(1, "dev-a", "conn-a"));
		await presence.ConnectionOpenedAsync(Connection(3, "dev-c", "conn-c"));
		Connection(2, "dev-b", "unused");

		IReadOnlyDictionary<int, PresenceState> states = await presence.GetRecipientPresenceAsync([1, 2, 3], skipUserId: 3);

		Assert.Equal(2, states.Count);
		Assert.Equal(PresenceState.Online, states[1]);
		Assert.Equal(PresenceState.Offline, states[2]);
	}
}
