using Database.Context;
using Microsoft.EntityFrameworkCore;

namespace Services.Contacts.Service;

/// <summary>
/// Who a person has met: a friend request ever sent between the two, a block ever placed, or a chat both
/// have ever been in (the legacy participant list keeps past participants). A surface that takes a user id
/// answers for everyone else exactly as for an id nobody has.
/// </summary>
internal static class Acquaintance
{
	public static async Task<IReadOnlySet<int>> MetAsync(
		AppDbContext db, int viewerId, IReadOnlyCollection<int> candidateIds, CancellationToken ct)
	{
		int[] candidates = [.. candidateIds.Distinct()];

		HashSet<int> met = [.. await db.Friendships.AsNoTracking()
			.Where(f => (f.SenderUserId == viewerId && candidates.Contains(f.TargetUserId))
				|| (f.TargetUserId == viewerId && candidates.Contains(f.SenderUserId)))
			.Select(f => f.SenderUserId == viewerId ? f.TargetUserId : f.SenderUserId)
			.ToListAsync(ct)];

		met.UnionWith(await db.SyncPersonalBlocks.AsNoTracking()
			.Where(b => (b.BlockerUserId == viewerId && candidates.Contains(b.SubjectUserId))
				|| (b.SubjectUserId == viewerId && candidates.Contains(b.BlockerUserId)))
			.Select(b => b.BlockerUserId == viewerId ? b.SubjectUserId : b.BlockerUserId)
			.ToListAsync(ct));

		met.UnionWith(await db.Chats.AsNoTracking()
			.Where(c => c.Users.Any(u => u.Id == viewerId))
			.SelectMany(c => c.Users.Where(u => candidates.Contains(u.Id)).Select(u => u.Id))
			.Distinct()
			.ToListAsync(ct));

		return met;
	}
}
