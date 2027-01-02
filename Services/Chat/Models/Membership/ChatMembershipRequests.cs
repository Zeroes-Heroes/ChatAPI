using Database.Enums.Sync;

namespace Services.Chat.Models.Membership;

public class AddChatMembersRequest
{
	public int ChatId { get; set; }

	public int[] UserIds { get; set; } = [];

	public SyncSharedHistoryPeriod SharedHistory { get; set; } = SyncSharedHistoryPeriod.None;

	/// <summary>
	/// Fixed offset east of UTC in minutes for <see cref="SyncSharedHistoryPeriod.CurrentCalendarDay"/>.
	/// The server uses midnight at this offset and shares at most the last 24 hours.
	/// </summary>
	public int TimeZoneOffsetMinutes { get; set; }
}

public class RemoveChatMemberRequest
{
	public int ChatId { get; set; }

	public int UserId { get; set; }
}

public class LeaveChatRequest
{
	public int ChatId { get; set; }
}

public class ConfirmArchiveStoredRequest
{
	public int ChatId { get; set; }

	public int[] MessageIds { get; set; } = [];
}
