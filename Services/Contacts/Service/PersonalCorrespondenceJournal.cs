using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Database.Sequencing;
using Microsoft.EntityFrameworkCore;
using Services.Contacts.Interface;
using Services.Membership;

namespace Services.Contacts.Service;

/// <summary>
/// Journals a flip of the per-account send right of a personal chat (<c>ChatSnapshot.CanSendNewMessages</c>)
/// for both streams. Groups are never touched - "Личното блокиране запазва активното участие и
/// кореспонденцията в общи групи".
///
/// Two concurrent relation changes can lift a suspension only together (both people unblock, or one
/// unblocks while the other accepts again). Under READ COMMITTED each would read the other's state as
/// uncommitted and see no flip, so <see cref="LockPairAndReadSuspensionAsync"/> serialises every relation
/// write of the pair before the "before" state is read.
///
/// Lock order stays account -&gt; device -&gt; session -&gt; pair -&gt; chat -&gt; catalog: the caller already
/// holds its device/session rows, chat counters are taken in ascending chat id and catalog counters
/// last, in ascending legacy user id, as the membership writer takes them.
/// </summary>
public static class PersonalCorrespondenceJournal
{
	public static async Task<bool> LockPairAndReadSuspensionAsync(
		AppDbContext db, IPersonalRelationDirectory relations, int legacyUserId, int otherLegacyUserId, CancellationToken ct)
	{
		await SyncChatIdentity.LockKeyAsync(db, PairKey(legacyUserId, otherLegacyUserId), ct);
		return await IsSuspendedAsync(relations, legacyUserId, otherLegacyUserId, ct);
	}

	internal static string PairKey(int legacyUserId, int otherLegacyUserId) =>
		$"personal-relation:{Math.Min(legacyUserId, otherLegacyUserId)},{Math.Max(legacyUserId, otherLegacyUserId)}";

	private static async Task<bool> IsSuspendedAsync(
		IPersonalRelationDirectory relations, int legacyUserId, int otherLegacyUserId, CancellationToken ct) =>
		(await relations.SuspendedCorrespondentsAsync(legacyUserId, [otherLegacyUserId], ct)).Contains(otherLegacyUserId);

	public static async Task AppendIfFlippedAsync(
		AppDbContext db, IPersonalRelationDirectory relations, int legacyUserId, int otherLegacyUserId,
		bool wasSuspended, DateTime now, CancellationToken ct)
	{
		if (await IsSuspendedAsync(relations, legacyUserId, otherLegacyUserId, ct) == wasSuspended)
		{
			return;
		}

		string[] candidates = [.. (await db.Chats.AsNoTracking()
			.Where(c => c.Users.Any(u => u.Id == legacyUserId) && c.Users.Any(u => u.Id == otherLegacyUserId))
			.Select(c => c.Id)
			.ToListAsync(ct))
			.Select(SyncChatIdentity.IdOf)];

		if (candidates.Length == 0)
		{
			return;
		}

		List<string> directChats = await db.SyncChats.AsNoTracking()
			.Where(c => candidates.Contains(c.Id) && c.Kind == SyncChatKind.Direct)
			.Select(c => c.Id)
			.ToListAsync(ct);

		if (directChats.Count == 0)
		{
			return;
		}

		directChats.Sort(StringComparer.Ordinal);
		foreach (string chatId in directChats)
		{
			long sequence = await SyncSequenceAllocator.AllocateChangeSequenceAsync(db, chatId, ct);
			db.SyncChatChanges.Add(new SyncChatChangeEntity(chatId, sequence, SyncChangeKind.Chat, chatId, now));
		}

		var stints = await db.SyncMemberships.AsNoTracking()
			.Where(m => directChats.Contains(m.ChatId) && m.State == SyncMembershipState.Active && m.Account.EndedAtUtc == null)
			.Select(m => new { m.Id, m.ChatId, m.AccountId, m.Account.LegacyUserId })
			.ToListAsync(ct);

		foreach (var stint in stints
			.OrderBy(s => s.LegacyUserId)
			.ThenBy(s => s.ChatId, StringComparer.Ordinal))
		{
			long sequence = await SyncSequenceAllocator.AllocateCatalogSequenceAsync(db, stint.AccountId, ct);
			db.SyncCatalogEntries.Add(new SyncCatalogEntryEntity(stint.AccountId, sequence, stint.ChatId, SyncChangeKind.Chat, now)
			{
				ReferenceId = stint.Id,
			});
		}

		await db.SaveChangesAsync(ct);
	}
}
