using System.Text.Json;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Database.Sequencing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Services.Contacts.Interface;
using Services.Contacts.Models;
using Services.Contacts.Service;
using Services.Delivery;
using Services.Delivery.Models;
using Services.Membership.Models;
using Services.Messaging.Models;
using Services.Sessions.Service;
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
		Assert.False(toAuthor.Change.Message.RecipientSetOmitted);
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

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task SharedPeriod_SplitsAtAnOlderMessage_ButNotAtAnUnusedSequence(bool olderMessage)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "first in the period");
		if (olderMessage)
		{
			MembershipTestContext behind = new(fixture, context.Clock.GetUtcNow().AddMinutes(-1));
			await SendAsync(behind, db, group.Founder, group.Chat.Id, "before the period");
		}
		else
		{
			await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync();
			await SyncSequenceAllocator.AllocateMessageAndChangeSequenceAsync(db, first.Message.ChatId);
			await tx.CommitAsync();
		}

		context.Clock.Advance(TimeSpan.FromHours(24));
		Accepted last = await SendAsync(context, db, group.Founder, group.Chat.Id, "last in the period");
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.Last24Hours, 0))).IsSuccess);

		var grants = await db.SyncMembershipHistoryGrants.AsNoTracking()
			.Where(g => g.Membership.ChatId == first.Message.ChatId && g.Membership.AccountId == group.Outsider.Account.Id
				&& g.ThroughMessageSequence != null)
			.OrderBy(g => g.FromMessageSequence)
			.Select(g => new { g.FromMessageSequence, g.ThroughMessageSequence })
			.ToListAsync();
		long from = long.Parse(first.Message.MessageSequence);
		long through = long.Parse(last.Message.MessageSequence);
		(long, long)[] expected = olderMessage ? [(from, from), (through, through)] : [(from, through)];
		Assert.Equal(expected, grants.Select(g => (g.FromMessageSequence, g.ThroughMessageSequence!.Value)));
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
	public async Task ASupersededContext_StaysARecipientOfItsOldMessages_WithItsStates_AndOfNothingLater()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted reported = await SendAsync(context, db, group.Founder, group.Chat.Id, "reported before the fresh start");
		Accepted unreported = await SendAsync(context, db, group.Founder, group.Chat.Id, "never reported");

		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == reported.Message.ChatId && m.AccountId == group.Third.Account.Id && m.State == SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(group.Third.Principal, new ReceiptRequest(
			SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(group.Third.Account.Id, group.Third.Device.Id, group.Third.Instance.Id), "rcpt-superseded"),
			new MembershipScope(stint.ChatId, stint.Id, stint.RightsVersion.ToString()),
			reported.Message.MessageId, ReceiptKind.Received, null))).IsSuccess);

		// The third member starts over (plan/06) and its fresh context is in no chat: the old context keeps
		// its stint and its reported row.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		await new SyncAccountProvisioningService().StartNewAccountContextAsync(
			db, await fixture.BootstrapAsync(group.Third.LegacyUserId), $"fresh-{Guid.NewGuid():N}", context.Clock.GetUtcNow().UtcDateTime);
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Accepted later = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the fresh start");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Founder, "conn-superseded-history");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Founder, handshake, group.Chat.Id);
		SyncResult<SyncPage> history = await context.SyncPages(db).ReadHistoryAsync(group.Founder.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(history.Failure);
		Dictionary<string, IReadOnlyList<string>> sets = history.Value!.Changes
			.Where(c => c.Kind == ChangeKind.Message)
			.ToDictionary(c => c.Message!.Message.MessageId, c => c.Message!.RecipientAccountContextIds!);
		Assert.Equal(Sorted(group.Second, group.Third), sets[reported.Message.MessageId]);
		Assert.Equal(Sorted(group.Second, group.Third), sets[unreported.Message.MessageId]);
		Assert.Equal(Sorted(group.Second), sets[later.Message.MessageId]);
		Assert.Single(history.Value.Changes, c => c.Kind == ChangeKind.RecipientState
			&& c.RecipientState!.MessageId == reported.Message.MessageId
			&& c.RecipientState.RecipientAccountContextId == group.Third.Account.Id);

		MessageDelivery fromDelta = await DeltaDeliveryAsync(context, db, group.Founder, group.Chat.Id, reported, "conn-superseded-delta");
		Assert.Equal(Sorted(group.Second, group.Third), fromDelta.RecipientAccountContextIds);

		SyncHandshakeResponse again = await HandshakeAsync(context, db, group.Founder, "conn-superseded-journal");
		SyncBoundary chat = await BoundaryAsync(context, db, group.Founder, again, group.Chat.Id);
		SyncResult<SyncPage> delta = await context.SyncPages(db).ReadDeltaAsync(group.Founder.Principal,
			new SyncPageRequest(SyncProtocol.Version, again.SyncSessionId, chat, null, 100));
		Assert.Null(delta.Failure);
		Assert.Single(delta.Value!.Changes,
			c => c.Kind == ChangeKind.RecipientState && c.RecipientState!.RecipientAccountContextId == group.Third.Account.Id);
	}

	[Fact]
	public async Task AFreshStart_KeepsTheRecipientOfAMessageAcceptedBeforeIt_WithALaterTimestamp()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		DateTime ended = context.Clock.GetUtcNow().UtcDateTime;
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "before the fresh start");

		await new SyncAccountProvisioningService().StartNewAccountContextAsync(
			db, await fixture.BootstrapAsync(group.Third.LegacyUserId), $"fresh-{Guid.NewGuid():N}", ended);

		MessageDelivery delivery = await HistoryDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-before-start");
		Assert.Equal(Sorted(group.Second, group.Third), delivery.RecipientAccountContextIds);
	}

	[Fact]
	public async Task AFreshStart_KeepsARemovedRecipient_WhenTheMessageHasALaterTimestamp()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		DateTime ended = context.Clock.GetUtcNow().UtcDateTime;
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "before removal");
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		await new SyncAccountProvisioningService().StartNewAccountContextAsync(
			db, await fixture.BootstrapAsync(group.Third.LegacyUserId), $"fresh-{Guid.NewGuid():N}", ended);

		MessageDelivery delivery = await HistoryDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-before-removal");
		Assert.Equal(Sorted(group.Second, group.Third), delivery.RecipientAccountContextIds);
	}

	[Fact]
	public async Task AFreshStart_ExcludesTheOldContextFromAMessageAcceptedAfterIt_WithAnEarlierTimestamp()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		DateTime ended = context.Clock.GetUtcNow().UtcDateTime.AddMinutes(1);
		await new SyncAccountProvisioningService().StartNewAccountContextAsync(
			db, await fixture.BootstrapAsync(group.Third.LegacyUserId), $"fresh-{Guid.NewGuid():N}", ended);

		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the fresh start");

		MessageDelivery delivery = await HistoryDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-after-start");
		Assert.Equal(Sorted(group.Second), delivery.RecipientAccountContextIds);
	}

	[Fact]
	public async Task AFreshContextsState_NamesTheSupersededContext_OnlyToTheAuthor_AndReplacesItInTheSetAndStates()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "before the fresh start");

		string chatId = sent.Message.ChatId;
		foreach (TestMember reader in new[] { group.Second, group.Third })
		{
			SyncMembershipEntity stint = await SyncReceiptTests.StintAsync(db, chatId, reader.Account.Id, SyncMembershipState.Active);
			ReceiptRequest receipt = SyncReceiptTests.Receipt(reader, stint, sent.Message.MessageId, ReceiptKind.Received);
			Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(reader.Principal, receipt)).IsSuccess);
		}

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		SyncAccountEntity fresh = await new SyncAccountProvisioningService().StartNewAccountContextAsync(
			db, await fixture.BootstrapAsync(group.Third.LegacyUserId), $"fresh-{Guid.NewGuid():N}", context.Clock.GetUtcNow().UtcDateTime);

		// No writer re-admits a fresh context to a chat its earlier context was in yet (ChatMembershipService
		// refuses it), so its stint and its report about the old message are seeded directly.
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		SyncMembershipEntity freshStint = new(Guid.NewGuid().ToString("D"), chatId, fresh.Id, SyncMembershipState.Active, 1, now);
		db.SyncMemberships.Add(freshStint);
		db.SyncMessageRecipientStates.Add(new SyncMessageRecipientStateEntity(sent.Message.MessageId, chatId, freshStint.Id, fresh.Id, 1)
		{
			ReceivedAtUtc = now,
		});
		await db.SaveChangesAsync();

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Founder, "conn-fresh-author");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Founder, handshake, group.Chat.Id);
		SyncResult<SyncPage> history = await context.SyncPages(db).ReadHistoryAsync(group.Founder.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(history.Failure);
		MessageRecipientState fromHistory = Assert.Single(history.Value!.Changes, c => c.Kind == ChangeKind.RecipientState
			&& c.RecipientState!.MessageId == sent.Message.MessageId
			&& c.RecipientState.RecipientAccountContextId == fresh.Id).RecipientState!;
		Assert.Equal([group.Third.Account.Id], fromHistory.SupersededAccountContextIds);
		Assert.Equal(Sorted(group.Second).Append(fresh.Id).Order(StringComparer.Ordinal), Assert.Single(history.Value.Changes,
			c => c.Kind == ChangeKind.Message && c.Message!.Message.MessageId == sent.Message.MessageId).Message!.RecipientAccountContextIds!);
		Assert.DoesNotContain(history.Value.Changes,
			c => c.Kind == ChangeKind.RecipientState && c.RecipientState!.RecipientAccountContextId == group.Third.Account.Id);
		Assert.Null(Assert.Single(history.Value.Changes, c => c.Kind == ChangeKind.RecipientState
			&& c.RecipientState!.RecipientAccountContextId == group.Second.Account.Id).RecipientState!.SupersededAccountContextIds);

		SyncHandshakeResponse other = await HandshakeAsync(context, db, group.Second, "conn-fresh-other");
		SyncBoundary otherBoundary = await BoundaryAsync(context, db, group.Second, other, group.Chat.Id);
		SyncResult<SyncPage> otherHistory = await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal,
			new SyncPageRequest(SyncProtocol.Version, other.SyncSessionId, otherBoundary, null, 50));
		Assert.Null(otherHistory.Failure);
		Assert.Contains(otherHistory.Value!.Changes, c => c.Kind == ChangeKind.RecipientState
			&& c.RecipientState!.RecipientAccountContextId == fresh.Id);
		Assert.All(otherHistory.Value.Changes.Where(c => c.Kind == ChangeKind.RecipientState),
			c => Assert.Null(c.RecipientState!.SupersededAccountContextIds));
	}

	[Fact]
	public async Task FreezeSnapshot_KeepsASupersededContext_AsARecipientOfItsOldMessages()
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
		Assert.Equal(Sorted(group.Founder, group.Third), snapshotRecipients.Order(StringComparer.Ordinal));

		MessageDelivery archived = await HistoryDeliveryAsync(context, db, group.Second, group.Chat.Id, sent, "conn-frozen-superseded");
		Assert.Equal(Sorted(group.Founder, group.Third), archived.RecipientAccountContextIds);
	}

	[Fact]
	public async Task LiveAuthorsDelivery_LeavesOutARecipientSetBeyondTheHubLimit_WhichTheRecipientsReadAnswers_AfterTheHandshake()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember author = await context.CreateMemberAsync(db);
		TestMember reader = await context.CreateMemberAsync(db);

		// Enough people that their ids alone exceed the hub limit; none needs a device.
		List<UserEntity> users = [.. Enumerable.Range(0, 900).Select(_ =>
			new UserEntity($"Test {Guid.NewGuid():N}", MembershipTestContext.NewPhone()))];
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

		// The author's session is fixed before the message exists, as for every message it sends live.
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, author, "conn-large-session");
		SyncBoundary boundary = await BoundaryAsync(context, db, author, handshake, chat.Id);
		Accepted sent = await SendAsync(context, db, author, chat.Id, "to everyone");

		SyncOutboxEntity outbox = await db.SyncOutbox.AsNoTracking()
			.SingleAsync(o => o.MessageId == sent.Message.MessageId && o.ChangeKind == SyncChangeKind.Message);
		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(new DeliveryTask(
			SyncProtocol.Version, outbox.Id, sent.Message.ChatId, sent.Message.MessageId, sent.Message.ChangeSequence,
			DeliveryEventId.ForChatChange(sent.Message.ChatId, long.Parse(sent.Message.ChangeSequence))));
		Assert.False(outcome.IsUnprocessable);

		SentEvent toAuthor = Assert.Single(context.Hub.Sent, s => s.Audience.Single() == $"session:{author.Session.Id}");
		Assert.True(System.Text.Encoding.UTF8.GetByteCount(Assert.IsType<string>(toAuthor.Payload)) < SyncProtocol.MaxHubMessageBytes);
		LiveEvent live = LiveTo(context, author);
		Assert.Equal(sent.Message.MessageId, live.Change.Message!.Message.MessageId);
		Assert.Null(live.Change.Message.RecipientAccountContextIds);
		Assert.True(live.Change.Message.RecipientSetOmitted);

		// The session's own delta ends at its fixed boundary, below the message.
		Assert.True(long.Parse(sent.Message.ChangeSequence) > long.Parse(boundary.Through.Sequence));

		string[] everyoneButTheAuthor = [.. accounts.Select(a => a.Id).Append(reader.Account.Id).Order(StringComparer.Ordinal)];
		SyncResult<MessageRecipientSet> read = await context.SyncRecipientSets(db).ReadAsync(author.Principal,
			new RecipientSetQuery(SyncProtocol.Version, live.Change.Message.Scope, sent.Message.MessageId));
		Assert.Null(read.Failure);
		Assert.Equal(sent.Message.MessageId, read.Value!.MessageId);
		Assert.Equal(everyoneButTheAuthor, read.Value.RecipientAccountContextIds);
		Assert.True(JsonSerializer.SerializeToUtf8Bytes(read.Value, SyncJson).Length <= SyncProtocol.MaxPageBytes);
	}

	[Fact]
	public async Task RecipientsRead_OfTheAuthorsFrozenArchive_ComesFromItsFreezeSnapshot()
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

		SyncMembershipEntity frozen = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Second.Account.Id);
		SyncResult<MessageRecipientSet> read = await context.SyncRecipientSets(db).ReadAsync(group.Second.Principal,
			new RecipientSetQuery(SyncProtocol.Version, new MembershipScope(frozen.ChatId, frozen.Id, frozen.RightsVersion.ToString()), sent.Message.MessageId));
		Assert.Null(read.Failure);
		Assert.Equal(Sorted(group.Founder, group.Third), read.Value!.RecipientAccountContextIds);
	}

	[Fact]
	public async Task RecipientsRead_AnswersOnlyTheCallersOwnMessage_UnderItsOwnCurrentStint()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted mine = await SendAsync(context, db, group.Founder, group.Chat.Id, "mine");
		Accepted theirs = await SendAsync(context, db, group.Second, group.Chat.Id, "theirs");

		SyncMembershipEntity founderStint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == mine.Message.ChatId && m.AccountId == group.Founder.Account.Id);
		SyncMembershipEntity secondStint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == mine.Message.ChatId && m.AccountId == group.Second.Account.Id);
		MembershipScope scope = new(founderStint.ChatId, founderStint.Id, founderStint.RightsVersion.ToString());
		var reads = context.SyncRecipientSets(db);

		SyncResult<MessageRecipientSet> answer = await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(SyncProtocol.Version, scope, mine.Message.MessageId));
		Assert.Null(answer.Failure);
		Assert.Equal(Sorted(group.Second, group.Third), answer.Value!.RecipientAccountContextIds);

		Assert.Equal(SyncErrorCode.InvalidRequest, (await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(SyncProtocol.Version, scope, theirs.Message.MessageId))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest, (await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(SyncProtocol.Version, scope, Guid.NewGuid().ToString("D")))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest, (await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(SyncProtocol.Version,
				new MembershipScope(secondStint.ChatId, secondStint.Id, secondStint.RightsVersion.ToString()), mine.Message.MessageId))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest, (await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(SyncProtocol.Version, scope with { ChatId = "not a chat" }, mine.Message.MessageId))).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest, (await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(SyncProtocol.Version, null!, mine.Message.MessageId))).Failure!.Code);
		Assert.Equal(SyncErrorCode.UnsupportedVersion, (await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(2, scope, mine.Message.MessageId))).Failure!.Code);
		Assert.Equal(SyncErrorCode.RightsChanged, (await reads.ReadAsync(group.Founder.Principal,
			new RecipientSetQuery(SyncProtocol.Version, scope with { RightsVersion = (founderStint.RightsVersion + 1).ToString() }, mine.Message.MessageId))).Failure!.Code);
	}

	// ---------------------------------------------------------------- send right

	[Fact]
	public async Task SendRight_FollowsAPersonalBlock_WithOneJournalChangePerFlip_InTheChatAndBothCatalogs()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember a, TestMember b, ChatEntity chat) = await context.PersonalChatAsync(db);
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
		(TestMember a, TestMember b, ChatEntity chat) = await context.PersonalChatAsync(db);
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
	public async Task SendRight_ReturnsWithOneJournalChange_WhenBothSidesUnblockConcurrently()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember a, TestMember b, ChatEntity chat) = await context.PersonalChatAsync(db);
		string chatId = chat.Id.ToString();

		Assert.True((await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId)).IsSuccess);
		Assert.True((await context.PersonalRelations(db).BlockAsync(b.Principal, a.LegacyUserId)).IsSuccess);
		int chatChanges = await ChatChangesAsync(db, chatId);

		// Holding the pair's lock queues both unblocks at it; once released they run against each other.
		await using AppDbContext holder = context.CreateContext();
		await using (IDbContextTransaction held = await holder.Database.BeginTransactionAsync())
		{
			await PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync(
				holder, MembershipTestContext.Relations(holder), a.LegacyUserId, b.LegacyUserId, default);

			await using AppDbContext dbA = context.CreateContext();
			await using AppDbContext dbB = context.CreateContext();
			Task<Result<PersonalRelationChange>> unblockA =
				new MembershipTestContext(fixture).PersonalRelations(dbA).UnblockAsync(a.Principal, b.LegacyUserId);
			Task<Result<PersonalRelationChange>> unblockB =
				new MembershipTestContext(fixture).PersonalRelations(dbB).UnblockAsync(b.Principal, a.LegacyUserId);

			using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
			while (await AdvisoryWaitersAsync(holder) < 2)
			{
				Assert.False(unblockA.IsCompleted || unblockB.IsCompleted, "An unblock did not wait for the pair's lock.");
				await Task.Delay(10, timeout.Token);
			}

			await held.CommitAsync();
			Assert.True((await unblockA).IsSuccess);
			Assert.True((await unblockB).IsSuccess);
		}

		Assert.True((await CatalogSnapshotAsync(context, db, a, chat.Id, "conn-concurrent-a")).CanSendNewMessages);
		Assert.True((await CatalogSnapshotAsync(context, db, b, chat.Id, "conn-concurrent-b")).CanSendNewMessages);
		Assert.Equal(chatChanges + 1, await ChatChangesAsync(db, chatId));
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

	// ---------------------------------------------------------------- author right

	[Fact]
	public async Task AuthorRight_IsTrueOnlyForTheAuthor_FromEveryDevice_OnHistoryDeltaAndLive()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember secondDevice = await context.AddDeviceAsync(db, group.Founder);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "mine to revise later");

		Assert.True(AuthorRight(await HistoryDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-right-1")));
		Assert.True(AuthorRight(await DeltaDeliveryAsync(context, db, group.Founder, group.Chat.Id, sent, "conn-right-2")));
		Assert.True(AuthorRight(await HistoryDeliveryAsync(context, db, secondDevice, group.Chat.Id, sent, "conn-right-3")));
		Assert.False(AuthorRight(await HistoryDeliveryAsync(context, db, group.Second, group.Chat.Id, sent, "conn-right-4")));
		Assert.False(AuthorRight(await DeltaDeliveryAsync(context, db, group.Second, group.Chat.Id, sent, "conn-right-5")));

		SyncOutboxEntity outbox = await db.SyncOutbox.AsNoTracking()
			.SingleAsync(o => o.MessageId == sent.Message.MessageId && o.ChangeKind == SyncChangeKind.Message);
		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		await context.Delivery(consumer).DeliverAsync(new DeliveryTask(
			SyncProtocol.Version, outbox.Id, sent.Message.ChatId, sent.Message.MessageId, sent.Message.ChangeSequence,
			DeliveryEventId.ForChatChange(sent.Message.ChatId, long.Parse(sent.Message.ChangeSequence))));

		Assert.True(AuthorRight(LiveTo(context, group.Founder).Change.Message!));
		Assert.True(AuthorRight(LiveTo(context, secondDevice).Change.Message!));
		Assert.False(AuthorRight(LiveTo(context, group.Second).Change.Message!));
	}

	[Fact]
	public async Task AuthorRight_InAFrozenArchive_CoversTheOwnMessagesOnly()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted own = await SendAsync(context, db, group.Second, group.Chat.Id, "mine");
		Accepted foreign = await SendAsync(context, db, group.Founder, group.Chat.Id, "not mine");

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		Assert.True(AuthorRight(await HistoryDeliveryAsync(context, db, group.Second, group.Chat.Id, own, "conn-archive-own")));
		Assert.False(AuthorRight(await HistoryDeliveryAsync(context, db, group.Second, group.Chat.Id, foreign, "conn-archive-foreign")));
	}

	// ---------------------------------------------------------------- helpers

	/// <summary>Read from the wire form, which is what a device sees; an absent property fails the test.</summary>
	private static bool AuthorRight(MessageDelivery delivery) =>
		JsonSerializer.SerializeToElement(delivery, SyncJson).GetProperty("canAuthorRevise").GetBoolean();

	private static string[] Sorted(params TestMember[] members) =>
		[.. members.Select(m => m.Account.Id).Order(StringComparer.Ordinal)];

	/// <summary>The member's one live copy of the delivered message.</summary>
	private static LiveEvent LiveTo(MembershipTestContext context, TestMember member) =>
		Assert.Single(
			context.Hub.Sent
				.Where(s => s.Audience.Single() == $"session:{member.Session.Id}")
				.Select(s => JsonSerializer.Deserialize<LiveEvent>(Assert.IsType<string>(s.Payload), SyncJson)!),
			e => e.Change.Kind == ChangeKind.Message);

	internal static Task<int> AdvisoryWaitersAsync(AppDbContext db) =>
		db.Database.SqlQuery<int>($"""
			SELECT count(*)::int AS "Value" FROM pg_locks
			WHERE locktype = 'advisory' AND NOT granted
				AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
			""").SingleAsync();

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
}
