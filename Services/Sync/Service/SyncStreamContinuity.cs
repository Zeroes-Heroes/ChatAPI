using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;

namespace Services.Sync.Service;

/// <summary>
/// A chat's change stream is shared by all its members, so most positions carry nothing for one of them.
/// This answers which of them do, by the same rule <see cref="SyncPageService"/> resolves a delta with.
/// </summary>
internal static class SyncStreamContinuity
{
	public static IQueryable<SyncChatChangeEntity> ChangesForScope(AppDbContext db, string chatId, string membershipId) =>
		db.SyncChatChanges.Where(e => e.ChatId == chatId
			&& e.Kind != SyncChangeKind.DeviceState
			&& ((e.Kind != SyncChangeKind.Unread && e.Kind != SyncChangeKind.Membership)
				|| e.ReferenceId == membershipId));

	/// <summary>
	/// The highest position below <paramref name="before"/> that carries, or may have carried, a change for
	/// the open stint <paramref name="membershipId"/>; 0 when there is none. Device progress is not counted:
	/// it only repeats to a device what that device reported. A pruned position counts, because nobody can
	/// say any more what it was.
	/// </summary>
	public static async Task<long> LastChangeBeforeAsync(
		AppDbContext db, string chatId, string membershipId, long before, CancellationToken ct)
	{
		var changes = ChangesForScope(db, chatId, membershipId);
		var found = await db.SyncChatSequenceCounters.AsNoTracking()
			.Where(c => c.ChatId == chatId)
			.Select(c => new
			{
				Pruned = c.PrunedThroughChangeSequence,
				Last = changes.Where(e => e.ChangeSequence < before).Max(e => (long?)e.ChangeSequence),
			})
			.FirstOrDefaultAsync(ct);

		return found is null ? before - 1 : Math.Min(Math.Max(found.Pruned, found.Last ?? 0), before - 1);
	}
}
