using Database.Context;
using Database.Entities.Sync;
using Services.Sessions.Authorization;

namespace Services.Sessions.Interface;

public interface ISyncAccountProvisioningService
{
	/// <summary>Returns the existing active (EndedAtUtc IS NULL) context for <paramref name="legacyUserId"/>, or atomically creates one if none exists yet. Safe under concurrent first calls for the same user (relies on <see cref="Database.Configurations.Sync.SyncAccountConfiguration"/>'s filtered unique index).</summary>
	Task<SyncAccountEntity> GetOrCreateActiveAccountAsync(AppDbContext db, int legacyUserId, DateTime now, CancellationToken ct = default);

	Task<SyncAccountEntity> StartNewAccountContextAsync(AppDbContext db, BootstrapCredential credential, string freshStartOperationId, DateTime now, CancellationToken ct = default);
}
