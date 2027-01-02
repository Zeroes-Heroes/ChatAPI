namespace Services.Health;

/// <summary>Bound from the "Health" configuration section (env vars <c>Health__ProbeIntervalSeconds</c>, <c>Health__ProbeTimeoutSeconds</c>).</summary>
public sealed class HealthOptions
{
	public int ProbeIntervalSeconds { get; set; } = 5;

	public int ProbeTimeoutSeconds { get; set; } = 3;
}
