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
/// is alone, draining or without a reachable Redis moves nothing.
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
		local replicas, connections = 0, 0
		for i = 1, #entries, 2 do
			local expiry, count = string.match(entries[i + 1], '^(%d+):(%d+)$')
			if expiry and tonumber(expiry) > now then
				replicas = replicas + 1
				connections = connections + tonumber(count)
			else
				redis.call('HDEL', KEYS[1], entries[i])
			end
		end
		return { replicas, connections }
		""";

	private readonly string _replicaId = Guid.NewGuid().ToString("N");
	private readonly RedisKey _key = $"{presence.Value.KeyPrefix}replicas";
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
			long[] totals = (long[])(await db.ScriptEvaluateAsync(
				PublishScript, [_key], [_replicaId, own.Connections, (long)(interval * MissedPasses).TotalMilliseconds]))!;

			int move = Math.Min(MoveCount(own.Connections, totals[0], totals[1]), own.Movable);
			if (move > 0)
			{
				// False only while another drain or rebalance runs; the next pass decides again.
				drain.TryStartRebalance(move, out _);
			}
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Connection rebalancing pass failed; the next one tries again.");
		}
	}

	private int MoveCount(int own, long replicas, long connections)
	{
		double average = (double)connections / replicas;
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
}
