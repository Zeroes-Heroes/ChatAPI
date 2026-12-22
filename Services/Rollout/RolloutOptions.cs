namespace Services.Rollout;

/// <summary>Bound from the "Rollout" configuration section (env vars <c>Rollout__DrainSeconds</c>, ...).</summary>
public sealed class RolloutOptions
{
	/// <summary>How long a draining replica keeps its connections after readiness turns off, so the balancer stops routing new connections to it first.</summary>
	public int ReadinessGraceSeconds { get; set; } = 5;

	/// <summary>Upper bound on draining every local connection, including their invocation grace; portions grow when the configured ones would not fit.</summary>
	public int DrainSeconds { get; set; } = 15;

	/// <summary>How long hub invocations already running on one connection may finish after its notice before the connection is closed anyway.</summary>
	public int InvocationGraceMs { get; set; } = 5000;

	public int PortionSize { get; set; } = 100;

	public int PortionIntervalMs { get; set; } = 500;

	/// <summary>Upper bound on one connection's notice before it is closed anyway, and the least time a drain before shutdown waits for closed connections to finish sending.</summary>
	public int NoticeTimeoutMs { get; set; } = 2000;

	/// <summary>A rebalance moves only connections at least this old, so a connection that has just moved is not moved again.</summary>
	public int MinConnectionAgeSeconds { get; set; } = 300;
}
