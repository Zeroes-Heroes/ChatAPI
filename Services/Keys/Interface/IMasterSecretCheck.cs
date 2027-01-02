using Database.Context;

namespace Services.Keys.Interface;

/// <summary>
/// Tells a master secret mounted with the wrong bytes from a damaged record: both fail authentication, but
/// only the first one makes every record of its version unreadable, and only until the file is corrected.
/// A version without a check record is judged by its other records: a secret that does not open most of them
/// is treated as the wrong one, because what it leaves out would be left out silently.
/// </summary>
public interface IMasterSecretCheck
{
	/// <summary>
	/// Verifies the current secret before anything is written with it, and records how to recognise it from
	/// now on.
	/// </summary>
	/// <exception cref="MasterSecretMismatchException">The secret is not proven to be the right one.</exception>
	/// <exception cref="MasterSecretUnavailableException">The current secret is not mounted or not readable.</exception>
	Task EstablishAsync(AppDbContext db, CancellationToken ct = default);

	/// <summary>
	/// Records how to recognise the secret of each older version that still protects records and has no check
	/// record. Call it only after <see cref="EstablishAsync"/>. Best effort: a version whose secret is missing or
	/// not proven keeps being judged by its records.
	/// </summary>
	Task EstablishOlderAsync(AppDbContext db, CancellationToken ct = default);

	/// <summary>
	/// Whether a record of this version that failed authentication is itself damaged. <c>false</c>: the mounted
	/// secret is wrong or not proven to be the right one, and it is read again on the next use.
	/// </summary>
	Task<bool> IsRightSecretAsync(AppDbContext db, string version, CancellationToken ct = default);
}
