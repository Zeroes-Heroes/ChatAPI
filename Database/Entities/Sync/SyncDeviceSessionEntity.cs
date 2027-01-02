namespace Database.Entities.Sync;

public class SyncDeviceSessionEntity
{
	public SyncDeviceSessionEntity(
		string id, string accountId, string deviceRegistrationId, string localInstanceId, DateTime createdAtUtc,
		long trustVersionAtIssuance, byte[] currentRefreshTokenHash, DateTime? refreshTokenExpiresAtUtc)
	{
		Id = id;
		AccountId = accountId;
		DeviceRegistrationId = deviceRegistrationId;
		LocalInstanceId = localInstanceId;
		CreatedAtUtc = createdAtUtc;
		TrustVersionAtIssuance = trustVersionAtIssuance;
		CurrentRefreshTokenHash = currentRefreshTokenHash;
		RefreshTokenExpiresAtUtc = refreshTokenExpiresAtUtc;
	}

	private SyncDeviceSessionEntity() { }

	/// <summary>The wire SessionId.</summary>
	public string Id { get; set; } = null!;

	public string AccountId { get; set; } = null!;

	public string DeviceRegistrationId { get; set; } = null!;

	public string LocalInstanceId { get; set; } = null!;

	public DateTime CreatedAtUtc { get; set; }

	public long TrustVersionAtIssuance { get; set; }

	public DateTime? EndedAtUtc { get; set; }

	/// <summary>SHA-256 of the current raw opaque refresh-token secret. Compared with a constant-time comparison (<see cref="System.Security.Cryptography.CryptographicOperations.FixedTimeEquals"/>) in <see cref="Services.Sessions.Interface.IRefreshTokenService"/>, never a plain <c>==</c>/SQL-index equality alone for the decisive accept check. Null once no further refresh is possible (ended session).</summary>
	public byte[]? CurrentRefreshTokenHash { get; set; }

	public DateTime? RefreshTokenExpiresAtUtc { get; set; }

	/// <summary>The RefreshOperationId of the rotation that produced <see cref="CurrentRefreshTokenHash"/>, or null if this session has never rotated. Lets a lookup distinguish "retry of the rotation that produced the CURRENT token" without a second table scan.</summary>
	public string? LastRotationOperationId { get; set; }

	public DateTime? LastRotationAtUtc { get; set; }

	public virtual SyncAccountEntity Account { get; set; } = null!;
	public virtual SyncDeviceRegistrationEntity DeviceRegistration { get; set; } = null!;
	public virtual SyncLocalInstanceEntity LocalInstance { get; set; } = null!;
	public virtual ICollection<SyncRefreshTokenRotationEntity> Rotations { get; set; } = [];
}
