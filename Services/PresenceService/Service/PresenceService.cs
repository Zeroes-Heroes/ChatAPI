using System.Globalization;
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
	/// </summary>
	public sealed class PresenceService(
		IOptions<PresenceOptions> options,
		TimeProvider timeProvider,
		ILogger<PresenceService> logger,
		IConnectionMultiplexer? redis = null) : IPresenceService
	{
		private const string UpsertScript = """
			local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', ARGV[3])
			if #expired > 0 then
				redis.call('ZREM', KEYS[1], unpack(expired))
				redis.call('HDEL', KEYS[2], unpack(expired))
			end
			redis.call('ZADD', KEYS[1], ARGV[2], ARGV[1])
			redis.call('PEXPIRE', KEYS[1], ARGV[4])
			redis.call('PEXPIRE', KEYS[2], ARGV[4])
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

		private readonly string _prefix = options.Value.KeyPrefix;
		private readonly long _ttlMs = (long)TimeSpan.FromSeconds(options.Value.TtlSeconds).TotalMilliseconds;

		public Task ConnectionOpenedAsync(LiveSessionConnection connection) =>
			UpsertAsync(connection, NowMs(), "open");

		public Task ConnectionClosedAsync(int userId, string deviceRegistrationId, string connectionId) =>
			TryWriteAsync(db => db.ScriptEvaluateAsync(
				RemoveScript, Keys(userId), [Member(deviceRegistrationId, connectionId)]), "close", connectionId);

		public async Task RenewAsync(IReadOnlyCollection<LiveSessionConnection> connections)
		{
			long nowMs = NowMs();
			await Task.WhenAll(connections.Select(connection => UpsertAsync(connection, nowMs, "renew")));
		}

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

			if (redis is null)
			{
				logger.LogWarning("Presence store is not configured; {Count} recipient(s) reported as unavailable.", candidates.Length);
				return candidates.ToDictionary(id => id, _ => PresenceState.Unavailable);
			}

			IDatabase db = redis.GetDatabase();
			long nowMs = NowMs();
			PresenceState[] results = await Task.WhenAll(candidates.Select(async id =>
			{
				try
				{
					long live = await db.SortedSetLengthAsync(UserKey(id), nowMs, double.PositiveInfinity, Exclude.Start);
					return live > 0 ? PresenceState.Online : PresenceState.Offline;
				}
				catch (Exception ex) when (IsStoreFailure(ex))
				{
					logger.LogWarning(ex, "Presence read failed for user {UserId}; reported as unavailable.", id);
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
			if (redis is null)
			{
				return PresenceState.Unavailable;
			}

			try
			{
				IDatabase db = redis.GetDatabase();
				Task<HashEntry[]> openChats = db.HashGetAllAsync(ChatKey(userId));
				Task<RedisValue[]> liveMembers = db.SortedSetRangeByScoreAsync(UserKey(userId), NowMs(), double.PositiveInfinity, Exclude.Start);
				await Task.WhenAll(openChats, liveMembers);

				HashSet<RedisValue> live = [.. liveMembers.Result];
				string chat = chatId.ToString(CultureInfo.InvariantCulture);
				return openChats.Result.Any(entry => (string?)entry.Value == chat && live.Contains(entry.Name))
					? PresenceState.Online
					: PresenceState.Offline;
			}
			catch (Exception ex) when (IsStoreFailure(ex))
			{
				logger.LogWarning(ex, "Chat presence read failed for user {UserId}; reported as unavailable.", userId);
				return PresenceState.Unavailable;
			}
		}

		private Task UpsertAsync(LiveSessionConnection connection, long nowMs, string operation) =>
			TryWriteAsync(db => db.ScriptEvaluateAsync(
				UpsertScript,
				Keys(connection.LegacyUserId),
				[Member(connection.DeviceRegistrationId, connection.ConnectionId), nowMs + _ttlMs, nowMs, _ttlMs]), operation, connection.ConnectionId);

		private async Task TryWriteAsync(Func<IDatabase, Task> write, string operation, string connectionId)
		{
			if (redis is null)
			{
				logger.LogWarning("Presence store is not configured; {Operation} for connection {ConnectionId} skipped.", operation, connectionId);
				return;
			}

			try
			{
				await write(redis.GetDatabase());
			}
			catch (Exception ex) when (IsStoreFailure(ex))
			{
				logger.LogWarning(ex, "Presence {Operation} for connection {ConnectionId} failed; renewal or expiry repairs the entry.", operation, connectionId);
			}
		}

		private static bool IsStoreFailure(Exception ex) => ex is RedisException or TimeoutException;

		private long NowMs() => timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

		private RedisKey UserKey(int userId) => $"{_prefix}u:{userId}";

		private RedisKey ChatKey(int userId) => $"{_prefix}u:{userId}:chat";

		private RedisKey[] Keys(int userId) => [UserKey(userId), ChatKey(userId)];

		private static RedisValue Member(string deviceRegistrationId, string connectionId) => $"{deviceRegistrationId}|{connectionId}";
	}
}
