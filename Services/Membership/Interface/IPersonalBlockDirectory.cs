namespace Services.Membership.Interface;

public interface IPersonalBlockDirectory
{
	/// <summary>
	/// The subset of <paramref name="candidateLegacyUserIds"/> that have blocked
	/// <paramref name="actorLegacyUserId"/>. Deliberately one-directional: a block must stop the BLOCKED
	/// party from adding the blocker, while leaving every other participant free to add them, so the
	/// answer may not be symmetric.
	/// </summary>
	Task<IReadOnlySet<int>> WhoBlockedAsync(int actorLegacyUserId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default);
}
