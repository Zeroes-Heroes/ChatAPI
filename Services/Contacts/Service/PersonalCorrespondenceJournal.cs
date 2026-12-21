using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Database.Sequencing;
using Microsoft.EntityFrameworkCore;
using Services.Contacts.Interface;
using Services.Membership;

namespace Services.Contacts.Service;

/// <summary>
/// Tells v1 devices that the per-account send right of a personal chat (<c>ChatSnapshot.CanSendNewMessages</c>)
/// flipped. The relation writers call it inside their own trusted transaction, after their write: when
/// the suspension between the two people changed, every projected Direct chat between them gets one
/// <see cref="SyncChangeKind.Chat"/> journal change, and each active stint's account one catalog entry,
/// so both the chat stream and the catalog stream carry the new snapshot. Groups are never touched -
/// "Личното блокиране запазва активното участие и кореспонденцията в общи групи".
///
/// Lock order stays account -&gt; device -&gt; session -&gt; chat -&gt; catalog: the caller already holds its
/// device/session rows, chat counters are taken in ascending chat id and catalog counters last, in
/// ascending legacy user id, as the membership writer takes them.
/// </summary>
public static class PersonalCorrespondenceJournal
{
	public static async Task<bool> IsSuspendedAsync(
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
