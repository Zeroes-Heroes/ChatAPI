using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Health.Interface;
using Services.Presence;
using Services.Rollout.Interface;
using Services.Rollout.Models;
using StackExchange.Redis;

namespace Services.Rollout.Service;

/// <summary>
/// Lets established connections move to replicas added later. Every pass publishes this replica's
/// connection count in the shared Redis and, when it holds clearly more than the average of the replicas
/// in rotation, moves a bounded part of the excess through <see cref="IConnectionDrain"/>. A replica that
/// is alone, draining or without a reachable Redis moves nothing, and one the balancer sends nothing to is
/// left out of the average.
/// </summary>
public sealed class ConnectionRebalancer(
	IConnectionDrain drain,
	IDependencyHealth health,
	IOptions<RolloutOptions> options,
	IOptions<PresenceOptions> presence,
	TimeProvider timeProvider,
	ILogger<ConnectionRebalancer> logger,
	IConnectionMultiplexer? redis = null) : BackgroundService
{
	/// <summary>A replica leaves the average after missing this many passes.</summary>
	private const int MissedPasses = 3;

	/// <summary>
	/// A replica below the average leaves it after this many moves without a new connection of its own. More
	/// than one, because the balancer starts routing to an added replica some time after it is ready.
	/// </summary>
	private const int UnansweredMoves = 3;

	/// <summary>Part of the average an excess must reach, and part of the own connections one pass may move, when larger than the configured minimum.</summary>
	private const double RelativeShare = 0.1;

	/// <summary>
	/// One hash field per replica, "{expiry unix ms}:{connections}". Expiry uses the Redis clock, so a
	/// replica with a skewed clock cannot expire another one.
	/// </summary>
	private const string PublishScript = """
		local t = redis.call('TIME')
		local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
		redis.call('HSET', KEYS[1], ARGV[1], string.format('%d', now + tonumber(ARGV[3])) .. ':' .. ARGV[2])
		redis.call('PEXPIRE', KEYS[1], ARGV[3])
		local entries = redis.call('HGETALL', KEYS[1])
		local counts = {}
		for i = 1, #entries, 2 do
			local expiry, count = string.match(entries[i + 1], '^(%d+):(%d+)$')
			if expiry and tonumber(expiry) > now then
				counts[#counts + 1] = entries[i]
				counts[#counts + 1] = count
			else
				redis.call('HDEL', KEYS[1], entries[i])
			end
		end
		return counts
		""";

	private readonly string _replicaId = Guid.NewGuid().ToString("N");
	private readonly RedisKey _key = $"{presence.Value.KeyPrefix}replicas";
	private readonly Dictionary<string, Unanswered> _unanswered = [];
	private bool _published;

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		if (redis is null || options.Value.RebalanceIntervalSeconds <= 0)
		{
			return;
		}

		TimeSpan interval = TimeSpan.FromSeconds(options.Value.RebalanceIntervalSeconds);
		try
		{
			while (true)
			{
				await PassAsync(redis.GetDatabase(), interval);
				await Task.Delay(interval, timeProvider, stoppingToken);
			}
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
		}

		await WithdrawAsync(redis.GetDatabase());
	}

	private async Task PassAsync(IDatabase db, TimeSpan interval)
	{
		if (!health.IsReady)
		{
			await WithdrawAsync(db);
			return;
		}

		try
		{
			ConnectionCount own = drain.Count();
			_published = true;
			RedisValue[] published = (RedisValue[])(await db.ScriptEvaluateAsync(
				PublishScript, [_key], [_replicaId, own.Connections, (long)(interval * MissedPasses).TotalMilliseconds]))!;
			Dictionary<string, long> others = published.Chunk(2)
				.Where(entry => entry[0] != _replicaId)
				.ToDictionary(entry => entry[0].ToString(), entry => (long)entry[1]);

			ForgetAnswered(others);
			double average = others
				.Where(other => !_unanswered.TryGetValue(other.Key, out Unanswered waiting) || waiting.Moves < UnansweredMoves)
				.Select(other => other.Value)
				.Append(own.Connections)
				.Average();

			int move = Math.Min(MoveCount(own.Connections, average), own.Movable);
			// False only while another drain or rebalance runs; the next pass decides again.
			if (move > 0 && drain.TryStartRebalance(move, out int selected) && selected > 0)
			{
				ExpectAnswers(others, average);
			}
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Connection rebalancing pass failed; the next one tries again.");
		}
	}

	/// <summary>A count above the lowest one seen since the first unanswered move means a new connection arrived.</summary>
	private void ForgetAnswered(Dictionary<string, long> others)
	{
		foreach ((string id, Unanswered waiting) in _unanswered.ToArray())
		{
			if (!others.TryGetValue(id, out long count) || count > waiting.Lowest)
			{
				_unanswered.Remove(id);
			}
			else
			{
				_unanswered[id] = waiting with { Lowest = count };
			}
		}
	}

	private void ExpectAnswers(Dictionary<string, long> others, double average)
	{
		foreach ((string id, long count) in others.Where(other => other.Value < average))
		{
			_unanswered[id] = new Unanswered(count, _unanswered.GetValueOrDefault(id).Moves + 1);
		}
	}

	private int MoveCount(int own, double average)
	{
		double excess = own - average;
		if (excess < Math.Max(options.Value.RebalanceMinExcess, average * RelativeShare))
		{
			return 0;
		}

		return (int)Math.Min(excess, Math.Max(options.Value.PortionSize, own * RelativeShare));
	}

	private async Task WithdrawAsync(IDatabase db)
	{
		if (!_published)
		{
			return;
		}

		try
		{
			await db.HashDeleteAsync(_key, _replicaId);
			_published = false;
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Withdrawing this replica's connection count failed; it expires on its own.");
		}
	}

	/// <param name="Lowest">The replica's lowest published count since the first of these moves.</param>
	/// <param name="Moves">Moves from this replica since the other one last gained a connection.</param>
	private readonly record struct Unanswered(long Lowest, int Moves);
}
