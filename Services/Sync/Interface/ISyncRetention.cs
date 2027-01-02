namespace Services.Sync.Interface;

public interface ISyncRetention
{
	/// <summary>Reclaims expired authentication data and completed push work in bounded batches.</summary>
	Task PurgeFinishedWorkAsync(CancellationToken ct = default);

	/// <summary>One bounded portion per call, so a sweep cannot monopolise a connection or a transaction.</summary>
	Task<JournalPruneOutcome> PruneJournalsAsync(CancellationToken ct = default);

	/// <summary>
	/// Removes expired sync sessions and, with them, their fixed boundaries, their cursors and their
	/// recorded exchanges (all cascade from the session row). Nothing a device has APPLIED depends on
	/// them: an expired session costs a new handshake, never a position - "Cursor lifetime follows sync
	/// session; expiration preserves applied positions."
	/// </summary>
	Task<int> PurgeExpiredSessionsAsync(CancellationToken ct = default);
}

/// <param name="ChatChangesRemoved">Rows removed from per-chat journals.</param>
/// <param name="CatalogEntriesRemoved">Rows removed from per-account catalog journals.</param>
/// <param name="StreamsVisited">How many streams this sweep considered, for the "did it keep up" question.</param>
public sealed record JournalPruneOutcome(int ChatChangesRemoved, int CatalogEntriesRemoved, int StreamsVisited);
