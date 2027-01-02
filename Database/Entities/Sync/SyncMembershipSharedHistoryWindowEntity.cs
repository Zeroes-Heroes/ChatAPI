using Database.Enums.Sync;

namespace Database.Entities.Sync;

public class SyncMembershipSharedHistoryWindowEntity
{
	public SyncMembershipSharedHistoryWindowEntity(
		string membershipId, DateTime fromUtc, DateTime throughUtc,
		SyncSharedHistoryPeriod selectedPeriod, long grantedAtChangeSequence, DateTime grantedAtUtc)
	{
		MembershipId = membershipId;
		FromUtc = fromUtc;
		ThroughUtc = throughUtc;
		SelectedPeriod = selectedPeriod;
		GrantedAtChangeSequence = grantedAtChangeSequence;
		GrantedAtUtc = grantedAtUtc;
	}

	private SyncMembershipSharedHistoryWindowEntity() { }

	public long Id { get; set; }

	public string MembershipId { get; set; } = null!;

	/// <summary>Inclusive lower bound: the later of the chosen period's start and the start of the adder's own permitted range this window was cut from.</summary>
	public DateTime FromUtc { get; set; }

	/// <summary>Inclusive upper bound. Never open: a shared window is always closed at the add (anything after that is the participation window's business).</summary>
	public DateTime ThroughUtc { get; set; }

	public SyncSharedHistoryPeriod SelectedPeriod { get; set; }

	/// <summary>The chat change sequence of the Added event that granted this window, so the grant is locatable in the chat's own journal.</summary>
	public long GrantedAtChangeSequence { get; set; }

	public DateTime GrantedAtUtc { get; set; }

	public virtual SyncMembershipEntity Membership { get; set; } = null!;
}
