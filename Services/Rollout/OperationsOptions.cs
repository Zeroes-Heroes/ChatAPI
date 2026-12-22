namespace Services.Rollout;

/// <summary>Bound from the "Operations" configuration section (env var <c>Operations__Secret</c>). Unset disables the operations endpoints.</summary>
public sealed class OperationsOptions
{
	public string? Secret { get; set; }
}
