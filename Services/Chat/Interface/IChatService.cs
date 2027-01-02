using System.Security.Claims;
using Services.Chat.Models.CreateChat;
using Services.Chat.Models.Events;
using Services.Chat.Models.GetChats;
using Services.Utilities;

namespace Services.Chat.Interface;

public interface IChatService
{
	Task<Result> CreateChat(CreateChatRequest createChatRequestModel, int chatCreatorId, ClaimsPrincipal actingUser);
	/// <param name="actingUser">The caller's own principal - its AccountContextId decides both the fresh-start legacy boundary and the membership rights, through the one shared check (<see cref="Services.Membership.Interface.IChatAccessAuthority"/>); a user id alone cannot.</param>
	Task<Result<GetChatsResponse[]>> GetChats(int userId, ClaimsPrincipal actingUser);
	Task SendEventChatCreated(ChatCreatedEvent chatCreatedEventModel);
}
