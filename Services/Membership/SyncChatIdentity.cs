using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Database.Context;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;

namespace Services.Membership;

/// <summary>
/// The two primitives every membership path shares: how a legacy chat id becomes the sync chat id, and
/// the locks that serialize chat-scoped work.
/// </summary>
internal static class SyncChatIdentity
{
	/// <summary>
	/// docs/sync-contract-v1.md: "Existing numeric entity IDs become decimal strings." A group therefore
	/// keeps one ChatId through every composition change without a mapping table.
	/// </summary>
	public static string IdOf(int legacyChatId) => legacyChatId.ToString(CultureInfo.InvariantCulture);

	// PostgreSQL counts Unicode characters, including a surrogate pair as one.
	public static string? ProjectName(string? name)
	{
		if (name is null || name.Length <= SyncChatEntity.MaxNameLength)
			return name;

		int end = 0;
		foreach (Rune rune in name.EnumerateRunes().Take(SyncChatEntity.MaxNameLength))
			end += rune.Utf16SequenceLength;
		return name[..end];
	}

	public static async Task<bool> TryLockChatAsync(AppDbContext db, string chatId, CancellationToken ct)
	{
		List<Database.Entities.Sync.SyncChatSequenceCounterEntity> locked = await db.SyncChatSequenceCounters
			.FromSqlInterpolated($"""SELECT * FROM "SyncChatSequenceCounters" WHERE "ChatId" = {chatId} FOR UPDATE""")
			.AsNoTracking()
			.ToListAsync(ct);

		return locked.Count == 1;
	}

	public static Task LockKeyAsync(AppDbContext db, string key, CancellationToken ct)
	{
		long lockKey = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0);
		return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct);
	}

	/// <summary>Advisory-lock key for "a chat whose exact active participant set is this one", order-independent.</summary>
	public static string MemberSetKey(IEnumerable<int> legacyUserIds) =>
		"chat-member-set:" + string.Join(',', legacyUserIds.Distinct().Order());

	/// <summary>Advisory-lock key for projecting one legacy chat into the sync model.</summary>
	public static string ProjectionKey(int legacyChatId) => $"chat-projection:{IdOf(legacyChatId)}";
}
