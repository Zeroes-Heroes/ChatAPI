using System.Security.Claims;
using Services.Sessions.Models;

namespace Services.Sessions.Interface;

public interface ISessionTrustChecker
{
	Task<TrustCheckResult> CheckAsync(ClaimsPrincipal principal, CancellationToken ct = default);

	/// <summary>
	/// Same check as <see cref="CheckAsync"/>, but first takes a <c>FOR KEY SHARE</c> lock on the account
	/// row and then a <c>FOR UPDATE</c> lock on the caller's
	/// device registration row AND the caller's own session row, participating in the CALLER's OWN
	/// ambient transaction (the caller must already have one open - see the status writes behind
	/// <see cref="Services.Hubs.BaseHub.ReportMessageReceipts"/> (<see cref="Services.Statuses.Interface.IMessageStatusService"/>),
	/// which mutate state and then broadcast the result to
	/// ANOTHER user's connections, plus the equivalent HTTP mutation+broadcast entrypoints
	/// (<c>ChatService.CreateChat</c>, <c>FriendshipService.AddFriend</c>/<c>RespondToFriendRequest</c>,
	/// via <see cref="Service.TrustedMutation"/>) - <see cref="Services.Hubs.BaseHub.ChatEntered"/>/<see cref="Services.Hubs.BaseHub.ChatExited"/>/
	/// <see cref="Services.Hubs.BaseHub.MessageStatusUpdateReceived"/> only ever mutate/broadcast
	/// information back to the CALLER's own other connections or purely local cache bookkeeping, never a
	/// write another user observes as this caller's, so they do not need this treatment).
	/// A guard evaluated merely on entry (plain <see cref="CheckAsync"/>, or SignalR's own one-time
	/// <c>[Authorize]</c>, or an HTTP request's own authorization middleware) cannot by itself stop a
	/// request that was legitimately admitted BEFORE a revoke from completing its own write AFTER that
	/// revoke's commit - the two are independent operations with no shared serialization point. Locking
	/// the exact device row <see cref="Service.DeviceTrustService.RevokeDeviceAsync"/> also locks (after
	/// its own account lock - see that method's doc comment for the full ordering) means the two
	/// genuinely serialize: either this call's lock acquisition blocks until a concurrent revoke of the
	/// SAME device commits or rolls back (after which this call re-reads the now-current, post-revoke
	/// state and correctly fails), or this call's own transaction commits (and is visible) strictly
	/// before any later revoke of that device can proceed past its own lock acquisition. The ADDITIONAL
	/// session-row lock closes a separate gap: <see cref="Service.RefreshTokenService.RotateAsync"/>'s
	/// reuse-detection path can end a session WITHOUT ever revoking (or touching) the device row at all -
	/// a device-only lock would not serialize against that; locking the session row too (consistent
	/// account-&gt;device-&gt;session ordering with <see cref="Service.DeviceTrustService.RevokeDeviceAsync"/>/
	/// <see cref="Service.RefreshTokenService.RotateAsync"/>, so this can never deadlock against either)
	/// does.
	/// </summary>
	Task<TrustCheckResult> CheckAndLockDeviceForMutationAsync(ClaimsPrincipal principal, CancellationToken ct = default);
}
