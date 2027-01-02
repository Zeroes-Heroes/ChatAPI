using Database.Context;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Delivery;
using Services.Delivery.Interface;
using Services.Rollout.Interface;
using StackExchange.Redis;
using WireContracts = Services.Sync.Contracts;

namespace Services.Health.Service;

/// <summary>
/// Probes PostgreSQL, Redis and the broker consumer on a timer and reports them to
/// <see cref="DependencyHealth"/>. A dependency this deployment does not configure (no
/// <c>RedisConnection</c>, no <c>Delivery:ConnectionUri</c>) is not required. When the live path stops
/// being available, every local connection gets a best-effort <c>DependencyUnavailable</c> notice and
/// stays open: the client goes unavailable and backs off, and HTTP sync continues.
/// </summary>
public sealed class DependencyHealthMonitor(
	DependencyHealth health,
	IServiceScopeFactory scopeFactory,
	IDeliveryBroker broker,
	IOptions<DeliveryOptions> deliveryOptions,
	IOptions<HealthOptions> options,
	IConnectionDrain drain,
	ILogger<DependencyHealthMonitor> logger,
	IConnectionMultiplexer? redis = null) : BackgroundService
{
	private bool _wasLive;

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		TimeSpan interval = TimeSpan.FromSeconds(options.Value.ProbeIntervalSeconds);
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				await ProbeOnceAsync(stoppingToken);
				await Task.Delay(interval, stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
		}
	}

	public async Task ProbeOnceAsync(CancellationToken ct)
	{
		TimeSpan timeout = TimeSpan.FromSeconds(options.Value.ProbeTimeoutSeconds);
		bool[] results = await Task.WhenAll(ProbePostgresAsync(timeout, ct), ProbeRedisAsync(timeout));
		bool brokerHealthy = !deliveryOptions.Value.IsConfigured || broker.IsConsumerConnected;

		health.Report(results[0], results[1], brokerHealthy);

		bool live = health.IsLiveAvailable;
		if (_wasLive && !live && !health.IsDraining)
		{
			logger.LogWarning(
				"Live dependencies became unavailable (PostgreSQL {Postgres}, Redis {Redis}, broker consumer {Broker}); notifying local connections.",
				results[0], results[1], brokerHealthy);
			await drain.NotifyAllAsync(WireContracts.SessionControlReason.DependencyUnavailable);
		}

		_wasLive = live;
	}

	private async Task<bool> ProbePostgresAsync(TimeSpan timeout, CancellationToken ct)
	{
		using CancellationTokenSource bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
		bound.CancelAfter(timeout);
		try
		{
			await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
			return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.CanConnectAsync(bound.Token);
		}
		catch (Exception ex) when (!ct.IsCancellationRequested)
		{
			logger.LogWarning(ex, "PostgreSQL health probe failed.");
			return false;
		}
	}

	private async Task<bool> ProbeRedisAsync(TimeSpan timeout)
	{
		if (redis is null)
		{
			return true;
		}

		try
		{
			await redis.GetDatabase().PingAsync().WaitAsync(timeout);
			return true;
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "Redis health probe failed.");
			return false;
		}
	}
}
