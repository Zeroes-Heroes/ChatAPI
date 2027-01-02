namespace Services.Health.Interface;

/// <summary>
/// This replica's view of its dependencies, refreshed by <see cref="Service.DependencyHealthMonitor"/>.
/// Readiness (whether the balancer may route here) needs PostgreSQL alone, because HTTP sync keeps
/// working while the socket path is unavailable. Redis and the RabbitMQ consumer, when configured, are
/// required only by the live path: LiveReady and the handshake/Check answers.
/// </summary>
public interface IDependencyHealth
{
	/// <summary>PostgreSQL reachable and this replica not draining.</summary>
	bool IsReady { get; }

	/// <summary>Every configured live dependency (Redis, the broker consumer) healthy and this replica not draining.</summary>
	bool IsLiveAvailable { get; }

	bool IsDraining { get; }
}
