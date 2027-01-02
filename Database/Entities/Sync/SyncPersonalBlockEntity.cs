namespace Database.Entities.Sync;

public class SyncPersonalBlockEntity
{
	public SyncPersonalBlockEntity(int blockerUserId, int subjectUserId, DateTime createdAtUtc)
	{
		BlockerUserId = blockerUserId;
		SubjectUserId = subjectUserId;
		CreatedAtUtc = createdAtUtc;
	}

	private SyncPersonalBlockEntity() { }

	/// <summary>The person who blocked. Part of the primary key together with <see cref="SubjectUserId"/>.</summary>
	public int BlockerUserId { get; set; }

	/// <summary>The person who is blocked.</summary>
	public int SubjectUserId { get; set; }

	/// <summary>When the block currently in force (or the last one) was established.</summary>
	public DateTime CreatedAtUtc { get; set; }

	/// <summary>Null while the block is in force. Set when it is lifted; a later re-block clears it again.</summary>
	public DateTime? LiftedAtUtc { get; set; }

	public virtual UserEntity Blocker { get; set; } = null!;
	public virtual UserEntity Subject { get; set; } = null!;

	public bool IsActive => LiftedAtUtc is null;
}
