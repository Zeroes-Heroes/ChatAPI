namespace Services.Rollout;

/// <summary>Bound from the "Rollout" configuration section (env vars <c>Rollout__DrainSeconds</c>, ...).</summary>
public sealed class RolloutOptions
{
	/// <summary>How long a draining replica keeps its connections after readiness turns off, so the balancer stops routing new connections to it first.</summary>
	public int ReadinessGraceSeconds { get; set; } = 5;

	/// <summary>Upper bound on moving every local connection, including letting their running hub invocations finish; whatever is left when it runs out is moved in one last portion.</summary>
	public int DrainSeconds { get; set; } = 15;

	public int PortionSize { get; set; } = 100;

	public int PortionIntervalMs { get; set; } = 500;

	/// <summary>Upper bound on one connection's notice before it is closed anyway, and the least time a drain before shutdown waits for closed connections to finish sending.</summary>
	public int NoticeTimeoutMs { get; set; } = 2000;

	/// <summary>A rebalance moves only connections at least this old, so a connection that has just moved is not moved again.</summary>
	public int MinConnectionAgeSeconds { get; set; } = 300;
}
