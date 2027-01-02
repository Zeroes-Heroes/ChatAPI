namespace Database.Entities.Sync;

public class SyncAuthorKeyEntity
{
	public SyncAuthorKeyEntity(
		string accountId, string chatId, string authorKeyId, string authorKeyVersion, byte[] spki,
		string registeredByDeviceRegistrationId, DateTime createdAtUtc)
	{
		AccountId = accountId;
		ChatId = chatId;
		AuthorKeyId = authorKeyId;
		AuthorKeyVersion = authorKeyVersion;
		Spki = spki;
		RegisteredByDeviceRegistrationId = registeredByDeviceRegistrationId;
		CreatedAtUtc = createdAtUtc;
	}

	private SyncAuthorKeyEntity() { }

	public string AccountId { get; set; } = null!;

	public string ChatId { get; set; } = null!;

	public string AuthorKeyId { get; set; } = null!;

	/// <summary>Canonical decimal Int64 string, like every other version on the wire.</summary>
	public string AuthorKeyVersion { get; set; } = null!;

	/// <summary>DER SubjectPublicKeyInfo for P-256. Public material: it is what recipients import to verify the saved signed bytes.</summary>
	public byte[] Spki { get; set; } = null!;

	/// <summary>Audit only - which trusted registration first published this key. Never an authorization input.</summary>
	public string RegisteredByDeviceRegistrationId { get; set; } = null!;

	public DateTime CreatedAtUtc { get; set; }

	public virtual SyncAccountEntity Account { get; set; } = null!;
	public virtual SyncChatEntity Chat { get; set; } = null!;
	public virtual SyncDeviceRegistrationEntity RegisteredByDeviceRegistration { get; set; } = null!;
}
