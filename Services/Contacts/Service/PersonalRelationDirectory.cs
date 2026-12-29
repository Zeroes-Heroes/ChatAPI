using Database.Context;
using Database.Enums;
using Microsoft.EntityFrameworkCore;
using Services.Contacts.Interface;
using Services.Contacts.Models;

namespace Services.Contacts.Service;

/// <summary>See <see cref="IPersonalRelationDirectory"/> for the two sources this unions and why.</summary>
public sealed class PersonalRelationDirectory(AppDbContext db) : IPersonalRelationDirectory
{
	private sealed class Block
	{
		public int BlockerUserId { get; init; }
		public int SubjectUserId { get; init; }
	}

	// Only the target could block a legacy request. Removal can transfer that block to
	// SyncPersonalBlocks in one commit, so both sources must share a statement snapshot.
	private IQueryable<Block> ActiveBlocks() =>
		db.Friendships.AsNoTracking()
			.Where(f => f.Status == FriendshipStatus.Blocked)
			.Select(f => new Block { BlockerUserId = f.TargetUserId, SubjectUserId = f.SenderUserId })
			.Concat(db.SyncPersonalBlocks.AsNoTracking()
				.Where(b => b.LiftedAtUtc == null)
				.Select(b => new Block { BlockerUserId = b.BlockerUserId, SubjectUserId = b.SubjectUserId }));

	IQueryable<int> IPersonalRelationDirectory.BlockersOf(int legacyUserId) =>
		ActiveBlocks().Where(b => b.SubjectUserId == legacyUserId).Select(b => b.BlockerUserId);

	IQueryable<int> IPersonalRelationDirectory.BlockedBy(int legacyUserId) =>
		ActiveBlocks().Where(b => b.BlockerUserId == legacyUserId).Select(b => b.SubjectUserId);

	private IQueryable<Block> BlocksBetween(int viewerLegacyUserId, int[] candidates) =>
		ActiveBlocks().Where(b => (b.BlockerUserId == viewerLegacyUserId && candidates.Contains(b.SubjectUserId))
			|| (b.SubjectUserId == viewerLegacyUserId && candidates.Contains(b.BlockerUserId)));

	public async Task<IReadOnlyDictionary<int, PersonalBlockPair>> BlocksBetweenAsync(
		int viewerLegacyUserId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default)
	{
		Dictionary<int, PersonalBlockPair> result = [];
		int[] candidates = [.. candidateLegacyUserIds.Distinct().Where(id => id != viewerLegacyUserId)];

		foreach (int id in candidateLegacyUserIds.Distinct())
		{
			result[id] = PersonalBlockPair.None;
		}

		if (candidates.Length == 0)
		{
			return result;
		}

		AddBlocks(result, viewerLegacyUserId, await BlocksBetween(viewerLegacyUserId, candidates).ToListAsync(ct));
		return result;
	}

	public async Task<PersonalBlockPair> BlocksBetweenAsync(int viewerLegacyUserId, int subjectLegacyUserId, CancellationToken ct = default)
	{
		IReadOnlyDictionary<int, PersonalBlockPair> map = await BlocksBetweenAsync(viewerLegacyUserId, [subjectLegacyUserId], ct);
		return map.TryGetValue(subjectLegacyUserId, out PersonalBlockPair pair) ? pair : PersonalBlockPair.None;
	}

	public async Task<IReadOnlyDictionary<int, PersonalBlockPair>> AllBlocksAsync(int viewerLegacyUserId, CancellationToken ct = default)
	{
		Dictionary<int, PersonalBlockPair> result = [];
		List<Block> rows = await ActiveBlocks()
			.Where(b => b.BlockerUserId == viewerLegacyUserId || b.SubjectUserId == viewerLegacyUserId)
			.ToListAsync(ct);
		AddBlocks(result, viewerLegacyUserId, rows);
		return result;
	}

	private static void AddBlocks(Dictionary<int, PersonalBlockPair> result, int viewerLegacyUserId, List<Block> rows)
	{
		foreach (Block row in rows)
		{
			bool byViewer = row.BlockerUserId == viewerLegacyUserId;
			int id = byViewer ? row.SubjectUserId : row.BlockerUserId;
			PersonalBlockPair pair = result.GetValueOrDefault(id);
			result[id] = byViewer ? pair with { ViewerBlockedSubject = true } : pair with { SubjectBlockedViewer = true };
		}
	}

	public async Task<IReadOnlySet<int>> SuspendedCorrespondentsAsync(
		int viewerLegacyUserId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default)
	{
		int[] candidates = [.. candidateLegacyUserIds.Distinct().Where(id => id != viewerLegacyUserId)];
		HashSet<int> suspended = [];
		if (candidates.Length == 0)
		{
			return suspended;
		}

		// "Премахване на контакт прекратява новата лична кореспонденция" - a removed contact is a
		// Friendships row that is no longer Accepted (the legacy representation of a removal, and the one
		// AddFriend already treats as re-addable), so the gate is "currently accepted contact" rather than
		// "no block". A pair with no row at all is likewise suspended; a personal chat can only have been
		// created between accepted friends in the first place.
		IQueryable<int> blocked = BlocksBetween(viewerLegacyUserId, candidates)
			.Select(b => b.BlockerUserId == viewerLegacyUserId ? b.SubjectUserId : b.BlockerUserId);
		HashSet<int> accepted = [.. await db.Friendships.AsNoTracking()
			.Where(f => f.Status == FriendshipStatus.Accepted
				&& ((f.SenderUserId == viewerLegacyUserId && candidates.Contains(f.TargetUserId))
					|| (f.TargetUserId == viewerLegacyUserId && candidates.Contains(f.SenderUserId))))
			.Select(f => f.SenderUserId == viewerLegacyUserId ? f.TargetUserId : f.SenderUserId)
			.Except(blocked)
			.ToListAsync(ct)];

		foreach (int id in candidates)
		{
			if (!accepted.Contains(id))
			{
				suspended.Add(id);
			}
		}

		return suspended;
	}
}
