using Services.Push.Models;

namespace Services.Push.Interface;

/// <summary>
/// Owns every state transition of <c>SyncPushTasks</c>. Claims are a short <c>FOR UPDATE SKIP LOCKED</c>
/// transaction that stamps a lease and returns before anything is sent; every later transition applies only
/// while the same owner still holds the lease.
/// </summary>
public interface IPushTaskStore
{
	/// <summary>Leases up to <paramref name="max"/> tasks that are due, or whose lease expired.</summary>
	Task<IReadOnlyList<PushTaskClaim>> ClaimAsync(string owner, int max, CancellationToken ct = default);

	/// <summary>
	/// Extends the lease by <see cref="PushOptions.LeaseSeconds"/> while this owner still holds it. Inside a
	/// transaction it also row-locks the task until the commit, so a concurrent claim skips it.
	/// </summary>
	Task<bool> RenewAsync(PushTaskClaim claim, CancellationToken ct = default);

	Task<bool> CompleteAsync(PushTaskClaim claim, CancellationToken ct = default);

	/// <summary>Back to Pending after <see cref="PushOptions.PresenceRetrySeconds"/>; not counted as a failure.</summary>
	Task<bool> DeferAsync(PushTaskClaim claim, CancellationToken ct = default);

	/// <summary>Counts a provider failure: back to Pending with backoff, or Failed once <see cref="PushOptions.MaxAttempts"/> is reached.</summary>
	Task<bool> ReleaseForRetryAsync(PushTaskClaim claim, string reason, CancellationToken ct = default);

	/// <summary>
	/// Counts a provider failure with the same backoff, but keeps the task Pending past <see cref="PushOptions.MaxAttempts"/>:
	/// used while some person of the task is undecided only because presence was unreadable, which never drops a push.
	/// </summary>
	Task<bool> ReleaseForRetryKeepingPendingAsync(PushTaskClaim claim, string reason, CancellationToken ct = default);

	/// <summary>
	/// Gives up to <paramref name="max"/> Failed tasks, oldest first, a fresh set of attempts and returns how
	/// many. A person some of whose devices already showed the push is closed as Sent: by now it may have
	/// been dismissed there, and the collapse id would show it a second time. Everyone else goes through all
	/// checks again.
	/// </summary>
	Task<int> ReleaseFailedAsync(int max, CancellationToken ct = default);
}
