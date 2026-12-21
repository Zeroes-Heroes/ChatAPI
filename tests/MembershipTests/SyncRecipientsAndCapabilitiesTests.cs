using System.Text.Json;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Services.Contacts.Models;
using Services.Delivery;
using Services.Delivery.Models;
using Services.Membership.Models;
using Services.Messaging.Models;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Services.Utilities;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// Block 6 of the v1 surface against a real PostgreSQL and the real services: the author's recipient
/// set per message (MESSAGE_SYNC_ANALYSIS:45), the per-account send right of a chat with its journal
/// change when a personal block or contact removal flips it (:125-129), and member identities under the
/// unknown rule (:129).
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SyncRecipientsAndCapabilitiesTests(DatabaseFixture fixture)
{
	private static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	// ---------------------------------------------------------------- recipient set

	[Fact]
	public async Task AuthorsDelivery_CarriesTheRecipientSet_OnHistoryDeltaAndLive_AndNobodyElsesDoes()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "to the group");
		string[] expected = [.. new[] { group.Second.Account.Id, group.Third.Account.Id }.Order(StringComparer.Ordinal)];

		MessageDelivery fromHistory = await HistoryDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-recipients-author");
		Assert.Equal(expected, fromHistory.RecipientAccountContextIds);

		MessageDelivery fromDelta = await DeltaDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-recipients-delta");
		Assert.Equal(expected, fromDelta.RecipientAccountContextIds);

		MessageDelivery atRecipient = await HistoryDeliveryAsync(context, db, group.Second, group.Chat.Id, sent, "conn-recipients-other");
		Assert.Null(atRecipient.RecipientAccountContextIds);

		SyncOutboxEntity outbox = await db.SyncOutbox.AsNoTracking()
			.SingleAsync(o => o.MessageId == sent.Message.MessageId && o.ChangeKind == SyncChangeKind.Message);
		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(new DeliveryTask(
			SyncProtocol.Version, outbox.Id, sent.Message.ChatId, sent.Message.MessageId, sent.Message.ChangeSequence,
			DeliveryEventId.ForChatChange(sent.Message.ChatId, long.Parse(sent.Message.ChangeSequence))));
		Assert.False(outcome.IsUnprocessable);

		LiveEvent toAuthor = LiveTo(context, group.Founder);
		Assert.Equal(expected, toAuthor.Change.Message!.RecipientAccountContextIds);
		Assert.Null(LiveTo(context, group.Second).Change.Message!.RecipientAccountContextIds);
		Assert.Null(LiveTo(context, group.Third).Change.Message!.RecipientAccountContextIds);
	}

	[Fact]
	public async Task RecipientSet_KeepsARemovedMember_ForItsOldMessages_AndAddsSharedHistoryOnlyToThoseMessages()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted old = await SendAsync(context, db, group.Founder, group.Chat.Id, "before the shared period");
		context.Clock.Advance(TimeSpan.FromDays(2));
		Accepted shared = await SendAsync(context, db, group.Founder, group.Chat.Id, "inside the shared period");

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.Last24Hours, 0))).IsSuccess);

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Accepted after = await SendAsync(context, db, group.Founder, group.Chat.Id, "after both changes");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Founder, "conn-recipient-rules");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Founder, handshake, group.Chat.Id);
		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(group.Founder.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(page.Failure);
		Dictionary<string, IReadOnlyList<string>> sets = page.Value!.Changes
			.Where(c => c.Kind == ChangeKind.Message)
			.ToDictionary(c => c.Message!.Message.MessageId, c => c.Message!.RecipientAccountContextIds!);

		Assert.Equal(Sorted(group.Second, group.Third), sets[old.Message.MessageId]);
		Assert.Equal(Sorted(group.Second, group.Third, group.Outsider), sets[shared.Message.MessageId]);
		Assert.Equal(Sorted(group.Third, group.Outsider), sets[after.Message.MessageId]);
		Assert.All(sets.Values, set => Assert.DoesNotContain(group.Founder.Account.Id, set));
	}

	[Fact]
	public async Task RecipientSet_OfTheAuthorsFrozenArchive_ComesFromItsFreezeSnapshot()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Second, group.Chat.Id, "then I was removed");

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.Last24Hours, 0))).IsSuccess);

		MessageDelivery archived = await HistoryDeliveryAsync(context, db, group.Second, group.Chat.Id, sent, "conn-frozen-author");
		Assert.Equal(Sorted(group.Founder, group.Third), archived.RecipientAccountContextIds);
	}

	[Fact]
	public async Task RecipientSet_AndRecipientStates_LeaveOutASupersededContext_OnHistoryAndDelta()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "before the fresh start");

		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Third.Account.Id && m.State == SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(group.Third.Principal, new ReceiptRequest(
			SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(group.Third.Account.Id, group.Third.Device.Id, group.Third.Instance.Id), "rcpt-superseded"),
			new MembershipScope(stint.ChatId, stint.Id, stint.RightsVersion.ToString()),
			sent.Message.MessageId, ReceiptKind.Received, null))).IsSuccess);

		// The third member starts over (plan/06): the old context keeps its stint and its reported row.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		SyncAccountEntity superseded = await db.SyncAccounts.SingleAsync(a => a.Id == group.Third.Account.Id);
		superseded.EndedAtUtc = context.Clock.GetUtcNow().UtcDateTime;
		await db.SaveChangesAsync();

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Founder, "conn-superseded-history");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Founder, handshake, group.Chat.Id);
		SyncResult<SyncPage> history = await context.SyncPages(db).ReadHistoryAsync(group.Founder.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(history.Failure);
		Assert.Equal(Sorted(group.Second), Assert.Single(history.Value!.Changes,
			c => c.Kind == ChangeKind.Message && c.Message!.Message.MessageId == sent.Message.MessageId).Message!.RecipientAccountContextIds);
		Assert.DoesNotContain(history.Value.Changes,
			c => c.Kind == ChangeKind.RecipientState && c.RecipientState!.RecipientAccountContextId == group.Third.Account.Id);

		MessageDelivery fromDelta = await DeltaDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-superseded-delta");
		Assert.Equal(Sorted(group.Second), fromDelta.RecipientAccountContextIds);

		SyncHandshakeResponse again = await HandshakeAsync(context, db, group.Founder, "conn-superseded-journal");
		SyncBoundary chat = await BoundaryAsync(context, db, group.Founder, again, group.Chat.Id);
		SyncResult<SyncPage> delta = await context.SyncPages(db).ReadDeltaAsync(group.Founder.Principal,
			new SyncPageRequest(SyncProtocol.Version, again.SyncSessionId, chat, null, 100));
		Assert.Null(delta.Failure);
		Assert.DoesNotContain(delta.Value!.Changes,
			c => c.Kind == ChangeKind.RecipientState && c.RecipientState!.RecipientAccountContextId == group.Third.Account.Id);
	}

	[Fact]
	public async Task FreezeSnapshot_LeavesOutASupersededContext_FromTheArchivesRecipients()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Second, group.Chat.Id, "before the fresh start");

		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Third.Account.Id && m.State == SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(group.Third.Principal, new ReceiptRequest(
			SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(group.Third.Account.Id, group.Third.Device.Id, group.Third.Instance.Id), "rcpt-superseded-freeze"),
			new MembershipScope(stint.ChatId, stint.Id, stint.RightsVersion.ToString()),
			sent.Message.MessageId, ReceiptKind.Received, null))).IsSuccess);

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		SyncAccountEntity superseded = await db.SyncAccounts.SingleAsync(a => a.Id == group.Third.Account.Id);
		superseded.EndedAtUtc = context.Clock.GetUtcNow().UtcDateTime;
		await db.SaveChangesAsync();

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		SyncMembershipEntity frozen = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Second.Account.Id && m.State == SyncMembershipState.Frozen);
		List<string> snapshotRecipients = await db.SyncMembershipMessageStatusSnapshots.AsNoTracking()
			.Where(s => s.MembershipId == frozen.Id && s.MessageId == sent.Message.MessageId)
			.Select(s => s.RecipientAccountId)
			.ToListAsync();
		Assert.Equal(Sorted(group.Founder), snapshotRecipients);

		MessageDelivery archived = await HistoryDeliveryAsync(context, db, group.Second, group.Chat.Id, sent, "conn-frozen-superseded");
		Assert.Equal(Sorted(group.Founder), archived.RecipientAccountContextIds);
	}

	[Fact]
	public async Task LiveAuthorsDelivery_LeavesOutARecipientSetBeyondTheHubLimit_WhichDeltaStillCarries()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember author = await context.CreateMemberAsync(db);
		TestMember reader = await context.CreateMemberAsync(db);

		// Enough people that their ids alone exceed the hub limit; none needs a device.
		List<UserEntity> users = [.. Enumerable.Range(0, 900).Select(_ =>
			new UserEntity($"Test {Guid.NewGuid():N}", $"+1555{Random.Shared.Next(1000000, 9999999)}"))];
		db.Users.AddRange(users);
		await db.SaveChangesAsync();
		List<SyncAccountEntity> accounts = [.. users.Select(u =>
			new SyncAccountEntity($"acct-{Guid.NewGuid():N}", u.Id, context.Clock.GetUtcNow().UtcDateTime))];
		db.SyncAccounts.AddRange(accounts);
		db.SyncAccountCatalogCounters.AddRange(accounts.Select(a => new SyncAccountCatalogCounterEntity(a.Id)));
		await db.SaveChangesAsync();

		int[] members = [author.LegacyUserId, reader.LegacyUserId, .. users.Select(u => u.Id)];
		ChatEntity chat = new("Large group", [.. await db.Users.Where(u => members.Contains(u.Id)).ToListAsync()]);
		db.Chats.Add(chat);
		await db.SaveChangesAsync();
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, members);
			await tx.CommitAsync();
		}

		Accepted sent = await SendAsync(context, db, author, chat.Id, "to everyone");

		SyncOutboxEntity outbox = await db.SyncOutbox.AsNoTracking()
			.SingleAsync(o => o.MessageId == sent.Message.MessageId && o.ChangeKind == SyncChangeKind.Message);
		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(new DeliveryTask(
			SyncProtocol.Version, outbox.Id, sent.Message.ChatId, sent.Message.MessageId, sent.Message.ChangeSequence,
			DeliveryEventId.ForChatChange(sent.Message.ChatId, long.Parse(sent.Message.ChangeSequence))));
		Assert.False(outcome.IsUnprocessable);

		SentEvent toAuthor = Assert.Single(context.Hub.Sent, s => s.Audience.Single() == $"sync-device:{author.Device.Id}");
		Assert.True(System.Text.Encoding.UTF8.GetByteCount(Assert.IsType<string>(toAuthor.Payload)) < SyncProtocol.MaxHubMessageBytes);
		LiveEvent live = LiveTo(context, author);
		Assert.Equal(sent.Message.MessageId, live.Change.Message!.Message.MessageId);
		Assert.Null(live.Change.Message.RecipientAccountContextIds);

		string[] everyoneButTheAuthor = [.. accounts.Select(a => a.Id).Append(reader.Account.Id).Order(StringComparer.Ordinal)];
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, author, "conn-large-delta");
		SyncBoundary boundary = await BoundaryAsync(context, db, author, handshake, chat.Id);
		MessageDelivery? fromDelta = null;
		string? cursor = null;
		do
		{
			SyncResult<SyncPage> page = await context.SyncPages(db).ReadDeltaAsync(author.Principal,
				new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, cursor, 100));
			Assert.Null(page.Failure);
			fromDelta ??= page.Value!.Changes.FirstOrDefault(c => c.Kind == ChangeKind.Message)?.Message;
			cursor = page.Value!.NextCursor;
		}
		while (fromDelta is null && cursor is not null);

		Assert.Equal(sent.Message.MessageId, fromDelta!.Message.MessageId);
		Assert.Equal(everyoneButTheAuthor, fromDelta.RecipientAccountContextIds);
	}

	// ---------------------------------------------------------------- send right

	[Fact]
	public async Task SendRight_FollowsAPersonalBlock_WithOneJournalChangePerFlip_InTheChatAndBothCatalogs()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember a, TestMember b, ChatEntity chat) = await PersonalChatAsync(context, db);
		string chatId = chat.Id.ToString();

		Assert.True((await CatalogSnapshotAsync(context, db, a, chat.Id, "conn-right-open")).CanSendNewMessages);
		int chatChanges = await ChatChangesAsync(db, chatId);

		Assert.True((await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId)).IsSuccess);

		Assert.False((await CatalogSnapshotAsync(context, db, a, chat.Id, "conn-right-blocker")).CanSendNewMessages);
		Assert.False((await CatalogSnapshotAsync(context, db, b, chat.Id, "conn-right-blocked")).CanSendNewMessages);
		Assert.Equal(chatChanges + 1, await ChatChangesAsync(db, chatId));
		foreach (TestMember side in new[] { a, b })
		{
			Assert.Equal(1, await db.SyncCatalogEntries.AsNoTracking()
				.CountAsync(e => e.AccountId == side.Account.Id && e.ChatId == chatId && e.Kind == SyncChangeKind.Chat));
		}

		// The journal change resolves to the new snapshot on the chat stream itself.
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, b, "conn-right-delta");
		SyncBoundary boundary = await BoundaryAsync(context, db, b, handshake, chat.Id);
		SyncResult<SyncPage> delta = await context.SyncPages(db).ReadDeltaAsync(b.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 100));
		Assert.Null(delta.Failure);
		Assert.False(delta.Value!.Changes.Last(c => c.Kind == ChangeKind.Chat).Chat!.CanSendNewMessages);

		// Already suspended: removing the contact as well flips nothing, so nothing is journalled.
		Assert.True((await context.PersonalRelations(db).RemoveContactAsync(b.Principal, a.LegacyUserId)).IsSuccess);
		Assert.Equal(chatChanges + 1, await ChatChangesAsync(db, chatId));

		// Unblocking alone does not restore a removed contact.
		Assert.True((await context.PersonalRelations(db).UnblockAsync(a.Principal, b.LegacyUserId)).IsSuccess);
		Assert.Equal(chatChanges + 1, await ChatChangesAsync(db, chatId));
		Assert.False((await CatalogSnapshotAsync(context, db, a, chat.Id, "conn-right-removed")).CanSendNewMessages);
	}

	[Fact]
	public async Task SendRight_ReturnsOnUnblock_AndAGroupIsNeverGated()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember a, TestMember b, ChatEntity chat) = await PersonalChatAsync(context, db);
		TestMember c = await context.CreateMemberAsync(db);
		ChatEntity group = await MembershipTestContext.CreateLegacyChatAsync(db, "Group", a.LegacyUserId, b.LegacyUserId, c.LegacyUserId);
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(group.Id, group.Name, [a.LegacyUserId, b.LegacyUserId, c.LegacyUserId]);
			await tx.CommitAsync();
		}

		int groupChanges = await ChatChangesAsync(db, group.Id.ToString());
		int personalChanges = await ChatChangesAsync(db, chat.Id.ToString());

		Assert.True((await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId)).IsSuccess);
		Assert.True((await CatalogSnapshotAsync(context, db, b, group.Id, "conn-group-blocked")).CanSendNewMessages);
		Assert.Equal(groupChanges, await ChatChangesAsync(db, group.Id.ToString()));

		Assert.True((await context.PersonalRelations(db).UnblockAsync(a.Principal, b.LegacyUserId)).IsSuccess);
		Assert.True((await CatalogSnapshotAsync(context, db, b, chat.Id, "conn-personal-unblocked")).CanSendNewMessages);
		Assert.Equal(personalChanges + 2, await ChatChangesAsync(db, chat.Id.ToString()));
	}

	[Fact]
	public async Task SendRight_OfAFrozenArchive_IsFalse()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		Assert.False((await CatalogSnapshotAsync(context, db, group.Second, group.Chat.Id, "conn-frozen-right")).CanSendNewMessages);
		Assert.True((await CatalogSnapshotAsync(context, db, group.Third, group.Chat.Id, "conn-active-right")).CanSendNewMessages);
	}

	// ---------------------------------------------------------------- profiles

	[Fact]
	public async Task Profiles_FollowTheUnknownRule_AndAnswerUnknownOutsideTheCallersChats()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await MembershipTestContext.BefriendAsync(db, group.Founder.LegacyUserId, group.Second.LegacyUserId);
		TestMember friendOutside = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, group.Founder.LegacyUserId, friendOutside.LegacyUserId);

		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		SyncResult<ProfilePage> answer = await MembershipTestContext.SyncProfiles(db).ResolveAsync(group.Founder.Principal,
			new ProfileQuery(SyncProtocol.Version,
				[group.Founder.Account.Id, group.Second.Account.Id, group.Third.Account.Id, friendOutside.Account.Id, "no-such-account"]));
		Assert.Null(answer.Failure);
		List<MemberProfile> profiles = [.. answer.Value!.Profiles];

		UserEntity founder = await db.Users.AsNoTracking().SingleAsync(u => u.Id == group.Founder.LegacyUserId);
		UserEntity second = await db.Users.AsNoTracking().SingleAsync(u => u.Id == group.Second.LegacyUserId);
		Assert.Equal(new MemberProfile(group.Founder.Account.Id, true, founder.Name, founder.Phone), profiles[0]);
		// A removed member stays resolvable: it remains a recipient of its allowed old messages.
		Assert.Equal(new MemberProfile(group.Second.Account.Id, true, second.Name, second.Phone), profiles[1]);
		// A stranger sharing the group, a friend outside every shared chat and a non-existent id all read alike.
		foreach (int index in new[] { 2, 3, 4 })
		{
			Assert.False(profiles[index].Known);
			Assert.Equal(ProfileIdentity.UnknownName, profiles[index].Name);
			Assert.Equal(string.Empty, profiles[index].Phone);
		}

		// The removed member keeps its archive's participants.
		SyncResult<ProfilePage> removedView = await MembershipTestContext.SyncProfiles(db).ResolveAsync(group.Second.Principal,
			new ProfileQuery(SyncProtocol.Version, [group.Founder.Account.Id]));
		Assert.True(Assert.Single(removedView.Value!.Profiles).Known);
	}

	[Fact]
	public async Task Profiles_RefuseAnUnsupportedVersion_AndAnUnboundedOrMalformedRequest()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember caller = await context.CreateMemberAsync(db);
		var profiles = MembershipTestContext.SyncProfiles(db);

		Assert.Equal(SyncErrorCode.UnsupportedVersion,
			(await profiles.ResolveAsync(caller.Principal, new ProfileQuery(2, [caller.Account.Id]))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest,
			(await profiles.ResolveAsync(caller.Principal, new ProfileQuery(SyncProtocol.Version, []))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest,
			(await profiles.ResolveAsync(caller.Principal, new ProfileQuery(SyncProtocol.Version,
				[.. Enumerable.Range(0, SyncProtocol.MaxPageItems + 1).Select(i => $"id-{i}")]))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest,
			(await profiles.ResolveAsync(caller.Principal, new ProfileQuery(SyncProtocol.Version, ["a", "a"]))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest,
			(await profiles.ResolveAsync(caller.Principal, new ProfileQuery(SyncProtocol.Version, ["not an id"]))).Failure!.Code);
	}

	// ---------------------------------------------------------------- helpers

	private static string[] Sorted(params TestMember[] members) =>
		[.. members.Select(m => m.Account.Id).Order(StringComparer.Ordinal)];

	private static LiveEvent LiveTo(MembershipTestContext context, TestMember member)
	{
		SentEvent sent = Assert.Single(context.Hub.Sent, s => s.Audience.Single() == $"sync-device:{member.Device.Id}");
		return JsonSerializer.Deserialize<LiveEvent>(Assert.IsType<string>(sent.Payload), SyncJson)!;
	}

	private static Task<int> ChatChangesAsync(AppDbContext db, string chatId) =>
		db.SyncChatChanges.AsNoTracking().CountAsync(c => c.ChatId == chatId && c.Kind == SyncChangeKind.Chat);

	private static async Task<SyncBoundary> BoundaryAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, SyncHandshakeResponse handshake, int legacyChatId)
	{
		List<SyncBoundary> all = [];
		string? cursor = handshake.BoundaryCursor;
		while (cursor is not null)
		{
			SyncResult<SyncBoundaryPage> page = await context.SyncSessions(db).GetBoundaryPageAsync(
				member.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, handshake.SyncSessionId, cursor, 25));
			Assert.Null(page.Failure);
			all.AddRange(page.Value!.Boundaries);
			cursor = page.Value.NextCursor;
		}

		return Assert.Single(all, b => b.Scope!.ChatId == legacyChatId.ToString());
	}

	private static async Task<MessageDelivery> HistoryDeliveryAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, int legacyChatId, Accepted sent, string connectionId)
	{
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, member, connectionId);
		SyncBoundary boundary = await BoundaryAsync(context, db, member, handshake, legacyChatId);
		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(member.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(page.Failure);
		return Assert.Single(page.Value!.Changes,
			c => c.Kind == ChangeKind.Message && c.Message!.Message.MessageId == sent.Message.MessageId).Message!;
	}

	private static async Task<MessageDelivery> DeltaDeliveryAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, int legacyChatId, Accepted sent, string connectionId)
	{
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, member, connectionId);
		SyncBoundary boundary = await BoundaryAsync(context, db, member, handshake, legacyChatId);
		SyncResult<SyncPage> page = await context.SyncPages(db).ReadDeltaAsync(member.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 100));
		Assert.Null(page.Failure);
		return Assert.Single(page.Value!.Changes,
			c => c.Kind == ChangeKind.Message && c.Message!.Message.MessageId == sent.Message.MessageId).Message!;
	}

	private static async Task<ChatSnapshot> CatalogSnapshotAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, int legacyChatId, string connectionId)
	{
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, member, connectionId);
		SyncResult<SyncPage> page = await context.SyncPages(db).ReadCatalogAsync(member.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.CatalogBoundary, null, 100));
		Assert.Null(page.Failure);
		return Assert.Single(page.Value!.Changes,
			c => c.Kind == ChangeKind.Chat && c.Chat!.ChatId == legacyChatId.ToString()).Chat!;
	}

	/// <summary>Two accepted contacts and the projected personal chat between them.</summary>
	private static async Task<(TestMember A, TestMember B, ChatEntity Chat)> PersonalChatAsync(MembershipTestContext context, AppDbContext db)
	{
		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);

		ChatEntity chat = await MembershipTestContext.CreateLegacyChatAsync(db, null, a.LegacyUserId, b.LegacyUserId);
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, [a.LegacyUserId, b.LegacyUserId]);
			await tx.CommitAsync();
		}

		return (a, b, chat);
	}
}
