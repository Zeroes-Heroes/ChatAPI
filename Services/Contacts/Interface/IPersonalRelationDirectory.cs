using Services.Contacts.Models;

namespace Services.Contacts.Interface;

public interface IPersonalRelationDirectory
{
	internal IQueryable<int> BlockersOf(int legacyUserId);
	internal IQueryable<int> BlockedBy(int legacyUserId);

	/// <summary>Blocks in force between <paramref name="viewerLegacyUserId"/> and each candidate, in both directions.</summary>
	Task<IReadOnlyDictionary<int, PersonalBlockPair>> BlocksBetweenAsync(
		int viewerLegacyUserId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default);

	/// <summary>Same answer for a single pair; <see cref="PersonalBlockPair.None"/> for the caller itself.</summary>
	Task<PersonalBlockPair> BlocksBetweenAsync(int viewerLegacyUserId, int subjectLegacyUserId, CancellationToken ct = default);

	/// <summary>
	/// Every person this viewer blocks or is blocked by, with no candidate set supplied. The contact list
	/// needs exactly this: a block can exist with NO friendship row behind it (blocking someone met in a
	/// group), and such a pair still has to appear in the viewer's own blocked list - otherwise the block
	/// would be invisible and could never be lifted.
	/// </summary>
	Task<IReadOnlyDictionary<int, PersonalBlockPair>> AllBlocksAsync(int viewerLegacyUserId, CancellationToken ct = default);

	Task<IReadOnlySet<int>> SuspendedCorrespondentsAsync(
		int viewerLegacyUserId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default);
}
