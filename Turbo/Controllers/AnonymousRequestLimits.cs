using System.Threading.RateLimiting;

namespace Turbo.Controllers;

internal static class AnonymousRequestLimits
{
	private const int SmsPerMinute = 3;
	private const int VerificationsPerMinute = 10;
	private const int ChallengesPerMinute = 10;

	private static readonly PartitionedRateLimiter<string> Sms = PerMinute(SmsPerMinute);
	private static readonly PartitionedRateLimiter<string> Verification = PerMinute(VerificationsPerMinute);
	private static readonly PartitionedRateLimiter<string> Challenge = PerMinute(ChallengesPerMinute);

	public static bool AllowSms(string phone) => Acquire(Sms, phone);
	public static bool AllowVerification(string phone) => Acquire(Verification, phone);
	public static bool AllowChallenge(string sessionId) => Acquire(Challenge, sessionId);

	private static bool Acquire(PartitionedRateLimiter<string> limiter, string key)
	{
		using RateLimitLease lease = limiter.AttemptAcquire(key);
		return lease.IsAcquired;
	}

	private static PartitionedRateLimiter<string> PerMinute(int limit) =>
		PartitionedRateLimiter.Create<string, string>(key =>
			RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
			{
				PermitLimit = limit,
				Window = TimeSpan.FromMinutes(1)
			}));
}
