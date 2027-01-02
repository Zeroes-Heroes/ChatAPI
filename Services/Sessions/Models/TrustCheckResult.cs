namespace Services.Sessions.Models;

public sealed record TrustCheckResult(bool IsTrusted, string? FailureReason)
{
	public static readonly TrustCheckResult Trusted = new(true, null);
	public static TrustCheckResult NotTrusted(string reason) => new(false, reason);
}
