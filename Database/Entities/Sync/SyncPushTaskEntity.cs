using Database.Enums.Sync;

namespace Database.Entities.Sync;

/// <summary>
/// One delayed push for one event, written when the event happens and dispatched once
/// <see cref="DueAtUtc"/> has passed. Recipients, rights, read state, presence and device settings are
/// decided at dispatch, not here.
/// </summary>
public class SyncPushTaskEntity
{
	public SyncPushTaskEntity(SyncPushKind kind, int subjectUserId, DateTime createdAtUtc, DateTime dueAtUtc)
	{
		Kind = kind;
		SubjectUserId = subjectUserId;
		Status = SyncPushTaskStatus.Pending;
		CreatedAtUtc = createdAtUtc;
		DueAtUtc = dueAtUtc;
	}

	private SyncPushTaskEntity() { }

	public long Id { get; set; }

	public SyncPushKind Kind { get; set; }

	/// <summary>The legacy user the push is about: the sender, chat creator, requester or blocker. Never a recipient.</summary>
	public int SubjectUserId { get; set; }

	public int? LegacyChatId { get; set; }

	public string? SyncMessageId { get; set; }

	public int? LegacyMessageId { get; set; }

	public SyncPushTaskStatus Status { get; set; }

	public DateTime CreatedAtUtc { get; set; }

	public DateTime DueAtUtc { get; set; }

	/// <summary>Set while the task waits for a retry; null means "as soon as it is due".</summary>
	public DateTime? NextAttemptAtUtc { get; set; }

	/// <summary>Claims, for diagnostics.</summary>
	public int AttemptCount { get; set; }

	/// <summary>Provider failures; the task stops at the configured maximum. A presence deferral is not a failure.</summary>
	public int FailureCount { get; set; }

	public string? LeaseOwner { get; set; }

	public DateTime? LeasedUntilUtc { get; set; }

	public string? LastError { get; set; }

	public DateTime? CompletedAtUtc { get; set; }

	public virtual ICollection<SyncPushTaskRecipientEntity> Recipients { get; set; } = [];
}
