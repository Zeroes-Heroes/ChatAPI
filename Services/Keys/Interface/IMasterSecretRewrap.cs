using Services.Keys.Models;

namespace Services.Keys.Interface;

/// <summary>
/// Moves the records an older master secret protects to the current one: message keys, recovery
/// envelopes, escrowed author keys and protected refresh replies. It re-encrypts the protection only - never the raw key, the
/// message, its signed package, its id or anybody's rights - so the old secret can be retired once
/// nothing is left under it.
/// </summary>
public interface IMasterSecretRewrap
{
	/// <summary>The most records one call may move.</summary>
	const int MaxPerCall = 1000;

	/// <summary>
	/// Moves up to <paramref name="max"/> records. Commits in small portions, so an interrupted call keeps
	/// what it has done and is simply repeated. Rows another call or replica holds are skipped, never
	/// waited for. A record that cannot be opened is left unchanged and counted as failed.
	/// </summary>
	Task<RewrapResult> RewrapAsync(int max, CancellationToken ct = default);
}
