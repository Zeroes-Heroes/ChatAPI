using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.Extensions.Options;
using Services.NotificationDispatch.Interface;
using Services.Push;

namespace Services.NotificationDispatch.Service
{
	/// <inheritdoc/>
	public class NotificationDispatchService(AppDbContext db, IOptions<PushOptions> options, TimeProvider timeProvider) : INotificationDispatch
	{
		public void StageNewSyncMessage(int legacyChatId, string messageId, int senderUserId)
		{
			SyncPushTaskEntity task = NewTask(SyncPushKind.Message, senderUserId);
			task.LegacyChatId = legacyChatId;
			task.SyncMessageId = messageId;
			db.SyncPushTasks.Add(task);
		}

		public void StageNewLegacyMessage(int legacyChatId, int messageId, int senderUserId)
		{
			SyncPushTaskEntity task = NewTask(SyncPushKind.LegacyMessage, senderUserId);
			task.LegacyChatId = legacyChatId;
			task.LegacyMessageId = messageId;
			db.SyncPushTasks.Add(task);
		}

		public void StageNewChat(int[] chatParticipantIds, int chatCreatorId, int chatId) =>
			Stage(SyncPushKind.NewChat, chatCreatorId, chatId, chatParticipantIds);

		public void StageFriendRequest(int receiverUserId, int requestSenderId) =>
			Stage(SyncPushKind.FriendRequest, requestSenderId, null, [receiverUserId]);

		public void StageFriendAccepted(int notificationRecipientId, int requestSenderId) =>
			Stage(SyncPushKind.FriendAccepted, requestSenderId, null, [notificationRecipientId]);

		public void StageFriendRejected(int notificationRecipientId, int requestSenderId) =>
			Stage(SyncPushKind.FriendRejected, requestSenderId, null, [notificationRecipientId]);

		public void StageBlocked(int notificationRecipientId, int blockerUserId) =>
			Stage(SyncPushKind.Blocked, blockerUserId, null, [notificationRecipientId]);

		private SyncPushTaskEntity NewTask(SyncPushKind kind, int subjectUserId)
		{
			DateTime now = timeProvider.GetUtcNow().UtcDateTime;
			return new SyncPushTaskEntity(kind, subjectUserId, now, now.AddSeconds(options.Value.DelaySeconds));
		}

		private void Stage(SyncPushKind kind, int subjectUserId, int? legacyChatId, int[] recipientUserIds)
		{
			int[] recipients = [.. recipientUserIds.Where(id => id != subjectUserId).Distinct()];
			if (recipients.Length == 0)
			{
				return;
			}

			SyncPushTaskEntity task = NewTask(kind, subjectUserId);
			task.LegacyChatId = legacyChatId;
			foreach (int recipient in recipients)
			{
				task.Recipients.Add(new SyncPushTaskRecipientEntity(0, recipient));
			}

			db.SyncPushTasks.Add(task);
		}
	}
}
