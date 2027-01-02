using Services.Contacts.Interface;
using Services.Contacts.Models;
using Services.Membership.Interface;

namespace Services.Membership.Service;

public sealed class PersonalBlockDirectory(IPersonalRelationDirectory relations) : IPersonalBlockDirectory
{
	public async Task<IReadOnlySet<int>> WhoBlockedAsync(
		int actorLegacyUserId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default)
	{
		int[] candidates = [.. candidateLegacyUserIds.Where(id => id != actorLegacyUserId)];
		if (candidates.Length == 0)
		{
			return new HashSet<int>();
		}

		IReadOnlyDictionary<int, PersonalBlockPair> blocks = await relations.BlocksBetweenAsync(actorLegacyUserId, candidates, ct);

		// Only "they blocked me": a block must stop the BLOCKED party from adding its blocker while
		// leaving every other participant free to add them, so the answer is deliberately asymmetric.
		return blocks.Where(entry => entry.Value.SubjectBlockedViewer).Select(entry => entry.Key).ToHashSet();
	}
}
