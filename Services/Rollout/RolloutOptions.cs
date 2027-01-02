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

	/// <summary>How often a replica compares its connection count with the other replicas and moves a part of its excess. 0 turns the automatic rebalance off.</summary>
	public int RebalanceIntervalSeconds { get; set; } = 30;

	/// <summary>The least excess over the average that is worth making clients reconnect; above 100 connections on average a tenth of the average counts instead.</summary>
	public int RebalanceMinExcess { get; set; } = 10;
}
