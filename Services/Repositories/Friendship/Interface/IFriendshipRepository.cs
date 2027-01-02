using Database.Entities;
using Database.Enums;
using Services.Friendship.Models;
using Services.Repositories.Base.Interface;

namespace Services.Repositories.Friendship.Interface;

public interface IFriendshipRepository : IBaseRepository
{
	void AddFriendship(int senderUserId, int targetUserId);
	Task<FriendshipEntity?> GetSpecificFriendshipByUserIds(int senderUserId, int targetUserId);
	Task<FriendshipEntity?> GetAnyFriendshipByUserIds(params int[] userIds);
	Task<IReadOnlyList<FriendshipRelationRow>> GetUserRelations(int userId);
	/// <summary>Whether every one of these other users is an accepted contact of <paramref name="userId"/>.</summary>
	Task<bool> AreAllFriendsOf(int userId, IReadOnlyCollection<int> otherUserIds);
}
