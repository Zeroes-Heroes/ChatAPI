namespace Database.Entities.Sync;

public class SyncMembershipHistoryGrantEntity
{
	public SyncMembershipHistoryGrantEntity(string membershipId, long fromMessageSequence, long? throughMessageSequence)
	{
		MembershipId = membershipId;
		FromMessageSequence = fromMessageSequence;
		ThroughMessageSequence = throughMessageSequence;
	}

	private SyncMembershipHistoryGrantEntity() { }

	public long Id { get; set; }

	public string MembershipId { get; set; } = null!;

	public long FromMessageSequence { get; set; }

	/// <summary>Null means "through the current end of the chat's allowed history for this stint".</summary>
	public long? ThroughMessageSequence { get; set; }

	/// <summary>Set when this range was frozen at a specific chat change position (removal), null while still open/current.</summary>
	public long? FrozenAtChangeSequence { get; set; }

	public virtual SyncMembershipEntity Membership { get; set; } = null!;
}
