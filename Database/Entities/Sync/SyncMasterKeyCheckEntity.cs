namespace Database.Entities.Sync;

/// <summary>
/// A known text protected with one version of the master secret. A mounted secret that cannot open it is
/// not the one the records of that version were protected with.
/// </summary>
public class SyncMasterKeyCheckEntity
{
	public SyncMasterKeyCheckEntity(string version, byte[] ciphertext, byte[] nonce, byte[] tag, DateTime createdAtUtc)
	{
		Version = version;
		Ciphertext = ciphertext;
		Nonce = nonce;
		Tag = tag;
		CreatedAtUtc = createdAtUtc;
	}

	private SyncMasterKeyCheckEntity() { }

	public string Version { get; set; } = null!;

	public byte[] Ciphertext { get; set; } = null!;

	public byte[] Nonce { get; set; } = null!;

	public byte[] Tag { get; set; } = null!;

	public DateTime CreatedAtUtc { get; set; }
}
