namespace Services.Push;

/// <summary>Bound from the "Push" configuration section (env vars <c>Push__DelaySeconds</c>, ...). Provider credentials stay the flat <see cref="Services.Utilities.Models.NotificationSettings"/> keys.</summary>
public sealed class PushOptions
{
	/// <summary>How long after its event a push task becomes due. The checks run at dispatch, so a message read or an access change within this delay produces no push.</summary>
	public int DelaySeconds { get; set; } = 5;

	/// <summary>How often the dispatcher looks for due tasks when the last portion was not full.</summary>
	public int PollSeconds { get; set; } = 2;

	public int ClaimBatchSize { get; set; } = 50;

	/// <summary>How long a claimed task stays owned by one dispatcher; an expired lease is claimed again by any replica.</summary>
	public int LeaseSeconds { get; set; } = 60;

	/// <summary>Upper bound of one provider call; kept well below <see cref="LeaseSeconds"/>, which is renewed before every send.</summary>
	public int SendTimeoutSeconds { get; set; } = 10;

	/// <summary>Wait before re-checking a recipient whose presence could not be read. Repeated without limit: an unreadable presence never drops a push.</summary>
	public int PresenceRetrySeconds { get; set; } = 10;

	/// <summary>First retry delay after a provider failure; doubled per failure up to <see cref="RetryMaxSeconds"/>.</summary>
	public int RetryBaseSeconds { get; set; } = 5;

	public int RetryMaxSeconds { get; set; } = 300;

	/// <summary>Provider failures after which a task is kept as Failed for diagnostics instead of retried.</summary>
	public int MaxAttempts { get; set; } = 8;
}
