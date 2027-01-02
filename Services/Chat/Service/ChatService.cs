using System.Net;
using System.Security.Claims;
using Database.Context;
using Database.Entities;
using Microsoft.AspNetCore.SignalR;
using Services.Chat.Interface;
using Services.Chat.Models.CreateChat;
using Services.Chat.Models.Events;
using Services.Chat.Models.GetChats;
using Services.Contacts.Service;
using Services.Hubs;
using Services.Membership;
using Services.Membership.Interface;
using Services.Membership.Models;
using Services.NotificationDispatch.Interface;
using Services.Repositories.Chat.Interface;
using Services.Repositories.Friendship.Interface;
using Services.Repositories.User.Interface;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Statuses.Interface;
using Services.Utilities;
using static Services.Utilities.Statics.LiveEvents;

namespace Services.Chat.Service;

internal class ChatService(
	IChatRepository chatRepository, IUserRepository userRepository, IFriendshipRepository friendshipRepository,
	IHubContext<BaseHub> hubContext, INotificationDispatch notificationDispatch,
	AppDbContext dbContext, ISessionTrustChecker trustChecker,
	IChatMembershipService membershipService, IChatAccessAuthority accessAuthority,
	IMessageStatusService statuses) : IChatService
{
	public async Task<Result> CreateChat(CreateChatRequest createChatRequest, int chatCreatorId, ClaimsPrincipal actingUser)
	{
		if (SyncChatIdentity.ProjectName(createChatRequest.ChatName) != createChatRequest.ChatName)
			return Result.Failure($"Chat names may contain at most {Database.Entities.Sync.SyncChatEntity.MaxNameLength} characters.", HttpStatusCode.BadRequest);

		int[] participants = [.. createChatRequest.UserIds.Distinct()];

		Result? refusal = ValidateCreateChatRequest(participants, chatCreatorId);
		if (refusal is not null)
			return refusal;

		ChatEntity? chatEntity = null;
		TrustCheckResult trust;
		try
		{
			trust = await TrustedMutation.RunAsync(dbContext, trustChecker, actingUser,
				() => membershipService.LockMembershipAccountsAsync(null, participants, default), async () =>
			{
				// The creator chooses among its own accepted contacts; the others may be strangers to each other. An
				// id nobody has is no contact either and gets the same answer, so ids cannot be probed.
				int[] others = [.. participants.Where(id => id != chatCreatorId).Order()];
				foreach (int other in others)
				{
					await SyncChatIdentity.LockKeyAsync(dbContext, PersonalCorrespondenceJournal.PairKey(chatCreatorId, other), default);
				}

				if (!await friendshipRepository.AreAllFriendsOf(chatCreatorId, others))
					throw new ChatMembershipRefusedException("Chats can only be created with friends.", HttpStatusCode.BadRequest);

				UserEntity[] userEntities = await userRepository.GetUsers(participants);
				await membershipService.GuardChatCreationAsync(chatCreatorId, participants);
				chatEntity = await chatRepository.AddChat(new ChatEntity(createChatRequest.ChatName, userEntities));
				await membershipService.ProjectCreatedChatAsync(chatEntity.Id, chatEntity.Name, participants);
				notificationDispatch.StageNewChat(participants, chatCreatorId, chatEntity.Id);
				await dbContext.SaveChangesAsync();
			});
		}
		catch (ChatMembershipRefusedException ex)
		{
			// Rolled back with nothing written - the refusal escaped before TrustedMutation's commit.
			return Result.Failure(ex.Message, ex.Status);
		}

		if (!trust.IsTrusted)
		{
			return Result.Failure("Session is not currently trusted.", HttpStatusCode.Unauthorized);
		}

		ChatCreatedEvent chatCreatedEvent = new(chatEntity!.Id, chatEntity.Name, chatEntity.Users.Select(u => u.Id).ToArray());
		await SendEventChatCreated(chatCreatedEvent);

		return Result.Success();
	}

	private static Result? ValidateCreateChatRequest(int[] participants, int chatCreatorId)
	{
		if (participants.Length < 2)
			return Result.Failure("Can't create a chat with less than two users.", HttpStatusCode.BadRequest);

		if (!participants.Contains(chatCreatorId))
			return Result.Failure("The chat's participants must include you.", HttpStatusCode.BadRequest);

		// The authoritative duplicate check is IChatMembershipService.GuardChatCreationAsync, under the
		// participant-set lock inside the write transaction (the legacy chatRepository.DoesChatExist query
		// answers a different question now: the legacy row keeps every PAST participant, so it would reject
		// a set that is no longer anyone's active composition).
		return null;
	}

	public async Task<Result<GetChatsResponse[]>> GetChats(int userId, ClaimsPrincipal actingUser)
	{
		bool doesUserExist = await userRepository.DoesUserExist(userId);

		if (!doesUserExist)
			return Result<GetChatsResponse[]>.Failure("Unable to get chat's for the user.", HttpStatusCode.BadRequest);

		ChatEntity[] chats = await chatRepository.GetChats(userId);
		int[] chatIds = [.. chats.Select(c => c.Id)];

		IReadOnlyDictionary<int, ChatAccess> access = await accessAuthority.GetManyAsync(actingUser, chatIds);
		IReadOnlyDictionary<int, ChatMembershipView> views = await membershipService.DescribeAsync(actingUser, chatIds);

		IReadOnlyDictionary<int, long> unread = await statuses.UnreadCountsAsync(actingUser, chatIds);

		List<GetChatsResponse> chatsResponse = [];
		foreach (ChatEntity chat in chats)
		{
			if (!access.TryGetValue(chat.Id, out ChatAccess? chatAccess) || !chatAccess.CanRead)
			{
				continue;
			}

			if (!views.TryGetValue(chat.Id, out ChatMembershipView? view))
			{
				view = new ChatMembershipView(chat.Users.Count > 2, IsArchived: false, [.. chat.Users.Select(u => u.Id)]);
			}

			chatsResponse.Add(new GetChatsResponse(
				chat.Id, chat.Name!, [.. view.MemberLegacyUserIds], view.IsGroup, view.IsArchived, chatAccess.CanSendNewMessages,
				// Absent (null), not zero, for a chat with no counter: the client keeps its own local count
				// there rather than being told the chat is read.
				unread.TryGetValue(chat.Id, out long count) ? count : null));
		}

		return Result<GetChatsResponse[]>.Success([.. chatsResponse]);
	}

	public Task SendEventChatCreated(ChatCreatedEvent chatCreatedEvent) =>
		hubContext.Clients.GetUsersByIds(chatCreatedEvent.UserIds).SendAsync(ChatCreated, chatCreatedEvent);
}
