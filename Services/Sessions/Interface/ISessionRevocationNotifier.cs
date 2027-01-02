using WireContracts = Services.Sync.Contracts;

namespace Services.Sessions.Interface;

public interface ISessionRevocationNotifier
{
	/// <summary>Single-session convenience - equivalent to <see cref="NotifyAllSessionsRevokedAsync"/> for exactly one session.</summary>
	Task NotifySessionRevokedAsync(string sessionId, WireContracts.SessionControlReason reason, CancellationToken ct = default);

	/// <summary>
	/// For a revoke that ends MULTIPLE sessions at once (one device can have several live sessions):
	/// aborts every given session's local connections FIRST, synchronously, in one pass - a per-connection
	/// Abort() failure never skips any other session or connection (see <see cref="ISessionConnectionRegistry.AbortSession"/>'s
	/// own doc comment) - THEN sends every session's courtesy notice CONCURRENTLY (never one session's full
	/// courtesy-then-next-session cycle sequentially), each individually bounded by its own internally-owned
	/// wall-clock deadline (not a <see cref="CancellationToken"/> handed to the transport and trusted to be
	/// honored promptly - the same "own the bound, don't merely hope the callee cooperates" shape
	/// <see cref="Service.SessionMaintenanceHostedService"/> uses for its own DB calls). A session's own
	/// notice failing, timing out, or the caller's own <paramref name="ct"/> already being canceled never
	/// skips enforcement for, or delays past that bound, any OTHER session in this same batch - this method
	/// itself never throws for a courtesy-send failure.
	/// </summary>
	Task NotifyAllSessionsRevokedAsync(IReadOnlyList<string> sessionIds, WireContracts.SessionControlReason reason, CancellationToken ct = default);
}
