using Database.Enums.Sync;

namespace Database.Entities.Sync;

/// <summary>
/// One person of a push task. A row with an <see cref="Outcome"/> other than
/// <see cref="SyncPushOutcome.SentToSome"/> is final: a retried task never decides
/// or sends to that person again. A row without one is an addressed recipient still waiting (events that
/// name their recipients up front); message pushes derive their recipients from the rights at dispatch.
/// </summary>
public class SyncPushTaskRecipientEntity
{
	public SyncPushTaskRecipientEntity(long taskId, int recipientUserId)
	{
		TaskId = taskId;
		RecipientUserId = recipientUserId;
	}

	private SyncPushTaskRecipientEntity() { }

	public long TaskId { get; set; }

	public int RecipientUserId { get; set; }

	public SyncPushOutcome? Outcome { get; set; }

	public DateTime? DecidedAtUtc { get; set; }

	public virtual SyncPushTaskEntity Task { get; set; } = null!;
}
