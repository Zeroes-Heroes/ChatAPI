using Database.Context;

namespace Services.Keys.Interface;

/// <summary>
/// Tells a master secret mounted with the wrong bytes from a damaged record: both fail authentication, but
/// only the first one makes every record of its version unreadable, and only until the file is corrected.
/// </summary>
public interface IMasterSecretCheck
{
	/// <summary>
	/// Verifies the current secret before anything is written with it, and records how to recognise it from
	/// now on. Versions of older records are recorded with it while their secrets are mounted.
	/// </summary>
	/// <exception cref="MasterSecretMismatchException">The records of this version were protected with other bytes.</exception>
	/// <exception cref="MasterSecretUnavailableException">The current secret is not mounted or not readable.</exception>
	Task EstablishAsync(AppDbContext db, CancellationToken ct = default);

	/// <summary>
	/// Whether a record of this version that failed authentication is itself damaged. <c>false</c>: the mounted
	/// secret is the wrong one, and it is read again on the next use.
	/// </summary>
	Task<bool> IsRightSecretAsync(AppDbContext db, string version, CancellationToken ct = default);
}
