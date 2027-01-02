namespace Database.Entities.Sync;

public class SyncAccountEntity
{
	public SyncAccountEntity(string id, int legacyUserId, DateTime createdAtUtc)
	{
		Id = id;
		LegacyUserId = legacyUserId;
		CreatedAtUtc = createdAtUtc;
	}

	private SyncAccountEntity() { }

	public string Id { get; set; } = null!;

	public int LegacyUserId { get; set; }

	public DateTime CreatedAtUtc { get; set; }

	/// <summary>Null means this is the current/active context for its LegacyUserId. Set once a fresh context supersedes it; the row and its data are retained, not deleted.</summary>
	public DateTime? EndedAtUtc { get; set; }

	public bool RevocationBarrierActive { get; set; }

	public string? PreviousAccountId { get; set; }

	public string? FreshStartOperationId { get; set; }

	public virtual UserEntity LegacyUser { get; set; } = null!;
	public virtual ICollection<SyncDeviceRegistrationEntity> Devices { get; set; } = [];
	public virtual ICollection<SyncMembershipEntity> Memberships { get; set; } = [];
	public virtual SyncAccountCatalogCounterEntity? CatalogCounter { get; set; }
}
