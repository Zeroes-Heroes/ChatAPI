using System.Security.Claims;
using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Interface;

public interface ISyncSessionService
{
	/// <summary>
	/// Authenticates the supplied <see cref="SessionContext"/> against the caller's OWN claims, then fixes
	/// - in one transaction, under the account's catalog counter row, so no membership change of this
	/// account can interleave - the catalog boundary, every chat scope's boundary, the up-to-ten priority
	/// set and the rights version. Full mode persists until this account/local instance's initial-restore
	/// marker is set, including across a restart.
	///
	/// A repeated handshake on the SAME connection and rights version reuses the session that is already
	/// fixed, so a lost response costs a round trip and never a second boundary set.
	/// </summary>
	Task<SyncResult<SyncHandshakeResponse>> HandshakeAsync(
		ClaimsPrincipal caller, string connectionId, SyncHandshakeRequest request, CancellationToken ct = default);

	/// <summary>One bounded page of the session's fixed boundary set. A retried cursor answers the same page and the same continuation.</summary>
	Task<SyncResult<SyncBoundaryPage>> GetBoundaryPageAsync(
		ClaimsPrincipal caller, SyncBoundaryPageRequest request, CancellationToken ct = default);

	/// <summary>
	/// One batch of a Resume/Acknowledge/Check exchange. Batches are ordered and idempotent per
	/// (exchange, index); a changed batch under an index that already answered, a gap, or a batch after
	/// Final is InvalidRequest. The completed Resume set and the per-scope acknowledgements recorded here
	/// are the preconditions of readiness - and, for a Full session, of the initial-restore marker.
	/// </summary>
	Task<SyncResult<SyncPositionBatchResult>> ExchangePositionsAsync(
		ClaimsPrincipal caller, string connectionId, SyncPositionBatch batch, CancellationToken ct = default);

	/// <summary>
	/// The session's global readiness flags. Only global flags by contract: per-scope readiness is what
	/// <see cref="SyncPositionBatchResult.DataReadyScopes"/> reports, accumulated by the client for this
	/// connection and rights version.
	/// </summary>
	Task<SyncResult<SyncReadiness>> GetReadinessAsync(
		ClaimsPrincipal caller, string connectionId, string syncSessionId, CancellationToken ct = default);
}
