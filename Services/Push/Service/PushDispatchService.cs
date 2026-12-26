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

	public async Task<PushDispatchOutcome> DispatchAsync(PushTaskClaim claim, CancellationToken ct = default)
	{
		SyncPushTaskEntity? task = await db.SyncPushTasks
			.Include(t => t.Recipients)
			.FirstOrDefaultAsync(t => t.Id == claim.Id && t.Status == SyncPushTaskStatus.Leased && t.LeaseOwner == claim.Owner, ct);
		if (task is null)
		{
			return PushDispatchOutcome.LeaseLost;
		}

		DateTime now = timeProvider.GetUtcNow().UtcDateTime;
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
			row.DecidedAtUtc = now;
		}

		bool isMessage = task.Kind is SyncPushKind.Message or SyncPushKind.LegacyMessage;
		List<int> candidates;
		if (isMessage)
		{
			IReadOnlyList<int>? permitted = await PermittedMessageRecipientsAsync(task, rows, Decide, ct);
			if (permitted is null)
			{
				logger.LogWarning("Push task {TaskId} names a message that does not exist; nothing is sent.", task.Id);
				return await CompleteAsync(claim, ct);
			}

			candidates = [.. permitted];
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
			IReadOnlyDictionary<int, PresenceState> states = await presence.GetRecipientPresenceAsync(candidates, task.SubjectUserId);
			foreach (int userId in candidates)
			{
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

				(bool anySent, string? error, bool leaseLost) = await SendToDevicesAsync(claim, task, userId, devices[userId], now, ct);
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
	private async Task<IReadOnlyList<int>?> PermittedMessageRecipientsAsync(
		SyncPushTaskEntity task, Dictionary<int, SyncPushTaskRecipientEntity> rows, Action<int, SyncPushOutcome> decide, CancellationToken ct)
	{
		if (task.LegacyChatId is not int chatId)
		{
			return null;
		}

		Func<ChatAccess, bool> coveredByOpenStint;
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

			coveredByOpenStint = access => access.RangeAt(sequence) is { IsFrozen: false };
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

			coveredByOpenStint = access => access.WindowAt(createdAt) is { IsFrozen: false };
		}

		List<int> permitted = [];
		foreach (ChatParticipantAccess participant in await authority.DescribeParticipantsAsync(chatId, ct))
		{
			if (participant.LegacyUserId == task.SubjectUserId
				|| (rows.TryGetValue(participant.LegacyUserId, out SyncPushTaskRecipientEntity? row) && IsDecided(row)))
			{
				continue;
			}

			// The participant answer leaves out the personal-correspondence gate; the account's own answer has it.
			ChatAccess access = participant.AccountContextId is string accountId
				? await authority.GetForAccountAsync(accountId, chatId, ct)
				: participant.Access;

			if (coveredByOpenStint(access) && !access.PersonalCorrespondenceSuspended)
			{
				permitted.Add(participant.LegacyUserId);
			}
			else
			{
				decide(participant.LegacyUserId, SyncPushOutcome.NoRights);
			}
		}

		return permitted;
	}

	private async Task<List<int>> SeenByAsync(SyncPushTaskEntity task, List<int> userIds, CancellationToken ct)
	{
		IQueryable<string> seenAccounts = task.Kind == SyncPushKind.Message
			? db.SyncMessageRecipientStates.Where(s => s.MessageId == task.SyncMessageId && s.SeenAtUtc != null).Select(s => s.AccountId)
			: db.SyncLegacyMessageRecipientStates.Where(s => s.LegacyMessageId == task.LegacyMessageId && s.SeenAtUtc != null).Select(s => s.AccountId);

		return await db.SyncAccounts.AsNoTracking()
			.Where(a => seenAccounts.Contains(a.Id) && userIds.Contains(a.LegacyUserId))
			.Select(a => a.LegacyUserId)
			.Distinct()
			.ToListAsync(ct);
	}

	/// <summary>
	/// Active bindings with the setting on, of trusted registrations of each person's current account
	/// context that still have a live session.
	/// </summary>
	private async Task<ILookup<int, Device>> EnabledDevicesAsync(List<int> userIds, CancellationToken ct)
	{
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;
		List<Device> devices = await db.SyncPushRegistrations.AsNoTracking()
			.Where(r => r.EndedAtUtc == null
				&& r.NotificationsEnabled
				&& r.DeviceRegistration.TrustState == DeviceTrustState.Trusted
				&& r.DeviceRegistration.Account.EndedAtUtc == null
				&& userIds.Contains(r.DeviceRegistration.Account.LegacyUserId)
				&& db.SyncDeviceSessions.Any(s => s.DeviceRegistrationId == r.DeviceRegistrationId
					&& s.EndedAtUtc == null && s.RefreshTokenExpiresAtUtc > now))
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
