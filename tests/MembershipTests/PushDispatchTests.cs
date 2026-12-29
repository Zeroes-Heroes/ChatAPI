using System.Data.Common;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Services.DeviceNotificationConfig.Models;
using Services.Messaging.Models;
using Services.Presence.Models;
using Services.Push.Models;
using Services.Push.Service;
using Services.Sessions.Service;
using Services.Sync.Contracts;
using Services.Utilities;
using Xunit;

namespace MembershipTests;

/// <summary>
/// plan/19-push.md against a real PostgreSQL and the real rights, boundary, profile and registration
/// services; only presence and the provider are fakes. Every event writes one durable task, and the
/// checks run when the task is due: rights, read state, trust, device setting and presence.
/// </summary>
[Collection(PushDatabaseCollection.Name)]
public class PushDispatchTests(PushDatabaseFixture fixture)
{
	private const string MessageText = "hello there";

	private readonly FakePushPresence _presence = new();
	private readonly RecordingPushSender _sender = new();

	private static async Task<string> RegisterAsync(MembershipTestContext context, AppDbContext db, TestMember member, string os = "ios", bool enabled = true)
	{
		string token = $"token-{Guid.NewGuid():N}";
		Assert.True((await context.PushRegistrations(db).SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(token, os))).IsSuccess);
		if (!enabled)
		{
			Assert.True((await context.PushRegistrations(db).ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false))).IsSuccess);
		}

		return token;
	}

	private static async Task<SendMessageRequest> PrepareAsync(MembershipTestContext context, AppDbContext db, TestMember author, int legacyChatId)
	{
		using TestAuthorKey key = new();
		string chatId = legacyChatId.ToString();
		AuthorKeyReference reference = new(author.Account.Id, chatId, $"authkey-{Guid.NewGuid():N}", "1");
		Assert.True((await context.AuthorKeys(db).RegisterAsync(author.Principal, reference, key.Spki)).IsSuccess);

		MessageBinding binding = new(
			SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(author.Account.Id, author.Device.Id, author.Instance.Id), $"op-{Guid.NewGuid():N}"),
			chatId, reference, OperationKind.SendText);
		(string signedPackage, byte[] messageKey) = key.Build(binding, MessageText);

		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking()
			.SingleAsync(m => m.ChatId == chatId && m.AccountId == author.Account.Id && m.State == SyncMembershipState.Active);
		return new SendMessageRequest(
			SyncProtocol.Version, new MembershipScope(chatId, stint.Id, stint.RightsVersion.ToString()),
			signedPackage, Services.Crypto.Base64Url.Encode(messageKey));
	}

	/// <summary>Accepts a v1 message through the real acceptance and returns the push task it wrote.</summary>
	private static async Task<SyncPushTaskEntity> SendAsync(MembershipTestContext context, AppDbContext db, TestMember author, int legacyChatId)
	{
		SendMessageRequest request = await PrepareAsync(context, db, author, legacyChatId);
		Result<AcceptanceOutcome> result = await context.Acceptance(db).AcceptAsync(author.Principal, request);
		string messageId = Assert.IsType<AcceptedOperation>(result.Data.Result).Result.MessageId;

		await using AppDbContext read = context.CreateContext();
		return await read.SyncPushTasks.AsNoTracking().SingleAsync(t => t.SyncMessageId == messageId);
	}

	/// <summary>Claims until this test's own task comes back, or nothing more is due; other tests' tasks stay leased and are ignored.</summary>
	private static async Task<PushTaskClaim?> ClaimOwnAsync(MembershipTestContext context, long taskId, string? owner = null)
	{
		owner ??= $"test-{Guid.NewGuid():N}";
		await using AppDbContext db = context.CreateContext();
		while (true)
		{
			IReadOnlyList<PushTaskClaim> claims = await context.PushTasks(db).ClaimAsync(owner, 100);
			if (claims.FirstOrDefault(c => c.Id == taskId) is PushTaskClaim own)
			{
				return own;
			}

			if (claims.Count == 0)
			{
				return null;
			}
		}
	}

	private async Task<PushDispatchOutcome> DispatchAsync(MembershipTestContext context, long taskId) =>
		(await DispatchAllAsync(context, taskId)).Single();

	/// <summary>Claims all of this test's tasks in one pass, since one claim may lease several of them, and dispatches each.</summary>
	private async Task<PushDispatchOutcome[]> DispatchAllAsync(MembershipTestContext context, params long[] taskIds)
	{
		string owner = $"test-{Guid.NewGuid():N}";
		Dictionary<long, PushTaskClaim> own = [];
		await using (AppDbContext claimDb = context.CreateContext())
		{
			while (own.Count < taskIds.Length)
			{
				IReadOnlyList<PushTaskClaim> claims = await context.PushTasks(claimDb).ClaimAsync(owner, 100);
				if (claims.Count == 0)
				{
					throw new Xunit.Sdk.XunitException($"Tasks {string.Join(", ", taskIds.Where(id => !own.ContainsKey(id)))} were not claimable.");
				}

				foreach (PushTaskClaim claim in claims.Where(c => taskIds.Contains(c.Id)))
				{
					own[claim.Id] = claim;
				}
			}
		}

		List<PushDispatchOutcome> outcomes = [];
		foreach (long id in taskIds)
		{
			await using AppDbContext db = context.CreateContext();
			outcomes.Add(await context.PushDispatch(db, _presence, _sender).DispatchAsync(own[id]));
		}

		return [.. outcomes];
	}

	private static async Task<SyncPushTaskEntity> TaskAsync(MembershipTestContext context, long taskId)
	{
		await using AppDbContext read = context.CreateContext();
		return await read.SyncPushTasks.AsNoTracking().Include(t => t.Recipients).SingleAsync(t => t.Id == taskId);
	}

	private static SyncPushOutcome? OutcomeOf(SyncPushTaskEntity task, TestMember member) =>
		task.Recipients.SingleOrDefault(r => r.RecipientUserId == member.LegacyUserId)?.Outcome;

	[Fact]
	public async Task AcceptedMessage_WritesOneTaskDueAfterTheDelay_AndNeitherARetryNorARefusalWritesAnother()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		SendMessageRequest request = await PrepareAsync(context, db, group.Founder, group.Chat.Id);
		Result<AcceptanceOutcome> first = await context.Acceptance(db).AcceptAsync(group.Founder.Principal, request);
		string messageId = Assert.IsType<AcceptedOperation>(first.Data.Result).Result.MessageId;
		Result<AcceptanceOutcome> retry = await context.Acceptance(db).AcceptAsync(group.Founder.Principal, request);
		Assert.Equal(messageId, Assert.IsType<AcceptedOperation>(retry.Data.Result).Result.MessageId);

		SyncPushTaskEntity task = await db.SyncPushTasks.AsNoTracking().SingleAsync(t => t.SyncMessageId == messageId);
		SyncMessageEntity message = await db.SyncMessages.AsNoTracking().SingleAsync(m => m.Id == messageId);
		Assert.Equal(SyncPushKind.Message, task.Kind);
		Assert.Equal(SyncPushTaskStatus.Pending, task.Status);
		Assert.Equal(group.Chat.Id, task.LegacyChatId);
		Assert.Equal(group.Founder.LegacyUserId, task.SubjectUserId);
		Assert.Equal(message.CreatedAtUtc.AddSeconds(5), task.DueAtUtc);
		Assert.Empty(await db.SyncPushTaskRecipients.Where(r => r.TaskId == task.Id).ToListAsync());

		SendMessageRequest refused = await PrepareAsync(context, db, group.Third, group.Chat.Id);
		Assert.True((await context.Membership(db).RemoveMemberAsync(group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		Result<AcceptanceOutcome> rejected = await context.Acceptance(db).AcceptAsync(group.Third.Principal, refused);
		Assert.IsType<RejectedOperation>(rejected.Data.Result);
		Assert.False(await db.SyncPushTasks.AnyAsync(t => t.LegacyChatId == group.Chat.Id && t.SubjectUserId == group.Third.LegacyUserId));
	}

	[Fact]
	public async Task ATask_IsNotClaimed_BeforeItIsDue()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);

		context.Clock.Advance(TimeSpan.FromSeconds(4));
		Assert.Null(await ClaimOwnAsync(context, task.Id));

		context.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
	}

	[Fact]
	public async Task OfflineRecipients_GetEveryEnabledDevice_APrivateBody_AndNoContent()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember secondPhone = await context.AddDeviceAsync(db, group.Second);
		string founderToken = await RegisterAsync(context, db, group.Founder);
		string secondIos = await RegisterAsync(context, db, group.Second, "ios");
		string secondAndroid = await RegisterAsync(context, db, secondPhone, "android");
		string thirdDisabled = await RegisterAsync(context, db, group.Third, enabled: false);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));

		Assert.Equal(OperatingSystemType.ios, Assert.Single(_sender.To(secondIos)).Platform);
		Assert.Equal(OperatingSystemType.android, Assert.Single(_sender.To(secondAndroid)).Platform);
		Assert.Empty(_sender.To(thirdDisabled));
		Assert.Empty(_sender.To(founderToken));

		foreach (SentPush push in _sender.Sent)
		{
			Assert.Equal(PushDispatchService.PrivateBody, push.Message.Body);
			Assert.Equal("unknown send you a message", push.Message.Title);
			Assert.Equal("Chats", push.Message.Route);
			Assert.Equal(group.Chat.Id.ToString(), push.Message.ChatId);
			Assert.Equal(group.Second.Account.Id, push.Message.AccountContextId);
			Assert.Equal($"push-{task.Id}", push.Message.CollapseId);
			Assert.DoesNotContain(MessageText, push.Message.ToString());
		}

		SyncPushTaskEntity done = await TaskAsync(context, task.Id);
		Assert.Equal(SyncPushTaskStatus.Completed, done.Status);
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(done, group.Second));
		Assert.Equal(SyncPushOutcome.NoEnabledDevice, OutcomeOf(done, group.Third));
		Assert.Null(OutcomeOf(done, group.Founder));
	}

	[Fact]
	public async Task TheSenderName_FollowsTheUnknownRule_PerRecipient()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await MembershipTestContext.BefriendAsync(db, group.Founder.LegacyUserId, group.Second.LegacyUserId);
		string friend = await RegisterAsync(context, db, group.Second);
		string stranger = await RegisterAsync(context, db, group.Third);
		string founderName = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == group.Founder.LegacyUserId)).Name;

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		await DispatchAsync(context, task.Id);

		Assert.Equal($"{founderName} send you a message", Assert.Single(_sender.To(friend)).Message.Title);
		Assert.Equal("unknown send you a message", Assert.Single(_sender.To(stranger)).Message.Title);
	}

	[Fact]
	public async Task OneOnlineDevice_SuppressesThePushForThatPerson()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember secondPhone = await context.AddDeviceAsync(db, group.Second);
		await RegisterAsync(context, db, group.Second);
		await RegisterAsync(context, db, secondPhone);
		string third = await RegisterAsync(context, db, group.Third);
		_presence.States[group.Second.LegacyUserId] = PresenceState.Online;

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		await DispatchAsync(context, task.Id);

		Assert.Equal(third, Assert.Single(_sender.Sent).Token);
		Assert.Null(OutcomeOf(await TaskAsync(context, task.Id), group.Second));
		context.Clock.Advance(TimeSpan.FromSeconds(60));
		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.Equal(third, Assert.Single(_sender.Sent).Token);
		Assert.Equal(SyncPushOutcome.Online, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	[Fact]
	public async Task UnavailablePresence_DefersTheTask_AndSendsOnceItCanBeRead()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string second = await RegisterAsync(context, db, group.Second);
		string third = await RegisterAsync(context, db, group.Third);
		_presence.States[group.Second.LegacyUserId] = PresenceState.Unavailable;

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));

		Assert.Equal(PushDispatchOutcome.Deferred, await DispatchAsync(context, task.Id));
		Assert.Empty(_sender.To(second));
		Assert.Single(_sender.To(third));
		SyncPushTaskEntity deferred = await TaskAsync(context, task.Id);
		Assert.Equal(SyncPushTaskStatus.Pending, deferred.Status);
		Assert.Equal(0, deferred.FailureCount);
		Assert.Equal(context.Clock.GetUtcNow().UtcDateTime.AddSeconds(10), deferred.NextAttemptAtUtc);
		Assert.Null(OutcomeOf(deferred, group.Second));

		context.Clock.Advance(TimeSpan.FromSeconds(9));
		Assert.Null(await ClaimOwnAsync(context, task.Id));

		_presence.States[group.Second.LegacyUserId] = PresenceState.Offline;
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));

		Assert.Single(_sender.To(second));
		Assert.Single(_sender.To(third));
	}

	[Fact]
	public async Task AMessageSeenBeforeTheTaskIsDue_SendsNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string second = await RegisterAsync(context, db, group.Second);
		string third = await RegisterAsync(context, db, group.Third);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		// The second member's own send marks the older incoming message Seen (OwnSend).
		await SendAsync(context, db, group.Second, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(4));

		await DispatchAsync(context, task.Id);

		Assert.Empty(_sender.To(second));
		Assert.Single(_sender.To(third));
		Assert.Equal(SyncPushOutcome.Seen, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	[Fact]
	public async Task AMemberWhoWasAway_IsNotNotified_OfAMessageStampedAfterItsRejoin()
	{
		MembershipTestContext context = new(fixture);
		MembershipTestContext ahead = new(fixture, context.Clock.GetUtcNow().AddMinutes(1));
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string second = await RegisterAsync(context, db, group.Second);
		string third = await RegisterAsync(context, db, group.Third);

		Assert.True((await context.Membership(db).RemoveMemberAsync(group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		SyncPushTaskEntity task = await SendAsync(ahead, db, group.Founder, group.Chat.Id);
		Assert.True((await context.Membership(db).AddMembersAsync(group.Founder.Principal, group.Chat.Id, [group.Third.LegacyUserId])).IsSuccess);
		context.Clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(5));

		await DispatchAsync(context, task.Id);

		Assert.Single(_sender.To(second));
		Assert.Empty(_sender.To(third));
		Assert.Equal(SyncPushOutcome.NoRights, OutcomeOf(await TaskAsync(context, task.Id), group.Third));
	}

	[Fact]
	public async Task AMemberRemovedBeforeTheTaskIsDue_GetsNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string second = await RegisterAsync(context, db, group.Second);
		string third = await RegisterAsync(context, db, group.Third);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		context.Clock.Advance(TimeSpan.FromSeconds(4));

		await DispatchAsync(context, task.Id);

		Assert.Single(_sender.To(second));
		Assert.Empty(_sender.To(third));
		Assert.Equal(SyncPushOutcome.NoRights, OutcomeOf(await TaskAsync(context, task.Id), group.Third));
	}

	[Fact]
	public async Task ABlockBeforeTheTaskIsDue_InAPersonalChat_SendsNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember a, TestMember b, ChatEntity chat) = await context.PersonalChatAsync(db);
		string token = await RegisterAsync(context, db, b);

		SyncPushTaskEntity task = await SendAsync(context, db, a, chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.True((await context.PersonalRelations(db).BlockAsync(b.Principal, a.LegacyUserId)).IsSuccess);
		context.Clock.Advance(TimeSpan.FromSeconds(4));

		await DispatchAsync(context, task.Id);

		Assert.Empty(_sender.To(token));
		Assert.Equal(SyncPushOutcome.NoRights, OutcomeOf(await TaskAsync(context, task.Id), b));
	}

	public enum DeviceEnd
	{
		LoggedOut,
		SessionEnded,
		SessionExpired,
		DeviceRevoked,
	}

	[Theory]
	[InlineData(DeviceEnd.LoggedOut)]
	[InlineData(DeviceEnd.SessionEnded)]
	[InlineData(DeviceEnd.SessionExpired)]
	[InlineData(DeviceEnd.DeviceRevoked)]
	public async Task ADeviceThatEndedBeforeTheTaskIsDue_GetsNothing(DeviceEnd end)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string token = await RegisterAsync(context, db, group.Second);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		switch (end)
		{
			case DeviceEnd.LoggedOut:
				await new DeviceTrustService().LogOutDeviceAsync(db, group.Second.Account.Id, group.Second.Device.Id, group.Second.Session.Id, now);
				break;
			case DeviceEnd.SessionExpired:
				await db.SyncDeviceSessions.Where(s => s.Id == group.Second.Session.Id)
					.ExecuteUpdateAsync(u => u.SetProperty(s => s.RefreshTokenExpiresAtUtc, now.AddSeconds(4)));
				break;
			case DeviceEnd.SessionEnded:
				await db.SyncDeviceSessions.Where(s => s.Id == group.Second.Session.Id)
					.ExecuteUpdateAsync(u => u.SetProperty(s => s.EndedAtUtc, now));
				break;
			case DeviceEnd.DeviceRevoked:
				await db.SyncDeviceRegistrations.Where(d => d.Id == group.Second.Device.Id).ExecuteUpdateAsync(u => u
					.SetProperty(d => d.TrustState, DeviceTrustState.Revoked)
					.SetProperty(d => d.RevokedAtUtc, now));
				break;
		}

		context.Clock.Advance(TimeSpan.FromSeconds(4));
		await DispatchAsync(context, task.Id);

		Assert.Empty(_sender.To(token));
		Assert.Equal(SyncPushOutcome.NoEnabledDevice, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	[Fact]
	public async Task ASupersededAccountContext_GetsNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string token = await RegisterAsync(context, db, group.Second);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		await db.SyncAccounts.Where(a => a.Id == group.Second.Account.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.EndedAtUtc, now));
		context.Clock.Advance(TimeSpan.FromSeconds(4));

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));

		Assert.Empty(_sender.To(token));
	}

	[Fact]
	public async Task AProviderFailure_IsRetriedWithBackoff_AndKeptAsFailedAtTheLimit()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string failing = await RegisterAsync(context, db, group.Second);
		string working = await RegisterAsync(context, db, group.Third);
		_sender.Results[failing] = PushSendResult.Failed("provider down");

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));

		Assert.Equal(PushDispatchOutcome.Retry, await DispatchAsync(context, task.Id));
		SyncPushTaskEntity first = await TaskAsync(context, task.Id);
		Assert.Equal(SyncPushTaskStatus.Pending, first.Status);
		Assert.Equal(1, first.FailureCount);
		Assert.Equal(context.Clock.GetUtcNow().UtcDateTime.AddSeconds(5), first.NextAttemptAtUtc);
		Assert.Equal("provider down", first.LastError);

		context.Clock.Advance(TimeSpan.FromSeconds(5));
		Assert.Equal(PushDispatchOutcome.Retry, await DispatchAsync(context, task.Id));
		Assert.Equal(context.Clock.GetUtcNow().UtcDateTime.AddSeconds(10), (await TaskAsync(context, task.Id)).NextAttemptAtUtc);

		context.Clock.Advance(TimeSpan.FromSeconds(10));
		Assert.Equal(PushDispatchOutcome.Retry, await DispatchAsync(context, task.Id));

		SyncPushTaskEntity failed = await TaskAsync(context, task.Id);
		Assert.Equal(SyncPushTaskStatus.Failed, failed.Status);
		Assert.Equal(3, failed.FailureCount);
		Assert.Null(OutcomeOf(failed, group.Second));
		Assert.Equal(3, _sender.To(failing).Length);
		Assert.Single(_sender.To(working));

		context.Clock.Advance(TimeSpan.FromHours(1));
		Assert.Null(await ClaimOwnAsync(context, task.Id));
	}

	[Fact]
	public async Task AProviderFailure_WhileAnotherPersonsPresenceIsUnreadable_KeepsTheTaskPastTheLimit_UntilThatPersonIsDecided()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string failing = await RegisterAsync(context, db, group.Second);
		string waiting = await RegisterAsync(context, db, group.Third);
		_sender.Results[failing] = PushSendResult.Failed("provider down");
		_presence.States[group.Third.LegacyUserId] = PresenceState.Unavailable;

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));

		foreach (int backoff in new[] { 5, 10, 20, 40 })
		{
			Assert.Equal(PushDispatchOutcome.Retry, await DispatchAsync(context, task.Id));
			SyncPushTaskEntity pending = await TaskAsync(context, task.Id);
			Assert.Equal(SyncPushTaskStatus.Pending, pending.Status);
			Assert.Equal(context.Clock.GetUtcNow().UtcDateTime.AddSeconds(backoff), pending.NextAttemptAtUtc);
			Assert.Null(OutcomeOf(pending, group.Third));
			context.Clock.Advance(TimeSpan.FromSeconds(backoff));
		}

		Assert.Equal(4, (await TaskAsync(context, task.Id)).FailureCount);
		Assert.Empty(_sender.To(waiting));

		_presence.States[group.Third.LegacyUserId] = PresenceState.Offline;
		Assert.Equal(PushDispatchOutcome.Retry, await DispatchAsync(context, task.Id));

		SyncPushTaskEntity failed = await TaskAsync(context, task.Id);
		Assert.Equal(SyncPushTaskStatus.Failed, failed.Status);
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(failed, group.Third));
		Assert.Single(_sender.To(waiting));
		Assert.Null(OutcomeOf(failed, group.Second));
	}

	[Theory]
	[InlineData(SyncPushKind.FriendRequest)]
	[InlineData(SyncPushKind.FriendAccepted)]
	[InlineData(SyncPushKind.FriendRejected)]
	[InlineData(SyncPushKind.Blocked)]
	public async Task ARelationEvent_CommitsItsTaskWithTheEvent_SoACrashRightAfterTheCommitLosesNoPush(SyncPushKind kind)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember actor = await context.CreateMemberAsync(db);
		TestMember other = await context.CreateMemberAsync(db);
		if (kind is SyncPushKind.FriendAccepted or SyncPushKind.FriendRejected)
		{
			db.Friendships.Add(new FriendshipEntity(other.LegacyUserId, actor.LegacyUserId));
			await db.SaveChangesAsync();
		}
		else if (kind is SyncPushKind.Blocked)
		{
			await MembershipTestContext.BefriendAsync(db, other.LegacyUserId, actor.LegacyUserId);
		}

		string otherPhone = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == other.LegacyUserId)).Phone;

		await using AppDbContext crashing = fixture.CreateContext(new ThrowAfterCommitInterceptor());
		Task mutation = kind switch
		{
			SyncPushKind.FriendRequest => context.Friendships(crashing).AddFriend(actor.LegacyUserId, otherPhone, actor.Principal),
			SyncPushKind.FriendAccepted => context.Friendships(crashing).RespondToFriendRequest(other.LegacyUserId, actor.LegacyUserId, FriendshipStatus.Accepted, actor.Principal),
			SyncPushKind.FriendRejected => context.Friendships(crashing).RespondToFriendRequest(other.LegacyUserId, actor.LegacyUserId, FriendshipStatus.Rejected, actor.Principal),
			_ => context.PersonalRelations(crashing).BlockAsync(actor.Principal, other.LegacyUserId),
		};
		await Assert.ThrowsAsync<InvalidOperationException>(() => mutation);

		await using AppDbContext read = context.CreateContext();
		SyncPushTaskEntity task = await read.SyncPushTasks.AsNoTracking().Include(t => t.Recipients)
			.SingleAsync(t => t.SubjectUserId == actor.LegacyUserId && t.Kind == kind);
		Assert.Equal(other.LegacyUserId, Assert.Single(task.Recipients).RecipientUserId);
		Assert.Equal(context.Clock.GetUtcNow().UtcDateTime.AddSeconds(5), task.DueAtUtc);
	}

	[Fact]
	public async Task AnUnregisteredToken_EndsItsBinding()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string dead = await RegisterAsync(context, db, group.Second);
		_sender.Results[dead] = PushSendResult.Unregistered;

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));

		await using AppDbContext read = context.CreateContext();
		Assert.NotNull((await read.SyncPushRegistrations.AsNoTracking().SingleAsync(r => r.DeviceRegistrationId == group.Second.Device.Id)).EndedAtUtc);
		Assert.Equal(SyncPushOutcome.NoEnabledDevice, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	[Fact]
	public async Task AnUnregisteredTokenBoundWhileItsTaskWasBeingDispatched_EndsItsBinding()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		PushTaskClaim claim = (await ClaimOwnAsync(context, task.Id))!;

		BeforeReadingBindingsInterceptor bind = new(async () =>
		{
			context.Clock.Advance(TimeSpan.FromSeconds(1));
			await using AppDbContext bindDb = context.CreateContext();
			_sender.Results[await RegisterAsync(context, bindDb, group.Second)] = PushSendResult.Unregistered;
		});
		await using AppDbContext dispatchDb = fixture.CreateContext(bind);
		Assert.Equal(PushDispatchOutcome.Completed, await context.PushDispatch(dispatchDb, _presence, _sender).DispatchAsync(claim));

		await using AppDbContext read = context.CreateContext();
		Assert.NotNull((await read.SyncPushRegistrations.AsNoTracking().SingleAsync(r => r.DeviceRegistrationId == group.Second.Device.Id)).EndedAtUtc);
	}

	/// <summary>Runs <paramref name="action"/> once, right before the dispatcher reads the push bindings.</summary>
	private sealed class BeforeReadingBindingsInterceptor(Func<Task> action) : DbCommandInterceptor
	{
		private bool _done;

		public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
			DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
		{
			if (!_done && command.CommandText.Contains("FROM \"SyncPushRegistrations\""))
			{
				_done = true;
				await action();
			}

			return result;
		}
	}

	[Fact]
	public async Task AnExpiredLease_IsClaimedAgain_AndTheOldOwnerCanNoLongerFinishIt()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string token = await RegisterAsync(context, db, group.Second);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		PushTaskClaim stale = (await ClaimOwnAsync(context, task.Id))!;

		context.Clock.Advance(TimeSpan.FromSeconds(30));
		Assert.Null(await ClaimOwnAsync(context, task.Id));

		context.Clock.Advance(TimeSpan.FromSeconds(31));
		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));

		await using AppDbContext staleDb = context.CreateContext();
		Assert.Equal(PushDispatchOutcome.LeaseLost, await context.PushDispatch(staleDb, _presence, _sender).DispatchAsync(stale));
		Assert.Single(_sender.To(token));
		Assert.Equal(2, (await TaskAsync(context, task.Id)).AttemptCount);
	}

	[Fact]
	public async Task EverySend_RenewsTheLease_SoNoOtherDispatcherCanClaimTheTaskWhileItIsSending()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await RegisterAsync(context, db, group.Second);
		await RegisterAsync(context, db, group.Third);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		PushTaskClaim claim = (await ClaimOwnAsync(context, task.Id))!;

		bool claimedByAnother = false;
		_sender.AfterSend = async () =>
		{
			context.Clock.Advance(TimeSpan.FromSeconds(59));
			claimedByAnother |= await ClaimOwnAsync(context, task.Id) is not null;
		};

		await using AppDbContext dispatchDb = context.CreateContext();
		Assert.Equal(PushDispatchOutcome.Completed, await context.PushDispatch(dispatchDb, _presence, _sender).DispatchAsync(claim));

		Assert.False(claimedByAnother);
		Assert.Equal(2, _sender.Sent.Count);
		Assert.Equal(SyncPushTaskStatus.Completed, (await TaskAsync(context, task.Id)).Status);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ALeaseTakenOverMidDispatch_StopsTheOldOwner_BeforeItSendsOrRecordsAnythingMore(bool anotherPersonIsStillToBeSent)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await RegisterAsync(context, db, group.Second);
		if (anotherPersonIsStillToBeSent)
		{
			await RegisterAsync(context, db, group.Third);
		}

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		PushTaskClaim stale = (await ClaimOwnAsync(context, task.Id))!;

		PushTaskClaim? takeover = null;
		_sender.AfterSend = async () =>
		{
			if (takeover is null)
			{
				context.Clock.Advance(TimeSpan.FromSeconds(61));
				takeover = await ClaimOwnAsync(context, task.Id);
			}
		};

		await using AppDbContext staleDb = context.CreateContext();
		Assert.Equal(PushDispatchOutcome.LeaseLost, await context.PushDispatch(staleDb, _presence, _sender).DispatchAsync(stale));

		Assert.NotNull(takeover);
		Assert.Single(_sender.Sent);
		SyncPushTaskEntity row = await TaskAsync(context, task.Id);
		Assert.Empty(row.Recipients);
		Assert.Equal(SyncPushTaskStatus.Leased, row.Status);
		Assert.Equal(takeover.Owner, row.LeaseOwner);
	}

	[Fact]
	public async Task ADeviceRevokedMidDispatch_IsSkippedAfterTheFirstDeviceOfTheSamePerson()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember secondPhone = await context.AddDeviceAsync(db, group.Second);
		string token = await RegisterAsync(context, db, group.Second);
		await RegisterAsync(context, db, secondPhone);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		_sender.AfterSend = async () =>
		{
			_sender.AfterSend = null;
			TestMember other = _sender.Sent[0].Token == token ? secondPhone : group.Second;
			DateTime now = context.Clock.GetUtcNow().UtcDateTime;
			await using AppDbContext revoke = context.CreateContext();
			await revoke.SyncDeviceRegistrations.Where(d => d.Id == other.Device.Id).ExecuteUpdateAsync(u => u
				.SetProperty(d => d.TrustState, DeviceTrustState.Revoked)
				.SetProperty(d => d.RevokedAtUtc, now));
		};

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.Single(_sender.Sent);
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ATokenReplacedMidDispatch_ReceivesOnePushAtTheNewToken(bool samePerson)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember secondPhone = samePerson ? await context.AddDeviceAsync(db, group.Second) : group.Third;
		string token = await RegisterAsync(context, db, group.Second);
		await RegisterAsync(context, db, secondPhone);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		TestMember? other = null;
		string? replacement = null;
		_sender.AfterSend = async () =>
		{
			_sender.AfterSend = null;
			other = _sender.Sent[0].Token == token ? secondPhone : group.Second;
			await using AppDbContext change = context.CreateContext();
			replacement = await RegisterAsync(context, change, other, "android");
		};

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.NotNull(replacement);
		Assert.Equal(OperatingSystemType.android, Assert.Single(_sender.To(replacement)).Platform);
		Assert.Equal(2, _sender.Sent.Count);
		Assert.NotNull(other);
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(await TaskAsync(context, task.Id), other));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ARecipientWhoReadTheMessageOrWasRemovedDuringTheFirstSend_GetsNoPushOnTheSecondDevice(bool read)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember secondPhone = await context.AddDeviceAsync(db, group.Second);
		await RegisterAsync(context, db, group.Second);
		await RegisterAsync(context, db, secondPhone);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		_sender.AfterSend = async () =>
		{
			_sender.AfterSend = null;
			await using AppDbContext change = context.CreateContext();
			if (read)
			{
				await SendAsync(context, change, group.Second, group.Chat.Id);
			}
			else
			{
				Assert.True((await context.Membership(change).RemoveMemberAsync(group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);
			}
		};

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.Single(_sender.Sent);
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	[Theory]
	[InlineData(PresenceState.Unavailable, 2)]
	[InlineData(PresenceState.Online, 1)]
	public async Task PresenceChangedDuringTheFirstSend_StopsTheSecondDeviceOnlyWhenOnline(PresenceState state, int expected)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await RegisterAsync(context, db, group.Second);
		await RegisterAsync(context, db, await context.AddDeviceAsync(db, group.Second));

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		_sender.AfterSend = () =>
		{
			_presence.States[group.Second.LegacyUserId] = state;
			return Task.CompletedTask;
		};

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.Equal(expected, _sender.Sent.Count);
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	[Theory]
	[InlineData(SyncPushOutcome.Seen)]
	[InlineData(SyncPushOutcome.NoRights)]
	public async Task ARecipientWhoReadTheMessageOrWasRemovedMidDispatch_GetsNothing(SyncPushOutcome expected)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string second = await RegisterAsync(context, db, group.Second);
		await RegisterAsync(context, db, group.Third);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		TestMember? other = null;
		_sender.AfterSend = async () =>
		{
			_sender.AfterSend = null;
			other = _sender.Sent[0].Token == second ? group.Third : group.Second;
			await using AppDbContext change = context.CreateContext();
			if (expected == SyncPushOutcome.Seen)
			{
				// The recipient's own send marks the earlier incoming message Seen.
				await SendAsync(context, change, other, group.Chat.Id);
			}
			else
			{
				Assert.True((await context.Membership(change).RemoveMemberAsync(group.Founder.Principal, group.Chat.Id, other.LegacyUserId)).IsSuccess);
			}
		};

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.Single(_sender.Sent);
		Assert.NotNull(other);
		Assert.Equal(expected, OutcomeOf(await TaskAsync(context, task.Id), other));
	}

	[Fact]
	public async Task TheRetryBackoff_StaysAtItsMaximum_AfterAnyNumberOfFailures()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		context.Clock.Advance(TimeSpan.FromSeconds(5));
		await db.SyncPushTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.FailureCount, 5000));
		PushTaskClaim claim = (await ClaimOwnAsync(context, task.Id))!;

		await using AppDbContext storeDb = context.CreateContext();
		Assert.True(await context.PushTasks(storeDb).ReleaseForRetryKeepingPendingAsync(claim, "provider down"));

		SyncPushTaskEntity row = await TaskAsync(context, task.Id);
		Assert.Equal(SyncPushTaskStatus.Pending, row.Status);
		Assert.Equal(5001, row.FailureCount);
		Assert.Equal(context.Clock.GetUtcNow().UtcDateTime.AddSeconds(300), row.NextAttemptAtUtc);
	}

	[Fact]
	public async Task ConcurrentClaims_TakeEachTaskOnce()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		long[] own = [
			(await SendAsync(context, db, group.Founder, group.Chat.Id)).Id,
			(await SendAsync(context, db, group.Second, group.Chat.Id)).Id,
			(await SendAsync(context, db, group.Third, group.Chat.Id)).Id,
		];
		context.Clock.Advance(TimeSpan.FromSeconds(5));

		async Task<long[]> ClaimAllAsync(string owner)
		{
			await using AppDbContext claimDb = context.CreateContext();
			List<long> ids = [];
			IReadOnlyList<PushTaskClaim> claims;
			do
			{
				claims = await context.PushTasks(claimDb).ClaimAsync(owner, 1);
				ids.AddRange(claims.Select(c => c.Id));
			}
			while (claims.Count > 0);
			return [.. ids];
		}

		long[][] results = await Task.WhenAll(ClaimAllAsync("worker-a"), ClaimAllAsync("worker-b"));

		Assert.Empty(results[0].Intersect(results[1]));
		Assert.All(own, id => Assert.Contains(id, results[0].Concat(results[1])));

		foreach (long id in own)
		{
			await using AppDbContext dispatchDb = context.CreateContext();
			PushTaskClaim claim = new(id, results[0].Contains(id) ? "worker-a" : "worker-b");
			Assert.Equal(PushDispatchOutcome.Completed, await context.PushDispatch(dispatchDb, _presence, _sender).DispatchAsync(claim));
		}
	}

	[Fact]
	public async Task ALegacyMessage_IsPrivate_AndReachesOnlyMembersItsRightsCover()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string second = await RegisterAsync(context, db, group.Second);
		string outsider = await RegisterAsync(context, db, group.Outsider);

		MessageEntity message = await MembershipTestContext.SendLegacyAsync(
			db, group.Chat, group.Founder.LegacyUserId, MessageText, context.Clock.GetUtcNow().UtcDateTime);
		context.PushQueue(db).StageNewLegacyMessage(group.Chat.Id, message.Id, group.Founder.LegacyUserId);
		await db.SaveChangesAsync();
		SyncPushTaskEntity task = await db.SyncPushTasks.AsNoTracking().SingleAsync(t => t.LegacyMessageId == message.Id);

		context.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.True((await context.Membership(db).AddMembersAsync(group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);
		context.Clock.Advance(TimeSpan.FromSeconds(4));

		await DispatchAsync(context, task.Id);

		SentPush push = Assert.Single(_sender.To(second));
		Assert.Equal(PushDispatchService.PrivateBody, push.Message.Body);
		Assert.Equal(group.Chat.Id.ToString(), push.Message.ChatId);
		Assert.Empty(_sender.To(outsider));
		Assert.Equal(SyncPushOutcome.NoRights, OutcomeOf(await TaskAsync(context, task.Id), group.Outsider));
	}

	[Theory]
	[InlineData(SyncPushKind.FriendRequest, true)]
	[InlineData(SyncPushKind.FriendAccepted, true)]
	[InlineData(SyncPushKind.FriendRejected, true)]
	[InlineData(SyncPushKind.Blocked, true)]
	[InlineData(SyncPushKind.FriendRequest, false)]
	[InlineData(SyncPushKind.FriendAccepted, false)]
	[InlineData(SyncPushKind.FriendRejected, false)]
	[InlineData(SyncPushKind.Blocked, false)]
	public async Task ARelationPush_IsSentOnlyWhileTheAnnouncedRelationStillHolds(SyncPushKind kind, bool removed)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember actor = await context.CreateMemberAsync(db);
		TestMember recipient = await context.CreateMemberAsync(db);
		string token = await RegisterAsync(context, db, recipient);
		if (kind is SyncPushKind.FriendRequest)
		{
			db.Friendships.Add(new FriendshipEntity(actor.LegacyUserId, recipient.LegacyUserId));
			context.PushQueue(db).StageFriendRequest(recipient.LegacyUserId, actor.LegacyUserId);
			await db.SaveChangesAsync();
		}
		else if (kind is SyncPushKind.FriendAccepted)
		{
			await MembershipTestContext.BefriendAsync(db, recipient.LegacyUserId, actor.LegacyUserId);
			context.PushQueue(db).StageFriendAccepted(recipient.LegacyUserId, actor.LegacyUserId);
			await db.SaveChangesAsync();
		}
		else if (kind is SyncPushKind.FriendRejected)
		{
			db.Friendships.Add(new FriendshipEntity(recipient.LegacyUserId, actor.LegacyUserId) { Status = FriendshipStatus.Rejected });
			context.PushQueue(db).StageFriendRejected(recipient.LegacyUserId, actor.LegacyUserId);
			await db.SaveChangesAsync();
		}
		else
		{
			await MembershipTestContext.BefriendAsync(db, recipient.LegacyUserId, actor.LegacyUserId);
			Assert.True((await context.PersonalRelations(db).BlockAsync(actor.Principal, recipient.LegacyUserId)).IsSuccess);
		}

		SyncPushTaskEntity task = await db.SyncPushTasks.AsNoTracking()
			.SingleAsync(t => t.SubjectUserId == actor.LegacyUserId && t.Kind == kind);
		if (removed)
		{
			if (kind is SyncPushKind.Blocked)
			{
				Assert.True((await context.PersonalRelations(db).UnblockAsync(actor.Principal, recipient.LegacyUserId)).IsSuccess);
			}
			else if (kind is SyncPushKind.FriendRejected)
			{
				await db.Friendships.Where(f => f.SenderUserId == recipient.LegacyUserId && f.TargetUserId == actor.LegacyUserId)
					.ExecuteUpdateAsync(u => u.SetProperty(f => f.Status, FriendshipStatus.Pending));
			}
			else
			{
				Assert.True((await context.PersonalRelations(db).RemoveContactAsync(actor.Principal, recipient.LegacyUserId)).IsSuccess);
			}
		}

		context.Clock.Advance(TimeSpan.FromSeconds(5));
		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.Equal(removed ? 0 : 1, _sender.To(token).Length);
		Assert.Equal(removed ? SyncPushOutcome.NoRights : SyncPushOutcome.Sent, OutcomeOf(await TaskAsync(context, task.Id), recipient));
	}

	[Fact]
	public async Task NonMessageEvents_GoThroughTheSameDelayedTask_WithAPrivateBody()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string founder = await RegisterAsync(context, db, group.Founder);
		string second = await RegisterAsync(context, db, group.Second);
		string outsider = await RegisterAsync(context, db, group.Outsider);

		FriendshipEntity requestRow = await db.Friendships.SingleAsync(f =>
			f.SenderUserId == group.Founder.LegacyUserId && f.TargetUserId == group.Outsider.LegacyUserId);
		requestRow.Status = FriendshipStatus.Pending;
		context.PushQueue(db).StageNewChat(
			[group.Founder.LegacyUserId, group.Second.LegacyUserId, group.Founder.LegacyUserId], group.Founder.LegacyUserId, group.Chat.Id);
		context.PushQueue(db).StageFriendRequest(group.Outsider.LegacyUserId, group.Founder.LegacyUserId);
		await db.SaveChangesAsync();
		long[] tasks = await db.SyncPushTasks.AsNoTracking()
			.Where(t => t.SubjectUserId == group.Founder.LegacyUserId && t.Kind != SyncPushKind.Message)
			.OrderBy(t => t.Id)
			.Select(t => t.Id)
			.ToArrayAsync();
		Assert.Equal(2, tasks.Length);
		Assert.Equal([group.Second.LegacyUserId], await db.SyncPushTaskRecipients.Where(r => r.TaskId == tasks[0]).Select(r => r.RecipientUserId).ToArrayAsync());

		context.Clock.Advance(TimeSpan.FromSeconds(4));
		Assert.Null(await ClaimOwnAsync(context, tasks[0]));
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.All(await DispatchAllAsync(context, tasks), outcome => Assert.Equal(PushDispatchOutcome.Completed, outcome));

		PushMessage newChat = Assert.Single(_sender.To(second)).Message;
		Assert.Equal(("New Created chat", PushDispatchService.PrivateBody, "Chats", group.Chat.Id.ToString()), (newChat.Title, newChat.Body, newChat.Route, newChat.ChatId));
		PushMessage request = Assert.Single(_sender.To(outsider)).Message;
		Assert.Equal(("New Request", PushDispatchService.PrivateBody, "Requests", (string?)null), (request.Title, request.Body, request.Route, request.ChatId));
		Assert.Equal(group.Outsider.Account.Id, request.AccountContextId);
		Assert.Empty(_sender.To(founder));
	}

	[Fact]
	public async Task ReleasingAFailedTask_ReachesOnlyThePeopleWhoWereNeverShownIt()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember secondPhone = await context.AddDeviceAsync(db, group.Second);
		string shown = await RegisterAsync(context, db, group.Second);
		string failingBeside = await RegisterAsync(context, db, secondPhone);
		string neverShown = await RegisterAsync(context, db, group.Third);
		_sender.Results[failingBeside] = PushSendResult.Failed("provider down");
		_sender.Results[neverShown] = PushSendResult.Failed("provider down");

		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		await FailAsync(context, task.Id);
		Assert.Equal(SyncPushOutcome.SentToSome, OutcomeOf(await TaskAsync(context, task.Id), group.Second));

		_sender.Results.Clear();
		_sender.Sent.Clear();
		Assert.True(await context.PushTasks(db).ReleaseFailedAsync(int.MaxValue) >= 1);
		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));

		Assert.Equal([neverShown], _sender.Sent.Select(s => s.Token));
		Assert.Empty(_sender.To(shown));
		SyncPushTaskEntity done = await TaskAsync(context, task.Id);
		Assert.Equal(SyncPushTaskStatus.Completed, done.Status);
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(done, group.Second));
		Assert.Equal(SyncPushOutcome.Sent, OutcomeOf(done, group.Third));
	}

	[Fact]
	public async Task ReleasingAFailedTask_OfAMessageReadMeanwhile_ShowsNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string token = await RegisterAsync(context, db, group.Second);
		_sender.Results[token] = PushSendResult.Failed("provider down");
		SyncPushTaskEntity task = await SendAsync(context, db, group.Founder, group.Chat.Id);
		await FailAsync(context, task.Id);

		// The second member's own send marks the older incoming message Seen (OwnSend).
		await SendAsync(context, db, group.Second, group.Chat.Id);
		_sender.Results.Clear();
		_sender.Sent.Clear();
		await context.PushTasks(db).ReleaseFailedAsync(int.MaxValue);

		Assert.Equal(PushDispatchOutcome.Completed, await DispatchAsync(context, task.Id));
		Assert.Empty(_sender.To(token));
		Assert.Equal(SyncPushOutcome.Seen, OutcomeOf(await TaskAsync(context, task.Id), group.Second));
	}

	/// <summary>Dispatches a task whose provider keeps failing until its attempts are used up.</summary>
	private async Task FailAsync(MembershipTestContext context, long taskId)
	{
		foreach (int wait in new[] { 5, 5, 10 })
		{
			context.Clock.Advance(TimeSpan.FromSeconds(wait));
			Assert.Equal(PushDispatchOutcome.Retry, await DispatchAsync(context, taskId));
		}

		Assert.Equal(SyncPushTaskStatus.Failed, (await TaskAsync(context, taskId)).Status);
	}
}
