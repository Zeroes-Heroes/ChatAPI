namespace Services.NotificationDispatch.Interface
{
	/// <summary>
	/// Writes the durable delayed push task of an event (plan/19-push.md: "Push се създава от ново събитие").
	/// Nothing is sent here: <see cref="Services.Push.Interface.IPushDispatchService"/> decides recipients,
	/// rights, read state, settings and presence when the task is due.
	/// </summary>
	public interface INotificationDispatch
	{
		/// <summary>Adds the task of an accepted v1 message to the caller's unit of work; the caller's own save commits it with the message.</summary>
		void StageNewSyncMessage(int legacyChatId, string messageId, int senderUserId);

		/// <summary>Adds the task of a legacy message to the caller's unit of work; the caller's own save commits it with the message.</summary>
		void StageNewLegacyMessage(int legacyChatId, int messageId, int senderUserId);

		/// <summary>
		/// Adds the task of a created chat to the caller's unit of work, addressed to every participant except the
		/// creator. Like the friend and block events below, the caller's own save inside the event's transaction commits it with the event.
		/// </summary>
		void StageNewChat(int[] chatParticipantIds, int chatCreatorId, int chatId);
		void StageFriendRequest(int receiverUserId, int requestSenderId);
		void StageFriendAccepted(int notificationRecipientId, int requestSenderId);
		void StageFriendRejected(int notificationRecipientId, int requestSenderId);
		void StageBlocked(int notificationRecipientId, int blockerUserId);
	}
}
