using Database.Enums;

namespace Services.Friendship.Models;

public record FriendshipDTO(
	int UserId,
	string Name,
	string Phone,
	int FriendshipStatus,
	bool IsInitiator,
	bool IsKnown = true,
	bool BlockedByMe = false,
	bool CorrespondenceSuspended = false);

public record FriendshipRelationRow(int UserId, string Name, string Phone, FriendshipStatus Status, bool IsInitiator);
