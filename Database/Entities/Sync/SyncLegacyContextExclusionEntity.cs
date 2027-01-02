namespace Database.Entities.Sync;

public class SyncLegacyContextExclusionEntity
{
	public SyncLegacyContextExclusionEntity(string accountId, int legacyChatId, DateTime createdAtUtc)
	{
		AccountId = accountId;
		LegacyChatId = legacyChatId;
		CreatedAtUtc = createdAtUtc;
	}

	private SyncLegacyContextExclusionEntity() { }

	/// <summary>The NEW context the exclusion applies to.</summary>
	public string AccountId { get; set; } = null!;

	public int LegacyChatId { get; set; }

	public DateTime CreatedAtUtc { get; set; }

	public virtual SyncAccountEntity Account { get; set; } = null!;
}
