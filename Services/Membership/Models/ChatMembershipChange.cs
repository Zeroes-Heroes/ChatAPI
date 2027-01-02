namespace Services.Membership.Models;

public sealed record ChatMembershipChange(
	int ChatId,
	bool IsGroup,
	bool IsArchived,
	IReadOnlyList<int> AddedUserIds,
	IReadOnlyList<int> RemovedUserIds,
	IReadOnlyList<int> LeftUserIds,
	IReadOnlyList<int> ActiveUserIds,
	int? ActorUserId);
