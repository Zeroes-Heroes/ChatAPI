using System.Security.Claims;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Contacts.Interface;
using Services.Extensions;
using Services.Membership.Interface;
using Services.Membership.Models;
using Services.Sessions;
using Services.Sessions.Interface;

namespace Services.Membership.Service;

public sealed class ChatAccessAuthority(
	AppDbContext db, IAccountContextBoundary boundary, IPersonalRelationDirectory relations) : IChatAccessAuthority
{
	public async Task<ChatAccess> GetAsync(ClaimsPrincipal caller, int legacyChatId, CancellationToken ct = default)
	{
		IReadOnlyDictionary<int, ChatAccess> map = await GetManyAsync(caller, [legacyChatId], ct);
		return map.TryGetValue(legacyChatId, out ChatAccess? access) ? access : ChatAccess.Denied;
	}

	public async Task<IReadOnlyDictionary<int, ChatAccess>> GetManyAsync(
		ClaimsPrincipal caller, IReadOnlyCollection<int> legacyChatIds, CancellationToken ct = default)
	{
		Dictionary<int, ChatAccess> result = [];
		if (legacyChatIds.Count == 0)
		{
			return result;
		}

		string? accountId = caller.FindFirstValue(SessionClaimTypes.AccountContextId);
		if (string.IsNullOrEmpty(accountId))
		{
			// Every app-session token carries this claim (Services.Sessions.Authorization.AppSessionRequirement
			// rejects a token without it before any of these surfaces is reached), so this is fail-closed
			// rather than a fallback path: nothing without an account context may read a chat.
			foreach (int chatId in legacyChatIds)
			{
				result[chatId] = ChatAccess.Denied;
			}

			return result;
		}

		IReadOnlySet<int> excluded = await boundary.ExcludedLegacyChatIdsAsync(caller, ct);

		int[] considered = [.. legacyChatIds.Where(id => !excluded.Contains(id))];
		foreach (int chatId in legacyChatIds.Where(excluded.Contains))
		{
			result[chatId] = ChatAccess.Denied;
		}

		if (considered.Length > 0)
		{
			foreach (KeyValuePair<int, ChatAccess> entry in await ResolveAsync(accountId, caller.Id(), considered, ct))
			{
				result[entry.Key] = entry.Value;
			}
		}

		return result;
	}

	public async Task<ChatAccess> GetForAccountAsync(string accountContextId, int legacyChatId, CancellationToken ct = default)
	{
		IReadOnlyDictionary<int, ChatAccess> map = await GetManyForAccountAsync(accountContextId, [legacyChatId], ct);
		return map.TryGetValue(legacyChatId, out ChatAccess? access) ? access : ChatAccess.Denied;
	}

	public async Task<IReadOnlyDictionary<int, ChatAccess>> GetManyForAccountAsync(
		string accountContextId, IReadOnlyCollection<int> legacyChatIds, CancellationToken ct = default)
	{
		Dictionary<int, ChatAccess> result = [];
		if (legacyChatIds.Count == 0)
		{
			return result;
		}

		int? legacyUserId = await db.SyncAccounts.AsNoTracking()
			.Where(a => a.Id == accountContextId)
			.Select(a => (int?)a.LegacyUserId)
			.SingleOrDefaultAsync(ct);

		IReadOnlyDictionary<int, ChatAccess> resolved = legacyUserId is null
			? new Dictionary<int, ChatAccess>()
			: await ResolveAsync(accountContextId, legacyUserId.Value, [.. legacyChatIds.Distinct()], ct);

		foreach (int chatId in legacyChatIds)
		{
			result[chatId] = resolved.TryGetValue(chatId, out ChatAccess? access) ? access : ChatAccess.Denied;
		}

		return result;
	}

	public async Task<ChatAccess> LockChatAndAuthorizeAsync(ClaimsPrincipal caller, int legacyChatId, CancellationToken ct = default)
	{
		if (db.Database.CurrentTransaction is null)
		{
			throw new InvalidOperationException(
				$"{nameof(LockChatAndAuthorizeAsync)} requires the caller's own explicit transaction; locking the chat " +
				"outside one would release the row lock before the caller's write commits.");
		}

		// The exact row SyncSequenceAllocator takes for a membership change, so the two serialize. A chat
		// with no projection has no such row and therefore no serialization point - the answer below is
		// then the unrestricted legacy one, which no membership change can invalidate because the first
		// membership change on that chat projects it (under the projection lock) before changing anything.
		await SyncChatIdentity.TryLockChatAsync(db, SyncChatIdentity.IdOf(legacyChatId), ct);

		return await GetAsync(caller, legacyChatId, ct);
	}

	public async Task<IReadOnlyList<ChatParticipantAccess>> DescribeParticipantsAsync(int legacyChatId, CancellationToken ct = default)
	{
		string chatId = SyncChatIdentity.IdOf(legacyChatId);

		List<SyncMembershipEntity> stints = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.ChatId == chatId && m.Account.EndedAtUtc == null)
			.ToListAsync(ct);

		if (stints.Count == 0)
		{
			if (await db.SyncChats.AsNoTracking().AnyAsync(c => c.Id == chatId, ct))
			{
				return [];
			}

			// Its legacy participant list IS its composition, each one unrestricted - the same fallback
			// every other answer here gives.
			List<int> legacyParticipants = await db.Chats.AsNoTracking()
				.Where(c => c.Id == legacyChatId)
				.SelectMany(c => c.Users.Select(u => u.Id))
				.ToListAsync(ct);

			return [.. legacyParticipants.Select(id => new ChatParticipantAccess(id, null, ChatAccess.UnboundedActive))];
		}

		string[] stintIds = [.. stints.Select(m => m.Id)];
		List<SyncMembershipSharedHistoryWindowEntity> sharedWindows = await db.SyncMembershipSharedHistoryWindows.AsNoTracking()
			.Where(w => stintIds.Contains(w.MembershipId))
			.ToListAsync(ct);

		List<SyncMembershipHistoryGrantEntity> grants = await db.SyncMembershipHistoryGrants.AsNoTracking()
			.Where(g => stintIds.Contains(g.MembershipId))
			.ToListAsync(ct);

		string[] accountIds = [.. stints.Select(m => m.AccountId).Distinct()];
		Dictionary<string, int> legacyUserOf = await db.SyncAccounts.AsNoTracking()
			.Where(a => accountIds.Contains(a.Id))
			.ToDictionaryAsync(a => a.Id, a => a.LegacyUserId, StringComparer.Ordinal, ct);

		List<ChatParticipantAccess> participants = [];
		foreach (IGrouping<string, SyncMembershipEntity> byAccount in stints.GroupBy(m => m.AccountId, StringComparer.Ordinal))
		{
			if (!legacyUserOf.TryGetValue(byAccount.Key, out int legacyUserId))
			{
				continue;
			}

			participants.Add(new ChatParticipantAccess(legacyUserId, byAccount.Key, BuildAccess([.. byAccount], sharedWindows, grants)));
		}

		return participants;
	}

	public async Task<IReadOnlyList<ChatParticipantAccess>> DescribeSupersededParticipantsAsync(int legacyChatId, CancellationToken ct = default)
	{
		string chatId = SyncChatIdentity.IdOf(legacyChatId);

		var stints = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.ChatId == chatId && m.Account.EndedAtUtc != null)
			.Select(m => new { Stint = m, m.Account.LegacyUserId, EndedAtUtc = m.Account.EndedAtUtc!.Value })
			.ToListAsync(ct);

		if (stints.Count == 0)
		{
			return [];
		}

		string[] stintIds = [.. stints.Select(s => s.Stint.Id)];
		List<SyncMembershipSharedHistoryWindowEntity> sharedWindows = await db.SyncMembershipSharedHistoryWindows.AsNoTracking()
			.Where(w => stintIds.Contains(w.MembershipId))
			.ToListAsync(ct);

		List<SyncMembershipHistoryGrantEntity> grants = await db.SyncMembershipHistoryGrants.AsNoTracking()
			.Where(g => stintIds.Contains(g.MembershipId))
			.ToListAsync(ct);

		List<ChatParticipantAccess> participants = [];
		foreach (var byAccount in stints.GroupBy(s => s.Stint.AccountId, StringComparer.Ordinal))
		{
			DateTime ended = byAccount.First().EndedAtUtc;
			ChatAccess access = BuildAccess([.. byAccount.Select(s => s.Stint)], sharedWindows, grants);

			LegacyHistoryWindow[] windows = [.. access.Windows
				.Where(w => w.FromUtc is null || w.FromUtc <= ended)
				.Select(w => w with { ThroughUtc = w.ThroughUtc is DateTime through && through < ended ? through : ended, IsFrozen = true })];

			long lastSequence = byAccount.Max(s => s.Stint.LastMessageSequenceAtAccountEnd)
				?? await db.SyncMessages.AsNoTracking()
					.Where(m => m.ChatId == chatId && m.CreatedAtUtc <= ended)
					.MaxAsync(m => (long?)m.MessageSequence, ct) ?? 0;
			MessageSequenceRange[] ranges = [.. access.Ranges
				.Where(r => r.From <= lastSequence)
				.Select(r => r with { Through = Math.Min(r.Through ?? lastSequence, lastSequence), IsFrozen = true })];

			participants.Add(new ChatParticipantAccess(
				byAccount.First().LegacyUserId, byAccount.Key, new ChatAccess(ChatAccessState.Frozen, windows, ranges)));
		}

		return participants;
	}

	public async Task<IReadOnlyList<int>> ActiveLegacyRecipientsAsync(
		int legacyChatId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default)
	{
		int[] candidates = [.. candidateLegacyUserIds];
		if (candidates.Length == 0)
		{
			return [];
		}

		string chatId = SyncChatIdentity.IdOf(legacyChatId);
		bool projected = await db.SyncChats.AsNoTracking().AnyAsync(c => c.Id == chatId, ct);
		if (!projected)
		{
			return candidates;
		}

		// Only a phone's CURRENT context can be addressed by legacy user id, which is all SignalR and the
		// device-token table know; a superseded context has no live session of its own either way.
		List<int> active = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.ChatId == chatId
				&& m.State == SyncMembershipState.Active
				&& m.Account.EndedAtUtc == null
				&& candidates.Contains(m.Account.LegacyUserId))
			.Select(m => m.Account.LegacyUserId)
			.Distinct()
			.ToListAsync(ct);

		HashSet<int> allowed = [.. active];
		return [.. candidates.Where(allowed.Contains)];
	}

	private async Task<IReadOnlyDictionary<int, ChatAccess>> ResolveAsync(
		string accountId, int legacyUserId, IReadOnlyCollection<int> legacyChatIds, CancellationToken ct)
	{
		string[] chatIds = [.. legacyChatIds.Select(SyncChatIdentity.IdOf)];

		List<SyncMembershipEntity> stints = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.AccountId == accountId && chatIds.Contains(m.ChatId))
			.ToListAsync(ct);

		string[] stintIds = [.. stints.Select(m => m.Id)];
		List<SyncMembershipSharedHistoryWindowEntity> sharedWindows = stintIds.Length == 0
			? []
			: await db.SyncMembershipSharedHistoryWindows.AsNoTracking()
				.Where(w => stintIds.Contains(w.MembershipId))
				.ToListAsync(ct);
		List<SyncMembershipHistoryGrantEntity> grants = stintIds.Length == 0
			? []
			: await db.SyncMembershipHistoryGrants.AsNoTracking()
				.Where(g => stintIds.Contains(g.MembershipId))
				.ToListAsync(ct);

		Dictionary<string, SyncChatKind> projectedChats = await db.SyncChats.AsNoTracking()
			.Where(c => chatIds.Contains(c.Id))
			.ToDictionaryAsync(c => c.Id, c => c.Kind, StringComparer.Ordinal, ct);

		// Only needed for chats that have no projection at all - the legacy fallback below.
		int[] unprojected = [.. legacyChatIds.Where(id => !projectedChats.ContainsKey(SyncChatIdentity.IdOf(id)))];
		HashSet<int> legacyMemberships = unprojected.Length == 0
			? []
			: [.. await db.Chats.AsNoTracking()
				.Where(c => unprojected.Contains(c.Id) && c.Users.Any(u => u.Id == legacyUserId))
				.Select(c => c.Id)
				.ToListAsync(ct)];

		IReadOnlyDictionary<int, bool> personalSuspension =
			await PersonalSuspensionAsync(legacyUserId, legacyChatIds, projectedChats, legacyMemberships, ct);

		Dictionary<int, ChatAccess> result = [];
		foreach (int legacyChatId in legacyChatIds)
		{
			string chatId = SyncChatIdentity.IdOf(legacyChatId);
			bool suspended = personalSuspension.TryGetValue(legacyChatId, out bool s) && s;

			if (!projectedChats.ContainsKey(chatId))
			{
				result[legacyChatId] = legacyMemberships.Contains(legacyChatId)
					? ChatAccess.UnboundedActive with { PersonalCorrespondenceSuspended = suspended }
					: ChatAccess.Denied;
				continue;
			}

			SyncMembershipEntity[] own = [.. stints.Where(m => string.Equals(m.ChatId, chatId, StringComparison.Ordinal))];
			if (own.Length == 0)
			{
				result[legacyChatId] = ChatAccess.Denied;
				continue;
			}

			result[legacyChatId] = BuildAccess(own, sharedWindows, grants) with { PersonalCorrespondenceSuspended = suspended };
		}

		return result;
	}

	private static ChatAccess BuildAccess(
		IReadOnlyList<SyncMembershipEntity> own, IReadOnlyList<SyncMembershipSharedHistoryWindowEntity> sharedWindows,
		IReadOnlyList<SyncMembershipHistoryGrantEntity> grants)
	{
		List<LegacyHistoryWindow> windows = [];
		List<MessageSequenceRange> ranges = [];
		foreach (SyncMembershipEntity stint in own.OrderBy(m => m.CreatedAtUtc))
		{
			bool frozen = stint.State != SyncMembershipState.Active;
			windows.Add(new LegacyHistoryWindow(
				stint.LegacyHistoryFromUtc, frozen ? stint.EndedAtUtc : null, stint.Id, frozen));

			foreach (SyncMembershipSharedHistoryWindowEntity shared in sharedWindows
				.Where(w => string.Equals(w.MembershipId, stint.Id, StringComparison.Ordinal))
				.OrderBy(w => w.FromUtc))
			{
				// A shared window belongs to the stint it was granted to, so it is frozen exactly when
				// that stint is: a member removed again keeps the period that was shared with it, as an
				// archive, and the status resolution for it follows that stint's own snapshot.
				windows.Add(new LegacyHistoryWindow(shared.FromUtc, shared.ThroughUtc, stint.Id, frozen));
			}

			ranges.AddRange(grants
				.Where(g => string.Equals(g.MembershipId, stint.Id, StringComparison.Ordinal))
				.OrderBy(g => g.FromMessageSequence)
				.Select(g => new MessageSequenceRange(g.FromMessageSequence, g.ThroughMessageSequence, stint.Id, frozen)));
		}

		ChatAccessState state = own.Any(m => m.State == SyncMembershipState.Active)
			? ChatAccessState.Active
			: ChatAccessState.Frozen;

		return new ChatAccess(state, windows, ranges);
	}

	private async Task<IReadOnlyDictionary<int, bool>> PersonalSuspensionAsync(
		int legacyUserId, IReadOnlyCollection<int> legacyChatIds, IReadOnlyDictionary<string, SyncChatKind> projectedChats,
		IReadOnlySet<int> legacyMemberships, CancellationToken ct)
	{
		int[] candidates = [.. legacyChatIds.Where(id =>
			projectedChats.TryGetValue(SyncChatIdentity.IdOf(id), out SyncChatKind kind)
				? kind == SyncChatKind.Direct
				: legacyMemberships.Contains(id))];

		if (candidates.Length == 0)
		{
			return new Dictionary<int, bool>();
		}

		var participants = await db.Chats.AsNoTracking()
			.Where(c => candidates.Contains(c.Id))
			.Select(c => new { c.Id, UserIds = c.Users.Select(u => u.Id).ToList() })
			.ToListAsync(ct);

		Dictionary<int, int> counterpartOf = [];
		foreach (var chat in participants)
		{
			// An unprojected chat qualifies only at exactly two participants; a projected Direct chat is
			// personal by its own persisted kind, whatever the legacy row happens to list.
			bool personal = projectedChats.ContainsKey(SyncChatIdentity.IdOf(chat.Id)) || chat.UserIds.Count == 2;
			if (!personal)
			{
				continue;
			}

			int[] others = [.. chat.UserIds.Where(id => id != legacyUserId)];
			if (others.Length == 1)
			{
				counterpartOf[chat.Id] = others[0];
			}
		}

		if (counterpartOf.Count == 0)
		{
			return new Dictionary<int, bool>();
		}

		IReadOnlySet<int> suspended = await relations.SuspendedCorrespondentsAsync(
			legacyUserId, [.. counterpartOf.Values.Distinct()], ct);

		return counterpartOf.ToDictionary(entry => entry.Key, entry => suspended.Contains(entry.Value));
	}
}
