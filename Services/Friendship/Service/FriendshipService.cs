using System.Net;
using System.Security.Claims;
using Database.Context;
using Database.Entities;
using Database.Enums;
using Microsoft.AspNetCore.SignalR;
using Services.Contacts.Interface;
using Services.Contacts.Models;
using Services.Contacts.Service;
using Services.Friendship.Interface;
using Services.Friendship.Models;
using Services.Hubs;
using Services.Hubs.Models;
using Services.NotificationDispatch.Interface;
using Services.Repositories.Friendship.Interface;
using Services.Repositories.User.Interface;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Utilities;
using static Services.Utilities.Statics.LiveEvents;

namespace Services.Friendship.Service;

public class FriendshipService(
	IUserRepository userRepo, IFriendshipRepository friendRepo, IHubContext<BaseHub> hubContext,
	INotificationDispatch notificationDispatcher, AppDbContext dbContext, ISessionTrustChecker trustChecker,
	IPersonalRelationDirectory relations, IPersonalRelationService personalRelations, IProfileVisibility profiles) : IFriendshipService
{
	private readonly IHubContext<BaseHub> hubContext = hubContext;

	/// <summary>
	/// Creates a friendship between two parties with status 'pending'.
	/// </summary>
	/// <param name="senderUserId">The user id which sends the friend request.</param>
	/// <param name="phone">The receiver's phone number. </param>
	/// <param name="actingUser">See IFriendshipService.AddFriend's own doc comment.</param>
	public async Task<Result<FriendshipDTO>> AddFriend(int senderUserId, string phone, ClaimsPrincipal actingUser)
	{
		UserEntity? targetUser = await userRepo.GetUserNoTracking(phone);

		if (targetUser is null)
			return Result<FriendshipDTO>.Failure("User with that phone is not found.", HttpStatusCode.NotFound);

		if (senderUserId == targetUser.Id)
			return Result<FriendshipDTO>.Failure("You cannot add yourself as a friend.");

		return await SendRequestAsync(senderUserId, targetUser.Id, actingUser, resendOnly: false);
	}

	public Task<Result<FriendshipDTO>> ResendFriendRequest(int senderUserId, int targetUserId, ClaimsPrincipal actingUser) =>
		SendRequestAsync(senderUserId, targetUserId, actingUser, resendOnly: true);

	private async Task<Result<FriendshipDTO>> SendRequestAsync(
		int senderUserId, int targetUserId, ClaimsPrincipal actingUser, bool resendOnly)
	{
		FriendshipEntity? friendship = await friendRepo.GetAnyFriendshipByUserIds([senderUserId, targetUserId]);
		Result<FriendshipDTO>? refusal = RefuseRequest(
			senderUserId, friendship, await relations.BlocksBetweenAsync(senderUserId, targetUserId), resendOnly);
		if (refusal is not null)
			return refusal;

		// Re-validated, locked, immediately before the friendship row actually commits - see
		// TrustedMutation's own doc comment; the broadcast to the other party below only runs after.
		TrustCheckResult trust = await TrustedMutation.RunAsync(dbContext, trustChecker, actingUser, async () =>
		{
			bool wasSuspended = await PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync(
				dbContext, relations, senderUserId, targetUserId, default);

			// Re-read under the pair's lock: a block, or an answer to an earlier request, committed between
			// the checks above and here must stop the request, not merely have been absent a moment ago.
			if (friendship is not null)
				await dbContext.Entry(friendship).ReloadAsync();
			else
				friendship = await friendRepo.GetAnyFriendshipByUserIds([senderUserId, targetUserId]);

			refusal = RefuseRequest(
				senderUserId, friendship, await relations.BlocksBetweenAsync(senderUserId, targetUserId), resendOnly);
			if (refusal is not null)
				return;

			if (friendship is null)
			{
				friendRepo.AddFriendship(senderUserId, targetUserId);
			}
			else
			{
				// The pair keeps one row, and only its target may answer: whoever asks now is the sender.
				friendship.SenderUserId = senderUserId;
				friendship.TargetUserId = targetUserId;
				friendship.Status = FriendshipStatus.Pending;
			}

			notificationDispatcher.StageFriendRequest(targetUserId, senderUserId);
			await friendRepo.SaveChangesAsync();
			await PersonalCorrespondenceJournal.AppendIfFlippedAsync(
				dbContext, relations, senderUserId, targetUserId, wasSuspended, DateTime.UtcNow, default);
		});

		if (!trust.IsTrusted)
		{
			return Result<FriendshipDTO>.Failure("Session is not currently trusted.", HttpStatusCode.Unauthorized);
		}

		if (refusal is not null)
			return refusal;

		// Stage 09: even here the identity goes through the one resolver, from the RECIPIENT's point of
		// view, so the live event cannot disclose more than GET /friends would. A pending request is a
		// disclosing relation (its recipient has to know who is asking), so this normally resolves to the
		// sender's own name and phone - but it is the resolver that decides, not this call site.
		ProfileIdentity senderAsSeenByTarget = await profiles.ResolveAsync(targetUserId, senderUserId);

		// Send a notification (event) to the targeted user (receiver of the friend request).
		await hubContext.Clients
			.GetUserById(targetUserId)
			.SendAsync(
				NewFriendRequest,
				new FriendshipDTO(
					senderUserId, senderAsSeenByTarget.Name, senderAsSeenByTarget.Phone,
					(int)FriendshipStatus.Pending, IsInitiator: false, senderAsSeenByTarget.IsKnown,
					BlockedByMe: false, CorrespondenceSuspended: true));

		ProfileIdentity targetAsSeenBySender = await profiles.ResolveAsync(senderUserId, targetUserId);

		return Result<FriendshipDTO>.Success(
			new FriendshipDTO(
				targetUserId, targetAsSeenBySender.Name, targetAsSeenBySender.Phone,
				(int)FriendshipStatus.Pending, IsInitiator: true, targetAsSeenBySender.IsKnown,
				BlockedByMe: false, CorrespondenceSuspended: true));
	}

	private static Result<FriendshipDTO>? RefuseRequest(
		int senderUserId, FriendshipEntity? friendship, PersonalBlockPair blocks, bool resendOnly)
	{
		// Only the person who sent the earlier request identified the other party by phone, so an id from
		// anyone else gets the answer an unknown id gets.
		if (resendOnly && friendship?.SenderUserId != senderUserId)
			return Result<FriendshipDTO>.Failure("Could not find a friend request.", HttpStatusCode.NotFound);

		// Stage 09: "блокираният не може да добавя блокиралия го".
		if (blocks.AnyBlock)
			return Result<FriendshipDTO>.Failure("You cannot add this contact.", HttpStatusCode.Forbidden);

		if (friendship is not null && friendship.Status != FriendshipStatus.Rejected)
			return Result<FriendshipDTO>.Failure("You already have relations with this user.", HttpStatusCode.Conflict);

		return null;
	}

	/// <summary>
	/// Returns all of the friendships (relationships) of the given user.
	/// </summary>
	/// <param name="userId">The user who's friendships we want to return.</param>
	/// <param name="status">Filter by friendship status.</param>
	/// <param name="isInitiator">Whether or not to filter only these friendships, where the given user id is the sender of the friend request.</param>
	/// <summary>
	/// Stage 09: the list a client actually sees. Three things happen here that cannot happen in the SQL
	/// that reads the rows:
	/// <list type="number">
	/// <item>a block is projected OVER the legacy status (and over the initiator flag), so the blocker -
	/// and only the blocker - finds the pair in its own blocked list and can lift it;</item>
	/// <item>a block with no friendship row behind it (someone met in a group) is listed too, because an
	/// unlistable block could never be lifted;</item>
	/// <item>every name/phone goes through <see cref="IProfileVisibility"/>, so a party with no
	/// disclosing relation reads <c>unknown</c> with no phone.</item>
	/// </list>
	/// The caller's status/role filters are applied AFTER all of that, to what is displayed.
	/// </summary>
	public async Task<IEnumerable<FriendshipDTO>> GetUserFriendships(int userId, FriendshipStatus? status = null, bool? isInitiator = null)
	{
		IReadOnlyList<FriendshipRelationRow> rows = await friendRepo.GetUserRelations(userId);
		IReadOnlyDictionary<int, PersonalBlockPair> blocks = await relations.AllBlocksAsync(userId);

		int[] everyone = [.. rows.Select(r => r.UserId).Concat(blocks.Keys).Distinct()];
		if (everyone.Length == 0)
		{
			return [];
		}

		IReadOnlyDictionary<int, ProfileIdentity> identities = await profiles.ResolveAsync(userId, everyone);
		IReadOnlySet<int> suspended = await relations.SuspendedCorrespondentsAsync(userId, everyone);
		Dictionary<int, FriendshipRelationRow> rowOf = rows
			.GroupBy(r => r.UserId)
			.ToDictionary(g => g.Key, g => g.First());

		List<FriendshipDTO> projected = [];
		foreach (int otherId in everyone)
		{
			rowOf.TryGetValue(otherId, out FriendshipRelationRow? row);
			PersonalBlockPair pair = blocks.TryGetValue(otherId, out PersonalBlockPair p) ? p : PersonalBlockPair.None;
			ProfileIdentity identity = identities.TryGetValue(otherId, out ProfileIdentity? i) ? i : ProfileIdentity.Unknown(otherId);

			PersonalRelationChange view = PersonalRelationProjection.Project(
				otherId, identity, row?.Status, row?.IsInitiator ?? false, pair, suspended.Contains(otherId));

			projected.Add(new FriendshipDTO(
				view.UserId, view.Profile.Name, view.Profile.Phone, view.FriendshipStatus, view.IsInitiator,
				view.Profile.IsKnown, view.BlockedByMe, view.CorrespondenceSuspended));
		}

		IEnumerable<FriendshipDTO> result = projected;
		if (status.HasValue)
		{
			result = result.Where(f => f.FriendshipStatus == (int)status.Value);
		}

		if (isInitiator.HasValue)
		{
			result = result.Where(f => f.IsInitiator == isInitiator.Value);
		}

		return [.. result];
	}

	/// <summary>
	/// Updates the status of a friendship.
	/// </summary>
	/// <param name="senderUserId">The id of the user who sent the friend request.</param>
	/// <param name="targetUserId">The targeted user id (receiver).</param>
	/// <param name="newStatus">The status to update with.</param>
	public async Task<Result> RespondToFriendRequest(int senderUserId, int targetUserId, FriendshipStatus newStatus, ClaimsPrincipal actingUser)
	{
		// Stage 09: blocking is no longer a legacy status write. It is a directional record with an
		// explicit blocker (Services/Contacts), so that the request's SENDER can block too and so that
		// lifting it restores the relation it overlays instead of guessing a previous status. This
		// endpoint stays the blocked-from-a-request entrypoint the existing client already uses; the rule,
		// the write, the trust re-check and both live copies all live in the one writer.
		if (newStatus is FriendshipStatus.Blocked)
		{
			Result<PersonalRelationChange> blocked = await personalRelations.BlockAsync(actingUser, senderUserId);
			return blocked.IsSuccess
				? Result.Success()
				: Result.Failure(blocked.Error, (HttpStatusCode)blocked.StatusCode);
		}

		FriendshipEntity? friendship = await friendRepo.GetSpecificFriendshipByUserIds(senderUserId, targetUserId);

		if (friendship is null)
			return Result.Failure("Could not find a friend request.", HttpStatusCode.NotFound);

		if (newStatus is FriendshipStatus.Pending)
			return Result.Failure("You cannot change the status to pending.", HttpStatusCode.Forbidden);

		/******** [CHAT-23] History of Friendship updates ********/

		//if (friendship.Status is FriendshipStatus.Blocked or FriendshipStatus.Rejected &&
		//	friendship.ModifiedBy == senderUserId)
		//	return Result.Failure("You cannot change the status.", HttpStatusCode.Forbidden);

		// Re-validated, locked, immediately before the status change actually commits - see
		// TrustedMutation's own doc comment; the broadcast to the original sender below only runs after.
		FriendshipStatus visibleStatus = newStatus;
		Result? unchanged = null;
		TrustCheckResult trust = await TrustedMutation.RunAsync(dbContext, trustChecker, actingUser, async () =>
		{
			bool wasSuspended = await PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync(
				dbContext, relations, senderUserId, targetUserId, default);

			// The request may have been answered, withdrawn or sent again the other way round while this waited.
			await dbContext.Entry(friendship).ReloadAsync();
			if (friendship.SenderUserId != senderUserId)
			{
				unchanged = Result.Failure("Could not find a friend request.", HttpStatusCode.NotFound);
				return;
			}

			if (friendship.Status != FriendshipStatus.Pending)
			{
				// A retry after a lost response repeats the committed answer; it must not announce it twice.
				unchanged = friendship.Status == newStatus
					? Result.Success()
					: Result.Failure("This friend request is no longer pending.", HttpStatusCode.Conflict);
				return;
			}

			if ((await relations.BlocksBetweenAsync(senderUserId, targetUserId)).AnyBlock)
				visibleStatus = FriendshipStatus.Blocked;

			friendship.Status = newStatus;
			if (newStatus is FriendshipStatus.Accepted)
				notificationDispatcher.StageFriendAccepted(senderUserId, targetUserId);
			else if (newStatus is FriendshipStatus.Rejected)
				notificationDispatcher.StageFriendRejected(senderUserId, targetUserId);
			await friendRepo.SaveChangesAsync();
			await PersonalCorrespondenceJournal.AppendIfFlippedAsync(
				dbContext, relations, senderUserId, targetUserId, wasSuspended, DateTime.UtcNow, default);
		});

		if (!trust.IsTrusted)
		{
			return Result.Failure("Session is not currently trusted.", HttpStatusCode.Unauthorized);
		}

		if (unchanged is not null)
			return unchanged;

		await hubContext.Clients.GetUserById(senderUserId).SendAsync(FriendRequestAnswer, new FriendRequestModelAnswerModel(targetUserId, (int)visibleStatus));
		// The answer can flip the v1 send right on both accounts, so the responder's other devices need
		// the signal too; their copy names the request's sender, the contact whose status changed for them.
		await hubContext.Clients.GetUserById(targetUserId).SendAsync(FriendRequestAnswer, new FriendRequestModelAnswerModel(senderUserId, (int)visibleStatus));

		return Result.Success();
	}
}
