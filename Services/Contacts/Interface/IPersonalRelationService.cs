using System.Security.Claims;
using Services.Contacts.Models;
using Services.Utilities;

namespace Services.Contacts.Interface;

public interface IPersonalRelationService
{
	/// <summary>
	/// The caller blocks <paramref name="subjectLegacyUserId"/>: new personal correspondence between them
	/// stops at once, shared groups are untouched, and the subject loses the caller's profile data. The
	/// caller's own view of the subject does not change: a contact stays known, a stranger stays unknown.
	/// </summary>
	Task<Result<PersonalRelationChange>> BlockAsync(ClaimsPrincipal actingUser, int subjectLegacyUserId, CancellationToken ct = default);

	Task<Result<PersonalRelationChange>> UnblockAsync(ClaimsPrincipal actingUser, int subjectLegacyUserId, CancellationToken ct = default);

	/// <summary>
	/// Removes a contact - available to EITHER party, unlike the legacy status endpoint, which only the
	/// request's target could use. New personal correspondence stops; the permitted history stays
	/// readable and keeps receiving status updates; the contact may be added again later.
	/// </summary>
	Task<Result<PersonalRelationChange>> RemoveContactAsync(ClaimsPrincipal actingUser, int subjectLegacyUserId, CancellationToken ct = default);
}

/// <summary>
/// One committed relation change, in the legacy ids every reachable surface speaks. Returned to the
/// caller (so its own UI applies the change without waiting for the event) and broadcast to both
/// parties - each with its OWN copy, because the two sides do not see the same thing: the blocker of a
/// contact keeps the subject's profile, the subject gets <see cref="ProfileIdentity.Unknown"/>.
/// </summary>
/// <param name="FriendshipStatus">The relation status as THIS recipient should display it (the legacy status, with an active block of this recipient's own projected onto it).</param>
/// <param name="IsInitiator">Whether this recipient is the sender of the underlying friend request - the flag the client's own contact lists filter by.</param>
/// <param name="BlockedByMe">This recipient actively blocks the other party.</param>
/// <param name="CorrespondenceSuspended">No new personal correspondence may be created between the two right now (either side's block, or no accepted contact).</param>
public sealed record PersonalRelationChange(
	int UserId,
	ProfileIdentity Profile,
	int FriendshipStatus,
	bool IsInitiator,
	bool BlockedByMe,
	bool CorrespondenceSuspended);
