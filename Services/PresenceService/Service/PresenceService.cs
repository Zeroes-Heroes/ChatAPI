using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Presence.Interface;
using Services.Presence.Models;
using Services.Sessions.Models;
using StackExchange.Redis;

namespace Services.Presence.Service
{
	/// <summary>
	/// Per user one sorted set of <c>{deviceRegistrationId}|{connectionId}</c> members scored by their
	/// expiry (unix ms), and one hash of the same members to the legacy chat each connection has open.
	/// Both keys carry an EXPIRE as well, so a user whose every replica died disappears on its own.
	/// Scores are taken from the Redis server clock inside each script, so a replica whose own clock is
	/// skewed cannot expire another replica's live members. The user id is the key's hash tag, so both
	/// keys of one user share a cluster slot.
	/// </summary>
	public sealed class PresenceService : IPresenceService
	{
		private const string NowMs = """
			local t = redis.call('TIME')
			local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
			""";

		private const string UpsertScript = NowMs + """
			local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', string.format('%d', now))
			if #expired > 0 then
				redis.call('ZREM', KEYS[1], unpack(expired))
				redis.call('HDEL', KEYS[2], unpack(expired))
			end
			redis.call('ZADD', KEYS[1], string.format('%d', now + tonumber(ARGV[2])), ARGV[1])
			redis.call('PEXPIRE', KEYS[1], ARGV[2])
			redis.call('PEXPIRE', KEYS[2], ARGV[2])
			return 1
			""";

		private const string RemoveScript = """
			redis.call('ZREM', KEYS[1], ARGV[1])
			redis.call('HDEL', KEYS[2], ARGV[1])
			return 1
			""";

		private const string ChatEnteredScript = """
			redis.call('HSET', KEYS[2], ARGV[1], ARGV[2])
			redis.call('PEXPIRE', KEYS[2], ARGV[3])
			return 1
			""";

		private const string ChatExitedScript = """
			if redis.call('HGET', KEYS[2], ARGV[1]) == ARGV[2] then
				redis.call('HDEL', KEYS[2], ARGV[1])
			end
			return 1
			""";

		private const string LiveCountScript = NowMs + """
			return redis.call('ZCOUNT', KEYS[1], string.format('(%d', now), '+inf')
			""";

		private const string ChatOpenScript = NowMs + """
			local open = redis.call('HGETALL', KEYS[2])
			for i = 1, #open, 2 do
				if open[i + 1] == ARGV[1] then
					local score = redis.call('ZSCORE', KEYS[1], open[i])
					if score and tonumber(score) > now then
						return 1
					end
				end
			end
			return 0
			""";

		private readonly ILogger<PresenceService> _logger;
		private readonly IConnectionMultiplexer? _redis;
		private readonly string _prefix;
		private readonly long _ttlMs;

		public PresenceService(IOptions<PresenceOptions> options, ILogger<PresenceService> logger, IConnectionMultiplexer? redis = null)
		{
			_logger = logger;
			_redis = redis;
			_prefix = options.Value.KeyPrefix;
			_ttlMs = (long)TimeSpan.FromSeconds(options.Value.TtlSeconds).TotalMilliseconds;

			if (redis is not null)
			{
				redis.ConnectionRestored += OnConnectionRestored;
			}
		}

		public event Action? StoreReconnected;

		public Task ConnectionOpenedAsync(LiveSessionConnection connection) => UpsertAsync(connection, "open");

		public Task ConnectionClosedAsync(int userId, string deviceRegistrationId, string connectionId) =>
			TryWriteAsync(db => db.ScriptEvaluateAsync(
				RemoveScript, Keys(userId), [Member(deviceRegistrationId, connectionId)]), "close", connectionId);

		public Task RenewAsync(IReadOnlyCollection<LiveSessionConnection> connections) =>
			Task.WhenAll(connections.Select(connection => UpsertAsync(connection, "renew")));

