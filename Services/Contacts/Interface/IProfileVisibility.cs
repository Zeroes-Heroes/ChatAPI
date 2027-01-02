using Services.Contacts.Models;

namespace Services.Contacts.Interface;

public interface IProfileVisibility
{
	/// <summary>One round trip for a whole audience (a chat's participants, a push fan-out, a contact list).</summary>
	Task<IReadOnlyDictionary<int, ProfileIdentity>> ResolveAsync(
		int viewerLegacyUserId, IReadOnlyCollection<int> subjectLegacyUserIds, CancellationToken ct = default);

	/// <summary>Single subject; same rule, same fail-closed answer.</summary>
	Task<ProfileIdentity> ResolveAsync(int viewerLegacyUserId, int subjectLegacyUserId, CancellationToken ct = default);

	/// <summary>
	/// The transposed question: of these VIEWERS, which ones may see <paramref name="subjectLegacyUserId"/>?
	/// Same rule, evaluated once for the whole audience.
	/// </summary>
	Task<IReadOnlySet<int>> ViewersWhoKnowAsync(
		int subjectLegacyUserId, IReadOnlyCollection<int> viewerLegacyUserIds, CancellationToken ct = default);
}
