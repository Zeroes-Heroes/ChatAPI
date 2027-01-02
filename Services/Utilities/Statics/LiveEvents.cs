namespace Services.Utilities.Statics;

public static class LiveEvents
{
	public static readonly string FriendRequestAnswer = "friend-request-answer";
	public static readonly string NewFriendRequest = "friend-request";
	public static readonly string ChatCreated = "chat-created";

	public static readonly string ChatMembershipChanged = "chat-membership-changed";
	public static readonly string PersonalRelationChanged = "personal-relation-changed";
	public static readonly string MessageStatusUpdate = "message-status-update";

	/// <summary>Client event name for a wire SessionControlEvent, sent to <see cref="SessionGroupFormat"/>'s group - see Services/Sessions/Service/SessionRevocationNotifier.cs.</summary>
	public static readonly string SessionControl = "session-control";

	public static readonly string SyncChange = "sync-change";

	public static readonly string SyncDeviceGroupFormat = "sync-device:{0}";

	/// <summary>
	/// The narrower address every connection ALSO joins, for its own local instance (one SQLite copy).
	/// Private per-device progress - what a device itself reported about storing/receiving a message - is
	/// published only here: a registration can hold several instances over its life (clearing the local
	/// database makes a new one), and one copy's progress is not another's. A device registration belongs
	/// to exactly one account context and a local instance to exactly one registration, so this group is
	/// per-copy, per-device AND fresh-start isolated.
	/// </summary>
	public static readonly string SyncInstanceGroupFormat = "sync-instance:{0}";

	public static readonly string SessionGroupFormat = "session:{0}";
}
