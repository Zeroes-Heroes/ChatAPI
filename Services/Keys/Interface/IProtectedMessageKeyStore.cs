using Database.Context;
using Database.Entities.Sync;

namespace Services.Keys.Interface;

public interface IProtectedMessageKeyStore
{
	void Stage(AppDbContext db, SyncMessageKeyEntity entity);

	Task<SyncMessageKeyEntity?> FindAsync(AppDbContext db, string messageId, CancellationToken cancellationToken = default);

	Task<IReadOnlyDictionary<string, SyncMessageKeyEntity>> FindManyAsync(
		AppDbContext db, IReadOnlyCollection<string> messageIds, CancellationToken cancellationToken = default);

	/// <summary>
	/// Whether the master key version of <paramref name="row"/> is well formed and appears in
	/// <c>SyncMasterKeyChecks</c> or on another protected record.
	/// </summary>
	Task<bool> IsKnownVersionAsync(AppDbContext db, SyncMessageKeyEntity row, CancellationToken cancellationToken = default);
}
