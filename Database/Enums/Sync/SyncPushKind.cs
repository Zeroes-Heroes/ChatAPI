namespace Database.Enums.Sync;

public enum SyncPushKind
{
	Message = 1,
	LegacyMessage = 2,
	NewChat = 3,
	FriendRequest = 4,
	FriendAccepted = 5,
	FriendRejected = 6,
	Blocked = 7,
}
