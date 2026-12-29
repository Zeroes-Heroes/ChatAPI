using System.Globalization;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.Presence;
using Services.Constants;
using Services.Contacts.Interface;
using Services.Contacts.Models;
using Services.Contacts.Service;
using Services.Membership;
using Services.Membership.Interface;
using Services.Membership.Models;
using Services.Presence.Interface;
using Services.Presence.Models;
using Services.Push.Interface;
using Services.Push.Models;
using Services.Sessions.Interface;

namespace Services.Push.Service;

/// <summary>See <see cref="IPushDispatchService"/>.</summary>
public sealed class PushDispatchService(
	AppDbContext db,
	IChatAccessAuthority authority,
	IAccountContextBoundary boundary,
	IPresenceService presence,
	IOptions<PresenceOptions> presenceOptions,
	IProfileVisibility profiles,
	IPushSender sender,
	IPushTaskStore store,
	TimeProvider timeProvider,
	ILogger<PushDispatchService> logger) : IPushDispatchService
{
	public const string PrivateBody = "Private";

	private sealed record Device(int UserId, string AccountId, string DeviceRegistrationId, OperatingSystemType Platform, string Token);

	private sealed record MessageRights(
		Dictionary<int, string?> Memberships, Func<ChatAccess, (bool Open, string? MembershipId)> Cover);

	public async Task<PushDispatchOutcome> DispatchAsync(PushTaskClaim claim, CancellationToken ct = default)
	{
		SyncPushTaskEntity? task = await db.SyncPushTasks
			.Include(t => t.Recipients)
			.FirstOrDefaultAsync(t => t.Id == claim.Id && t.Status == SyncPushTaskStatus.Leased && t.LeaseOwner == claim.Owner, ct);
		if (task is null)
		{
			return PushDispatchOutcome.LeaseLost;
		}

		Dictionary<int, SyncPushTaskRecipientEntity> rows = task.Recipients.ToDictionary(r => r.RecipientUserId);

		void Decide(int userId, SyncPushOutcome outcome)
		{
			if (!rows.TryGetValue(userId, out SyncPushTaskRecipientEntity? row))
			{
				row = new SyncPushTaskRecipientEntity(task.Id, userId);
				rows[userId] = row;
				task.Recipients.Add(row);
			}

			row.Outcome = outcome;
			row.DecidedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
		}

		bool isMessage = task.Kind is SyncPushKind.Message or SyncPushKind.LegacyMessage;
		MessageRights? rights = null;
		List<int> candidates;
		if (isMessage)
		{
			rights = await PermittedMessageRecipientsAsync(task, rows, Decide, ct);
			if (rights is null)
			{
				logger.LogWarning("Push task {TaskId} names a message that does not exist; nothing is sent.", task.Id);
				return await CompleteAsync(claim, ct);
			}

			candidates = [.. rights.Memberships.Keys];
		}
		else
		{
			candidates = [.. rows.Values.Where(r => !IsDecided(r)).Select(r => r.RecipientUserId)];
		}

		if (task.LegacyChatId is int chatId && candidates.Count > 0)
		{
			HashSet<int> notifiable = [.. await boundary.NotifiableLegacyUserIdsAsync(candidates, chatId, ct)];
			foreach (int userId in candidates.Where(id => !notifiable.Contains(id)))
			{
				Decide(userId, SyncPushOutcome.NoRights);
			}

			candidates = [.. candidates.Where(notifiable.Contains)];
		}

		if (isMessage && candidates.Count > 0)
		{
			HashSet<int> seen = [.. await SeenByAsync(task, candidates, ct)];
			foreach (int userId in candidates.Where(seen.Contains))
			{
				Decide(userId, SyncPushOutcome.Seen);
			}

			candidates = [.. candidates.Where(id => !seen.Contains(id))];
		}

		ILookup<int, Device> devices = candidates.Count == 0 ? Array.Empty<Device>().ToLookup(d => d.UserId) : await EnabledDevicesAsync(candidates, ct);
		foreach (int userId in candidates.Where(id => !devices.Contains(id)))
		{
			Decide(userId, SyncPushOutcome.NoEnabledDevice);
		}

		candidates = [.. candidates.Where(devices.Contains)];

		bool deferred = false;
		string? failure = null;
		if (candidates.Count > 0)
		{
			foreach (int userId in candidates)
			{
				List<Device> remaining = [.. devices[userId]];
				SyncPushOutcome? skipped = await RecheckAsync(task, rights, userId, remaining, ct);
				if (skipped is SyncPushOutcome outcome)
				{
					Decide(userId, outcome);
					continue;
				}

				IReadOnlyDictionary<int, PresenceState> states = await presence.GetRecipientPresenceAsync([userId], task.SubjectUserId);
				DateTime now = timeProvider.GetUtcNow().UtcDateTime;
				PresenceState state = states.TryGetValue(userId, out PresenceState s) ? s : PresenceState.Unavailable;
				if (state == PresenceState.Online)
				{
					// Before one presence lifetime has passed, the last renewal may predate the event.
					if (now < task.CreatedAtUtc.AddSeconds(presenceOptions.Value.TtlSeconds))
					{
						deferred = true;
						continue;
					}
					Decide(userId, SyncPushOutcome.Online);
					continue;
				}

				if (state == PresenceState.Unavailable)
				{
					deferred = true;
					continue;
				}

				(bool anySent, string? error, bool leaseLost) = await SendToDevicesAsync(claim, task, userId, remaining, now, ct);
				if (leaseLost)
				{
					return PushDispatchOutcome.LeaseLost;
				}

				if (error is not null)
				{
					failure = error;
					if (!anySent)
					{
						continue;
					}
				}

				Decide(userId, error is not null ? SyncPushOutcome.SentToSome
					: anySent ? SyncPushOutcome.Sent : SyncPushOutcome.NoEnabledDevice);

				// Recorded before the next person: a later failure of this task must not forget who already saw it.
				if (!await SaveDecisionsAsync(claim, ct))
				{
					return PushDispatchOutcome.LeaseLost;
				}
			}
		}

		if (!await SaveDecisionsAsync(claim, ct))
		{
			return PushDispatchOutcome.LeaseLost;
		}

		if (failure is not null)
		{
			bool released = deferred
				? await store.ReleaseForRetryKeepingPendingAsync(claim, failure, ct)
				: await store.ReleaseForRetryAsync(claim, failure, ct);
			return released ? PushDispatchOutcome.Retry : PushDispatchOutcome.LeaseLost;
		}

		if (deferred)
		{
			return await store.DeferAsync(claim, ct) ? PushDispatchOutcome.Deferred : PushDispatchOutcome.LeaseLost;
		}

		return await CompleteAsync(claim, ct);
	}

	private static bool IsDecided(SyncPushTaskRecipientEntity row) =>
		row.Outcome is not (null or SyncPushOutcome.SentToSome);

	/// <summary>False when the lease is lost; nothing is recorded then.</summary>
	private async Task<bool> SaveDecisionsAsync(PushTaskClaim claim, CancellationToken ct)
	{
		await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct);
		if (!await store.RenewAsync(claim, ct))
		{
			return false;
		}

		await db.SaveChangesAsync(ct);
		await transaction.CommitAsync(ct);
		return true;
	}

	private async Task<PushDispatchOutcome> CompleteAsync(PushTaskClaim claim, CancellationToken ct) =>
		await store.CompleteAsync(claim, ct) ? PushDispatchOutcome.Completed : PushDispatchOutcome.LeaseLost;

	/// <summary>
	/// Undecided participants whose rights cover the message right now: a still-open stint that
	/// contains the message, and a personal chat whose correspondence is not suspended. Everyone else is
	/// decided <see cref="SyncPushOutcome.NoRights"/>. Null when the message does not exist.
	/// </summary>
	private async Task<MessageRights?> PermittedMessageRecipientsAsync(
		SyncPushTaskEntity task, Dictionary<int, SyncPushTaskRecipientEntity> rows, Action<int, SyncPushOutcome> decide, CancellationToken ct)
	{
		if (task.LegacyChatId is not int chatId)
		{
			return null;
		}

		Func<ChatAccess, (bool Open, string? MembershipId)> coveredByOpenStint;
		if (task.Kind == SyncPushKind.Message)
		{
			long? messageSequence = await db.SyncMessages.AsNoTracking()
				.Where(m => m.Id == task.SyncMessageId)
				.Select(m => (long?)m.MessageSequence)
				.FirstOrDefaultAsync(ct);
			if (messageSequence is not long sequence)
			{
				return null;
			}

			coveredByOpenStint = access => access.RangeAt(sequence) is { IsFrozen: false } range ? (true, range.MembershipId) : default;
		}
		else
		{
			DateTime? createdAtUtc = await db.Messages.AsNoTracking()
				.Where(m => m.Id == task.LegacyMessageId)
				.Select(m => (DateTime?)m.CreatedAt)
				.FirstOrDefaultAsync(ct);
			if (createdAtUtc is not DateTime createdAt)
			{
				return null;
			}

			coveredByOpenStint = access => access.WindowAt(createdAt) is { IsFrozen: false } window ? (true, window.MembershipId) : default;
		}

		string syncChatId = SyncChatIdentity.IdOf(chatId);
		bool group = await db.SyncChats.AnyAsync(c => c.Id == syncChatId && c.Kind == SyncChatKind.Group, ct);
		Dictionary<int, string?> permitted = [];
		foreach (ChatParticipantAccess participant in await authority.DescribeParticipantsAsync(chatId, ct))
		{
			if (participant.LegacyUserId == task.SubjectUserId
				|| (rows.TryGetValue(participant.LegacyUserId, out SyncPushTaskRecipientEntity? row) && IsDecided(row)))
			{
				continue;
			}

			// The participant answer leaves out the personal-correspondence gate; the account's own answer has it.
			ChatAccess access = !group && participant.AccountContextId is string accountId
				? await authority.GetForAccountAsync(accountId, chatId, ct)
				: participant.Access;

			(bool open, string? membershipId) = coveredByOpenStint(access);
			if (open && !access.PersonalCorrespondenceSuspended)
			{
				permitted.Add(participant.LegacyUserId, group ? membershipId : null);
			}
			else
			{
				decide(participant.LegacyUserId, SyncPushOutcome.NoRights);
			}
		}

		return new MessageRights(permitted, coveredByOpenStint);
	}

	private Task<List<int>> SeenByAsync(SyncPushTaskEntity task, List<int> userIds, CancellationToken ct) =>
		SeenBy(task).Where(id => userIds.Contains(id)).ToListAsync(ct);

	private IQueryable<int> SeenBy(SyncPushTaskEntity task)
	{
		IQueryable<string> seenAccounts = task.Kind == SyncPushKind.Message
			? db.SyncMessageRecipientStates.Where(s => s.MessageId == task.SyncMessageId && s.SeenAtUtc != null).Select(s => s.AccountId)
			: db.SyncLegacyMessageRecipientStates.Where(s => s.LegacyMessageId == task.LegacyMessageId && s.SeenAtUtc != null).Select(s => s.AccountId);

		return db.SyncAccounts.AsNoTracking()
			.Where(a => seenAccounts.Contains(a.Id))
			.Select(a => a.LegacyUserId)
			.Distinct();
	}

	private async Task<SyncPushOutcome?> RecheckAsync(
		SyncPushTaskEntity task, MessageRights? rights, int userId, List<Device> devices, CancellationToken ct)
	{
		string? membershipId = rights?.Memberships[userId];
		IQueryable<int> seenBy = SeenBy(task);
		IQueryable<SyncPushRegistrationEntity> enabled = EnabledBindings();
		var current = await db.SyncAccounts.AsNoTracking()
			.Where(a => a.LegacyUserId == userId && a.EndedAtUtc == null)
			.Select(a => new
			{
				a.Id,
				Excluded = db.SyncLegacyContextExclusions.Any(e => e.AccountId == a.Id && e.LegacyChatId == task.LegacyChatId),
				StillActive = a.Memberships.Any(m => m.Id == membershipId && m.State == SyncMembershipState.Active),
				Seen = rights != null && seenBy.Contains(a.LegacyUserId),
				Bindings = enabled.Where(r => r.DeviceRegistration.AccountId == a.Id)
					.Select(r => new Device(r.DeviceRegistration.Account.LegacyUserId, r.DeviceRegistration.AccountId,
						r.DeviceRegistrationId, r.Platform, r.Token)).ToList(),
			})
			.SingleOrDefaultAsync(ct);

		if (current is null)
		{
			return SyncPushOutcome.NoEnabledDevice;
		}

		if (current.Excluded)
		{
			return SyncPushOutcome.NoRights;
		}

		if (task.Kind is SyncPushKind.FriendRequest or SyncPushKind.FriendAccepted or SyncPushKind.FriendRejected or SyncPushKind.Blocked
			&& !await RelationStillMatchesAsync(task, userId, ct))
		{
			return SyncPushOutcome.NoRights;
		}

		// An open group stint keeps its grants. A rejoin may grant different history, and personal correspondence can be suspended independently.
		if (rights is not null && !current.StillActive)
		{
			ChatAccess access = await authority.GetForAccountAsync(current.Id, task.LegacyChatId!.Value, ct);
			if (!rights.Cover(access).Open || access.PersonalCorrespondenceSuspended)
			{
				return SyncPushOutcome.NoRights;
			}
		}

		if (current.Seen)
		{
			return SyncPushOutcome.Seen;
		}

		devices.RemoveAll(d => !current.Bindings.Contains(d));
		return devices.Count == 0 ? SyncPushOutcome.NoEnabledDevice : null;
	}

	private async Task<bool> RelationStillMatchesAsync(SyncPushTaskEntity task, int userId, CancellationToken ct)
	{
		int actorId = task.SubjectUserId;
		PersonalBlockPair blocks = await new PersonalRelationDirectory(db).BlocksBetweenAsync(actorId, userId, ct);
		if (task.Kind == SyncPushKind.Blocked)
		{
			return blocks.ViewerBlockedSubject;
		}

		if (blocks.AnyBlock)
		{
			return false;
		}

		(int senderId, int targetId, FriendshipStatus announced) = task.Kind switch
		{
			SyncPushKind.FriendRequest => (actorId, userId, FriendshipStatus.Pending),
			SyncPushKind.FriendAccepted => (userId, actorId, FriendshipStatus.Accepted),
			_ => (userId, actorId, FriendshipStatus.Rejected),
		};
		return await db.Friendships.AnyAsync(f => f.SenderUserId == senderId && f.TargetUserId == targetId && f.Status == announced, ct);
	}

	/// <summary>
	/// Active bindings with the setting on, of trusted registrations of each person's current account
	/// context that still have a live session.
	/// </summary>
	private IQueryable<SyncPushRegistrationEntity> EnabledBindings()
	{
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;
		return db.SyncPushRegistrations.AsNoTracking()
			.Where(r => r.EndedAtUtc == null
				&& r.NotificationsEnabled
				&& r.DeviceRegistration.TrustState == DeviceTrustState.Trusted
				&& r.DeviceRegistration.Account.EndedAtUtc == null
				&& db.SyncDeviceSessions.Any(s => s.DeviceRegistrationId == r.DeviceRegistrationId
					&& s.EndedAtUtc == null && s.RefreshTokenExpiresAtUtc > now));
	}

	private async Task<ILookup<int, Device>> EnabledDevicesAsync(List<int> userIds, CancellationToken ct)
	{
		List<Device> devices = await EnabledBindings()
			.Where(r => userIds.Contains(r.DeviceRegistration.Account.LegacyUserId))
			.Select(r => new Device(
				r.DeviceRegistration.Account.LegacyUserId, r.DeviceRegistration.AccountId, r.DeviceRegistrationId, r.Platform, r.Token))
			.ToListAsync(ct);

		return devices.ToLookup(d => d.UserId);
	}

	/// <summary>
	/// Sends to every device of one person. A provider failure on any device leaves the person undecided, so
	/// the whole person is retried; the per-task collapse id makes the repeat replace what an earlier attempt
	/// already showed. The lease is renewed before every send, so no other dispatcher can claim the task while
	/// this one is still sending; once it is lost, nothing more is sent.
	/// </summary>
	private async Task<(bool AnySent, string? Error, bool LeaseLost)> SendToDevicesAsync(
		PushTaskClaim claim, SyncPushTaskEntity task, int userId, IEnumerable<Device> devices, DateTime now, CancellationToken ct)
	{
		bool anySent = false;
		string? error = null;
		string title = await TitleAsync(task, userId, ct);

		foreach (Device device in devices)
		{
			PushMessage message = new(
				title, PrivateBody, RouteOf(task.Kind), task.LegacyChatId?.ToString(CultureInfo.InvariantCulture), device.AccountId, $"push-{task.Id}");

			if (!await store.RenewAsync(claim, ct))
			{
				return (anySent, error, true);
			}

			if (!await EnabledBindings().AnyAsync(r => r.DeviceRegistrationId == device.DeviceRegistrationId
				&& r.DeviceRegistration.AccountId == device.AccountId && r.DeviceRegistration.Account.LegacyUserId == userId
				&& r.Platform == device.Platform && r.Token == device.Token, ct))
			{
				continue;
			}

			PushSendResult result = await sender.SendAsync(device.Platform, device.Token, message, ct);
			switch (result.Status)
			{
				case PushSendStatus.Sent:
					anySent = true;
					break;

				case PushSendStatus.Unregistered:
					// The binding can be made after the dispatch began, and the schema refuses an end before its creation.
					await db.SyncPushRegistrations
						.Where(r => r.DeviceRegistrationId == device.DeviceRegistrationId && r.Token == device.Token && r.EndedAtUtc == null)
						.ExecuteUpdateAsync(u => u.SetProperty(r => r.EndedAtUtc, r => (DateTime?)(r.CreatedAtUtc > now ? r.CreatedAtUtc : now)), ct);
					break;

				default:
					error = result.Error ?? "push provider failed";
					logger.LogWarning("Push task {TaskId} failed for device registration {DeviceRegistrationId}: {Error}",
						task.Id, device.DeviceRegistrationId, error);
					break;
			}
		}

		return (anySent, error, false);
	}

	private async Task<string> TitleAsync(SyncPushTaskEntity task, int recipientUserId, CancellationToken ct) => task.Kind switch
	{
		SyncPushKind.Message or SyncPushKind.LegacyMessage =>
			$"{(await profiles.ResolveAsync(recipientUserId, task.SubjectUserId, ct)).Name} send you a message",
		SyncPushKind.NewChat => "New Created chat",
		SyncPushKind.FriendRequest => "New Request",
		SyncPushKind.FriendAccepted => "Accepted request",
		SyncPushKind.FriendRejected => "Rejected request",
		SyncPushKind.Blocked => "Blocker request",
		_ => throw new InvalidOperationException($"Unknown push kind {task.Kind}."),
	};

	private static string RouteOf(SyncPushKind kind) => kind switch
	{
		SyncPushKind.Message or SyncPushKind.LegacyMessage or SyncPushKind.NewChat => ScreenNames.ChatScreen,
		SyncPushKind.FriendRequest => ScreenNames.RequestsScreen,
		SyncPushKind.FriendAccepted => ScreenNames.ContactsScreen,
		SyncPushKind.FriendRejected => ScreenNames.RejectedRequestsScreen,
		SyncPushKind.Blocked => ScreenNames.BlockedContactsScreen,
		_ => throw new InvalidOperationException($"Unknown push kind {kind}."),
	};
}
