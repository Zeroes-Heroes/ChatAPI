using Database.Context;
using Database.Enums;
using Microsoft.EntityFrameworkCore;
using Services.Contacts.Interface;
using Services.Contacts.Models;

namespace Services.Contacts.Service;

/// <summary>See <see cref="IProfileVisibility"/> for the rule; this is the only implementation of it.</summary>
public sealed class ProfileVisibilityService(AppDbContext db, IPersonalRelationDirectory relations) : IProfileVisibility
{
	public async Task<IReadOnlyDictionary<int, ProfileIdentity>> ResolveAsync(
		int viewerLegacyUserId, IReadOnlyCollection<int> subjectLegacyUserIds, CancellationToken ct = default)
	{
		Dictionary<int, ProfileIdentity> result = [];
		int[] subjects = [.. subjectLegacyUserIds.Distinct()];
		if (subjects.Length == 0)
		{
			return result;
		}

		// Fail closed first: every id asked about has an answer, and the answer is Unknown unless a rule
		// below upgrades it. An id that is not a real user keeps this answer.
		foreach (int id in subjects)
		{
			result[id] = ProfileIdentity.Unknown(id);
		}

		IQueryable<int> disclosing = DisclosingContacts(viewerLegacyUserId, subjects)
			.Except(relations.BlockersOf(viewerLegacyUserId));
		var people = await db.Users.AsNoTracking()
			.Where(u => subjects.Contains(u.Id) && (u.Id == viewerLegacyUserId || disclosing.Contains(u.Id)))
			.Select(u => new { u.Id, u.Name, u.Phone })
			.ToListAsync(ct);

		foreach (var person in people)
		{
			result[person.Id] = ProfileIdentity.Known(person.Id, person.Name, person.Phone);
		}

		return result;
	}

	public async Task<IReadOnlySet<int>> ViewersWhoKnowAsync(
		int subjectLegacyUserId, IReadOnlyCollection<int> viewerLegacyUserIds, CancellationToken ct = default)
	{
		int[] viewers = [.. viewerLegacyUserIds.Distinct()];
		HashSet<int> known = [];
		if (viewers.Length == 0)
		{
			return known;
		}

		if (viewers.Contains(subjectLegacyUserId))
		{
			known.Add(subjectLegacyUserId);
		}

		known.UnionWith(await DisclosingContacts(subjectLegacyUserId, viewers)
			.Except(relations.BlockedBy(subjectLegacyUserId))
			.ToListAsync(ct));

		return known;
	}

	/// <summary>
	/// A legacy <see cref="FriendshipStatus.Blocked"/> row replaced a request its blocker could see; the
	/// blocked side of it is hidden by the block itself.
	/// </summary>
	private IQueryable<int> DisclosingContacts(int legacyUserId, int[] candidates) =>
		db.Friendships.AsNoTracking()
			.Where(f => f.Status == FriendshipStatus.Accepted || f.Status == FriendshipStatus.Pending || f.Status == FriendshipStatus.Blocked)
			.Where(f => (f.SenderUserId == legacyUserId && candidates.Contains(f.TargetUserId))
				|| (f.TargetUserId == legacyUserId && candidates.Contains(f.SenderUserId)))
			.Select(f => f.SenderUserId == legacyUserId ? f.TargetUserId : f.SenderUserId);

	public async Task<ProfileIdentity> ResolveAsync(int viewerLegacyUserId, int subjectLegacyUserId, CancellationToken ct = default)
	{
		IReadOnlyDictionary<int, ProfileIdentity> map = await ResolveAsync(viewerLegacyUserId, [subjectLegacyUserId], ct);
		return map.TryGetValue(subjectLegacyUserId, out ProfileIdentity? identity) ? identity : ProfileIdentity.Unknown(subjectLegacyUserId);
	}
}