		public Task ChatEnteredAsync(int userId, string deviceRegistrationId, string connectionId, int chatId) =>
			TryWriteAsync(db => db.ScriptEvaluateAsync(
				ChatEnteredScript, Keys(userId), [Member(deviceRegistrationId, connectionId), chatId, _ttlMs]), "chat-entered", connectionId);

		public Task ChatExitedAsync(int userId, string deviceRegistrationId, string connectionId, int chatId) =>
			TryWriteAsync(db => db.ScriptEvaluateAsync(
				ChatExitedScript, Keys(userId), [Member(deviceRegistrationId, connectionId), chatId]), "chat-exited", connectionId);

		public async Task<IReadOnlyDictionary<int, PresenceState>> GetRecipientPresenceAsync(IReadOnlyCollection<int> userIds, int? skipUserId = null)
		{
			int[] candidates = [.. userIds.Where(id => id != skipUserId).Distinct()];
			Dictionary<int, PresenceState> states = [];
			if (candidates.Length == 0)
			{
				return states;
			}

			if (_redis is null)
			{
				_logger.LogWarning("Presence store is not configured; {Count} recipient(s) reported as unavailable.", candidates.Length);
				return candidates.ToDictionary(id => id, _ => PresenceState.Unavailable);
			}

			IDatabase db = _redis.GetDatabase();
			PresenceState[] results = await Task.WhenAll(candidates.Select(async id =>
			{
				try
				{
					long live = (long)await db.ScriptEvaluateAsync(LiveCountScript, [UserKey(id)]);
					return live > 0 ? PresenceState.Online : PresenceState.Offline;
				}
				catch (Exception ex) when (IsStoreFailure(ex))
				{
					_logger.LogWarning(ex, "Presence read failed for user {UserId}; reported as unavailable.", id);
					return PresenceState.Unavailable;
				}
			}));

			for (int i = 0; i < candidates.Length; i++)
			{
				states[candidates[i]] = results[i];
			}

			return states;
		}

		public async Task<PresenceState> GetChatPresenceAsync(int userId, int chatId)
		{
			if (_redis is null)
			{
				return PresenceState.Unavailable;
			}

			try
			{
				long open = (long)await _redis.GetDatabase().ScriptEvaluateAsync(ChatOpenScript, Keys(userId), [chatId]);
				return open > 0 ? PresenceState.Online : PresenceState.Offline;
			}
			catch (Exception ex) when (IsStoreFailure(ex))
			{
				_logger.LogWarning(ex, "Chat presence read failed for user {UserId}; reported as unavailable.", userId);
				return PresenceState.Unavailable;
			}
		}

		private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e)
		{
			if (e.ConnectionType == ConnectionType.Interactive)
			{
				StoreReconnected?.Invoke();
			}
		}

		private Task UpsertAsync(LiveSessionConnection connection, string operation) =>
			TryWriteAsync(db => db.ScriptEvaluateAsync(
				UpsertScript,
				Keys(connection.LegacyUserId),
				[Member(connection.DeviceRegistrationId, connection.ConnectionId), _ttlMs]), operation, connection.ConnectionId);

		private async Task TryWriteAsync(Func<IDatabase, Task> write, string operation, string connectionId)
		{
			if (_redis is null)
			{
				_logger.LogWarning("Presence store is not configured; {Operation} for connection {ConnectionId} skipped.", operation, connectionId);
				return;
			}

			try
			{
				await write(_redis.GetDatabase());
			}
			catch (Exception ex) when (IsStoreFailure(ex))
			{
				_logger.LogWarning(ex, "Presence {Operation} for connection {ConnectionId} failed; renewal or expiry repairs the entry.", operation, connectionId);
			}
		}

		private static bool IsStoreFailure(Exception ex) => ex is RedisException or TimeoutException;

		private RedisKey UserKey(int userId) => $"{_prefix}u:{{{userId}}}";

		private RedisKey ChatKey(int userId) => $"{_prefix}u:{{{userId}}}:chat";

		private RedisKey[] Keys(int userId) => [UserKey(userId), ChatKey(userId)];

		private static RedisValue Member(string deviceRegistrationId, string connectionId) => $"{deviceRegistrationId}|{connectionId}";
	}
}
