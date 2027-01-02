using Database.Context;
using Microsoft.EntityFrameworkCore;

namespace Services.Keys;

/// <summary>The form and recognition of a master key version id.</summary>
public static class MasterKeyVersion
{
	private const int MaxLength = 32;

	/// <summary>Restricted to a filename-safe id so a version string can never path-traverse out of the mounted directory.</summary>
	public static bool IsWellFormed(string version) =>
		version.Length is > 0 and <= MaxLength && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

	// The unreadable row itself accounts for one occurrence.
	internal static async Task<bool> IsKnownAsync(AppDbContext db, string version, CancellationToken ct) =>
		IsWellFormed(version) &&
		(await db.SyncMasterKeyChecks.AnyAsync(c => c.Version == version, ct) ||
		 await db.SyncRecoveryEnvelopes.Select(e => e.MasterKeyVersion)
			.Concat(db.SyncAuthorKeyEscrows.Select(e => e.MasterKeyVersion))
			.Concat(db.SyncMessageKeys.Select(k => k.KeyVersion))
			.Concat(db.SyncRefreshTokenRotations.Select(r => r.ProtectedReplayMasterKeyVersion))
			.Where(v => v == version).Take(2).CountAsync(ct) == 2);
}
