using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Authorship.Models;
using Services.Crypto;
using Services.Health;
using Services.Health.Service;
using Services.Membership.Models;
using Services.Messaging.Models;
using Services.Sessions;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Models;
using Services.Utilities;
using Xunit;

namespace MembershipTests;

/// <summary>
/// plan/13-history-api.md against a real PostgreSQL and the real services: the handshake fixes the
/// catalog boundary, the priority set and the whole boundary set durably; the HTTP pages answer
/// permitted chats, messages, keys, statuses and metadata inside those fixed bounds; cursors are
/// idempotent and non-skipping while messages keep arriving; a frozen archive answers from its own
/// snapshot; a rights change, a foreign cursor and a pruned journal are refused with the contract's own
/// codes; and the position exchanges are what make a session ready and complete an initial restoration.
///
/// Nothing here is a stand-in: the services under test are composed exactly as
/// <see cref="Services.Extensions.ServiceCollectionExtension"/> composes them, over the real access
/// authority, the real author-key registry, the real key module and the real trust checker.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SyncHistoryApiTests(DatabaseFixture fixture)
{
	/// <summary>One accepted v1 message plus what a test needs to check what was answered about it.</summary>
	internal sealed record Accepted(AcceptedMessage Message, MessageBinding Binding, byte[] Spki, string Plaintext);

	internal static SessionContext SessionOf(TestMember member) =>
		new(new DeviceContext(member.Account.Id, member.Device.Id, member.Instance.Id),
			member.Session.Id,
			member.Device.TrustVersion.ToString());

	/// <summary>Accepts a real signed package exactly as the hub's v1 send does.</summary>
	internal static async Task<Accepted> SendAsync(
		MembershipTestContext context, AppDbContext db, TestMember sender, int legacyChatId, string text)
	{
		using TestAuthorKey key = new();
		AuthorKeyReference reference = new(sender.Account.Id, legacyChatId.ToString(), $"authkey-{Guid.NewGuid():N}", "1");

		Result<AuthorKeyRegistration> registered = await context.AuthorKeys(db).RegisterAsync(sender.Principal, reference, key.Spki);
		Assert.True(registered.IsSuccess);

		string chatId = legacyChatId.ToString();
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking()
			.SingleAsync(m => m.ChatId == chatId && m.AccountId == sender.Account.Id && m.State == SyncMembershipState.Active);

		MessageBinding binding = new(
			SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(sender.Account.Id, sender.Device.Id, sender.Instance.Id), $"op-{Guid.NewGuid():N}"),
			chatId, reference, OperationKind.SendText);
		(string signedPackage, byte[] messageKey) = key.Build(binding, text);

		Result<AcceptanceOutcome> result = await context.Acceptance(db).AcceptAsync(
			sender.Principal,
			new SendMessageRequest(
				SyncProtocol.Version,
				new MembershipScope(chatId, stint.Id, stint.RightsVersion.ToString()),
				signedPackage,
				Base64Url.Encode(messageKey)));

		Assert.True(result.IsSuccess);
		AcceptedOperation accepted = Assert.IsType<AcceptedOperation>(result.Data.Result);
		return new Accepted(accepted.Result, binding, key.Spki, text);
	}

	internal static async Task<SyncHandshakeResponse> HandshakeAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, string connectionId)
	{
		SyncResult<SyncHandshakeResponse> result = await context.SyncSessions(db).HandshakeAsync(
			member.Principal, connectionId, new SyncHandshakeRequest(SyncProtocol.Version, SessionOf(member)));

		Assert.Null(result.Failure);
		return result.Value!;
	}

	/// <summary>Every fixed boundary of a session, walked through the real boundary pages.</summary>
	internal static async Task<List<SyncBoundary>> AllBoundariesAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, SyncHandshakeResponse handshake, int limit = 25)
	{
		List<SyncBoundary> all = [];
		string? cursor = handshake.BoundaryCursor;
		while (cursor is not null)
		{
			SyncResult<SyncBoundaryPage> page = await context.SyncSessions(db).GetBoundaryPageAsync(
				member.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, handshake.SyncSessionId, cursor, limit));

			Assert.Null(page.Failure);
			all.AddRange(page.Value!.Boundaries);
			Assert.Equal(page.Value.Complete, page.Value.NextCursor is null);
			cursor = page.Value.NextCursor;
		}

		return all;
	}

	// ---------------------------------------------------------------- handshake

	[Fact]
	public async Task Handshake_FixesTheCatalogBoundaryAndTheWholeBoundarySet_InFullMode()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Founder, "conn-1");

		Assert.Equal(SyncProtocol.Version, handshake.ProtocolVersion);
		Assert.Equal(SyncMode.Full, handshake.Mode);
		Assert.Equal("conn-1", handshake.ConnectionId);
		Assert.Null(handshake.CatalogBoundary.Scope);
		Assert.Equal(StreamKind.Catalog, handshake.CatalogBoundary.Through.StreamKind);
		Assert.True(SyncProtocol.IsSequence(handshake.CatalogBoundary.Through.Sequence));
		Assert.NotNull(handshake.BoundaryCursor);
		Assert.Contains(group.Chat.Id.ToString(), handshake.PriorityChatIds);
		Assert.True(handshake.PriorityChatIds.Count <= SyncProtocol.MaxPriorityChats);

		// The fixed set is DURABLE, not a value computed per request: another replica reading the same
		// rows answers the same boundaries.
		await using AppDbContext replica = context.CreateContext();
		SyncSessionEntity session = await replica.SyncSessions.AsNoTracking().SingleAsync(s => s.Id == handshake.SyncSessionId);
		Assert.Equal(group.Founder.Account.Id, session.AccountId);
		Assert.Equal(group.Founder.Instance.Id, session.LocalInstanceId);
		Assert.Equal(session.BoundaryCount, await replica.SyncSessionBoundaries.CountAsync(b => b.SyncSessionId == session.Id));

		List<SyncBoundary> boundaries = await AllBoundariesAsync(context, db, group.Founder, handshake);
		SyncBoundary chat = Assert.Single(boundaries, b => b.Scope!.ChatId == group.Chat.Id.ToString());
		Assert.Equal(StreamKind.Chat, chat.Through.StreamKind);
		Assert.Equal(group.Chat.Id.ToString(), chat.Through.ChatId);
		Assert.Equal(chat.Scope!.MembershipId, chat.Through.MembershipId);
		Assert.Equal(handshake.CatalogBoundary.SnapshotId, chat.SnapshotId);
	}

	[Fact]
	public async Task Handshake_RepeatedOnTheSameConnection_ContinuesTheSessionItAlreadyFixed()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		// Unique per run: this database is durable and shared by the whole test collection, so a count of
		// rows carrying this connection id must be about THIS test.
		string connection = $"conn-retry-{Guid.NewGuid():N}";
		SyncHandshakeResponse first = await HandshakeAsync(context, db, group.Founder, connection);
		SyncHandshakeResponse again = await HandshakeAsync(context, db, group.Founder, connection);

		// A lost answer costs a round trip, never a second boundary set for one connection.
		Assert.Equal(first.SyncSessionId, again.SyncSessionId);
		Assert.Equal(first.CatalogBoundary, again.CatalogBoundary);
		Assert.Equal(first.RightsVersion, again.RightsVersion);

		await using AppDbContext read = context.CreateContext();
		Assert.Equal(1, await read.SyncSessions.CountAsync(s => s.ConnectionId == connection));

		// A different connection is a different sync session: reconnecting repeats the handshake.
		SyncHandshakeResponse reconnected = await HandshakeAsync(context, db, group.Founder, $"{connection}-other");
		Assert.NotEqual(first.SyncSessionId, reconnected.SyncSessionId);
	}

	[Fact]
	public async Task Handshake_RefusesASessionContextThatIsNotTheCallersOwn()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		string connection = $"conn-refused-{Guid.NewGuid():N}";

		SyncResult<SyncHandshakeResponse> foreign = await context.SyncSessions(db).HandshakeAsync(
			group.Founder.Principal, connection, new SyncHandshakeRequest(SyncProtocol.Version, SessionOf(group.Second)));
		Assert.Equal(SyncErrorCode.InvalidRequest, foreign.Failure!.Code);

		SyncResult<SyncHandshakeResponse> wrongVersion = await context.SyncSessions(db).HandshakeAsync(
			group.Founder.Principal, connection, new SyncHandshakeRequest(SyncProtocol.Version + 1, SessionOf(group.Founder)));
		Assert.Equal(SyncErrorCode.UnsupportedVersion, wrongVersion.Failure!.Code);

		// Nothing was fixed for that connection - a refused handshake writes no session at all.
		await using AppDbContext read = context.CreateContext();
		Assert.False(await read.SyncSessions.AnyAsync(s => s.ConnectionId == connection));
	}

	[Fact]
	public async Task PrioritySet_LeadsWithTheNewestIncomingUnread_AndIsFilledWithTheLatestActiveChats()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember owner = await context.CreateMemberAsync(db);
		TestMember partner = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, owner.LegacyUserId, partner.LegacyUserId);

		// Three chats of the same person: the middle one receives the newest unread message.
		List<ChatEntity> chats = [];
		for (int i = 0; i < 3; i++)
		{
			ChatEntity chat = await MembershipTestContext.CreateLegacyChatAsync(db, $"Chat {i}", owner.LegacyUserId, partner.LegacyUserId);
			await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
			{
				await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, [owner.LegacyUserId, partner.LegacyUserId]);
				await tx.CommitAsync();
			}

			chats.Add(chat);
		}

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		await SendAsync(context, db, partner, chats[0].Id, "older incoming");
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		await SendAsync(context, db, partner, chats[1].Id, "newest incoming");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, owner, "conn-priority");

		// "Приоритетът се определя от най-скорошното входящо логически непрочетено съобщение", newest first.
		Assert.Equal(chats[1].Id.ToString(), handshake.PriorityChatIds[0]);
		Assert.Equal(chats[0].Id.ToString(), handshake.PriorityChatIds[1]);

		// "Когато тези чатове са под 10, наборът се допълва с последните активни без повторения."
		Assert.Contains(chats[2].Id.ToString(), handshake.PriorityChatIds);
		Assert.Equal(handshake.PriorityChatIds.Distinct().Count(), handshake.PriorityChatIds.Count);
	}

	[Fact]
	public async Task PrioritySet_IncludesArchiveOnlyChatsAfterActiveChatsWhenThereIsRoom()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		ChatEntity active = await MembershipTestContext.CreateLegacyChatAsync(
			db, "Active", group.Founder.LegacyUserId, group.Second.LegacyUserId, group.Third.LegacyUserId);
		await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(
				active.Id, active.Name, [group.Founder.LegacyUserId, group.Second.LegacyUserId, group.Third.LegacyUserId]);
			await tx.CommitAsync();
		}

		await SendAsync(context, db, group.Founder, group.Chat.Id, "archived message");
		Result<ChatMembershipChange> removed = await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId);
		Assert.True(removed.IsSuccess);

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-priority-archive");

		Assert.Equal([active.Id.ToString(), group.Chat.Id.ToString()], handshake.PriorityChatIds);
	}

	[Fact]
	public async Task PrioritySet_UsesTheNewestUnreadTimeWhenTheClockMovesBackwards_BeforeAndAfterSeen()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember owner, TestMember partner, ChatEntity chat) = await context.PersonalChatAsync(db);
		ChatEntity other = await MembershipTestContext.CreateLegacyChatAsync(db, "Other", owner.LegacyUserId, partner.LegacyUserId);
		await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(other.Id, other.Name, [owner.LegacyUserId, partner.LegacyUserId]);
			await tx.CommitAsync();
		}

		Accepted first = await SendAsync(context, db, partner, chat.Id, "first");
		context.Clock.Advance(TimeSpan.FromMinutes(2));
		await SendAsync(context, db, partner, other.Id, "between the two unread times");
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		await SendAsync(context, db, partner, chat.Id, "newest by time");
		context.Clock.Advance(TimeSpan.FromMinutes(-2));
		await SendAsync(context, db, partner, chat.Id, "last by sequence");
		context.Clock.Advance(TimeSpan.FromMinutes(3));

		SyncHandshakeResponse before = await HandshakeAsync(context, db, owner, "conn-before-seen");
		Assert.Equal(chat.Id.ToString(), before.PriorityChatIds[0]);

		SyncMembershipEntity stint = await SyncReceiptTests.StintAsync(db, first.Message.ChatId, owner.Account.Id, SyncMembershipState.Active);
		ReceiptRequest request = SyncReceiptTests.Receipt(owner, stint, first.Message.MessageId, ReceiptKind.Seen,
			observation: new SeenObservation(Services.Sessions.RfcTimestamp.Format(context.Clock.GetUtcNow().UtcDateTime), true, null, null));
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(owner.Principal, request)).IsSuccess);

		SyncHandshakeResponse after = await HandshakeAsync(context, db, owner, "conn-after-seen");
		Assert.Equal(chat.Id.ToString(), after.PriorityChatIds[0]);
	}

	// ---------------------------------------------------------------- boundary pages

	[Fact]
	public async Task BoundaryPage_IsBounded_AndARetriedCursorAnswersTheSamePageAndContinuation()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember owner = await context.CreateMemberAsync(db);
		TestMember partner = await context.CreateMemberAsync(db);

		for (int i = 0; i < 3; i++)
		{
			ChatEntity chat = await MembershipTestContext.CreateLegacyChatAsync(db, $"B{i}", owner.LegacyUserId, partner.LegacyUserId);
			await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync();
			await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, [owner.LegacyUserId, partner.LegacyUserId]);
			await tx.CommitAsync();
		}

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, owner, "conn-boundary");

		SyncResult<SyncBoundaryPage> first = await context.SyncSessions(db).GetBoundaryPageAsync(
			owner.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.BoundaryCursor!, 2));
		Assert.Null(first.Failure);
		Assert.Equal(2, first.Value!.Boundaries.Count);
		Assert.False(first.Value.Complete);
		Assert.NotNull(first.Value.NextCursor);

		// The retry: same items, same continuation, nothing advanced.
		SyncResult<SyncBoundaryPage> retried = await context.SyncSessions(db).GetBoundaryPageAsync(
			owner.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.BoundaryCursor!, 2));
		Assert.Null(retried.Failure);
		Assert.Equal(first.Value.Boundaries, retried.Value!.Boundaries);
		Assert.Equal(first.Value.NextCursor, retried.Value.NextCursor);

		SyncResult<SyncBoundaryPage> second = await context.SyncSessions(db).GetBoundaryPageAsync(
			owner.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, handshake.SyncSessionId, first.Value.NextCursor!, 2));
		Assert.Null(second.Failure);
		Assert.True(second.Value!.Complete);
		Assert.Null(second.Value.NextCursor);
		Assert.Equal(3, first.Value.Boundaries.Count + second.Value.Boundaries.Count);

		// A limit outside 1..25 is a malformed request, not something to clamp silently.
		SyncResult<SyncBoundaryPage> bad = await context.SyncSessions(db).GetBoundaryPageAsync(
			owner.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.BoundaryCursor!, 26));
		Assert.Equal(SyncErrorCode.InvalidRequest, bad.Failure!.Code);
	}

	// ---------------------------------------------------------------- history pages

	[Fact]
	public async Task UnreadProvenance_OldWriterAfterNewWriter_InvalidatesMarkerUntilNewWrite()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "counted");
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Second.Account.Id && m.State == SyncMembershipState.Active);
		SyncUnreadStateEntity before = await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id);
		SyncScopeContext scope = new(sent.Message.ChatId, stint.Id, stint.RightsVersion, long.MaxValue, false, stint.Id);
		Assert.Equal(before.Version, before.AccountedThroughUnreadVersion);
		Assert.NotNull((await context.Projection(db).UnreadAsync(scope, default)).AccountedThroughSequence);

		// Exactly the columns a replica predating the migration writes: it cannot clear new properties.
		await using (AppDbContext oldWriter = context.CreateContext())
		{
			await oldWriter.SyncUnreadStates.Where(u => u.MembershipId == stint.Id).ExecuteUpdateAsync(set => set
				.SetProperty(u => u.Count, u => u.Count + 1)
				.SetProperty(u => u.Version, u => u.Version + 1));
		}
		UnreadState stale = await context.Projection(db).UnreadAsync(scope, default);
		Assert.Equal((before.Count + 1).ToString(), stale.Count);
		Assert.Null(stale.AccountedThroughSequence);
		SyncUnreadStateEntity old = await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id);
		Assert.Equal(before.AccountedThroughChangeSequence, old.AccountedThroughChangeSequence);
		Assert.NotEqual(old.Version, old.AccountedThroughUnreadVersion);

		await using AppDbContext newWriter = context.CreateContext();
		await SendAsync(context, newWriter, group.Founder, group.Chat.Id, "new writer resumes");
		SyncUnreadStateEntity restored = await newWriter.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id);
		Assert.Equal(restored.Version, restored.AccountedThroughUnreadVersion);
		Assert.NotNull((await context.Projection(newWriter).UnreadAsync(scope, default)).AccountedThroughSequence);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task HistoryPage_MissingOrCorruptMessageKey_StillDeliversOwnUnreadExclusion(bool corrupt)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "retained on an older local copy");
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Second.Account.Id && m.State == SyncMembershipState.Active);
		ReceiptRequest request = new(SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(group.Second.Account.Id, group.Second.Device.Id, group.Second.Instance.Id), "seen-before-key-loss"),
			new MembershipScope(stint.ChatId, stint.Id, stint.RightsVersion.ToString()), sent.Message.MessageId,
			ReceiptKind.Seen, new SeenObservation(Services.Sessions.RfcTimestamp.Format(context.Clock.GetUtcNow().UtcDateTime), true, null, null));
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(group.Second.Principal, request)).IsSuccess);
		SyncMessageRecipientStateEntity expected = await db.SyncMessageRecipientStates.AsNoTracking().SingleAsync(r =>
			r.MessageId == sent.Message.MessageId && r.MembershipId == stint.Id);

		if (corrupt)
		{
			// Establish the secret while the key still opens, even on an otherwise empty database.
			await MasterSecretCheckTests.CheckOf(context.MasterSecrets).EstablishAsync(db);
			SyncMessageKeyEntity key = await db.SyncMessageKeys.SingleAsync(k => k.MessageId == sent.Message.MessageId);
			byte[] tag = key.Tag.ToArray();
			tag[0] ^= 0x80;
			key.Tag = tag;
			await db.SaveChangesAsync();
		}
		else
		{
			await db.SyncMessageKeys.Where(k => k.MessageId == sent.Message.MessageId).ExecuteDeleteAsync();
		}
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "history-without-crypto");
		SyncBoundary boundary = Assert.Single(await AllBoundariesAsync(context, db, group.Second, handshake),
			b => b.Scope!.ChatId == sent.Message.ChatId);
		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(page.Failure);
		Assert.True(page.Value!.Complete);
		Assert.DoesNotContain(page.Value.Changes, c => c.Kind == ChangeKind.Message);
		MessageRecipientState own = Assert.Single(page.Value.Changes.Where(c => c.Kind == ChangeKind.RecipientState)
			.Select(c => c.RecipientState!), r => r.RecipientAccountContextId == group.Second.Account.Id);
		Assert.NotNull(own.ScopeSeen);
		Assert.True(own.ScopeSeen.Seen);
		Assert.Equal(expected.SeenScopeSequence!.Value.ToString(), own.ScopeSeen.CommittedSequence);
		Assert.Equal(expected.Version.ToString(), own.ScopeSeen.Version);
		Assert.False(own.ScopeSeen.NeverCounted);
	}

	[Fact]
	public async Task NewIncomingHistory_StatesOwnUnseenVersionZero_WithoutInventingSenderRecipient()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "unseen");
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Second.Account.Id && m.State == SyncMembershipState.Active);
		SyncScopeContext scope = new(sent.Message.ChatId, stint.Id, stint.RightsVersion, long.MaxValue, false, stint.Id);
		MessageRecipientState? own = await context.Projection(db).RecipientStateAsync(scope,
			sent.Message.MessageId, group.Second.Account.Id, default);
		Assert.NotNull(own?.ScopeSeen);
		Assert.False(own.ScopeSeen.Seen);
		Assert.Equal("0", own.ScopeSeen.Version);
		Assert.Null(own.ScopeSeen.CommittedSequence);
		Assert.Null(await context.Projection(db).RecipientStateAsync(scope, sent.Message.MessageId, group.Founder.Account.Id, default));
	}

	/// <summary>
	/// Part 4d: the same per-recipient own-stint proof live delivery carries (see
	/// <c>OutboxDeliveryTests.Delivery_CarriesTheRecipientsOwnStintProof_AndNeverTheSendersOwn</c>) also
	/// travels on BOTH HTTP surfaces, so a device that was offline when the message arrived can decide a
	/// reading of it without waiting for some later status page. The delta surface resolves it without
	/// any extra journal entry - it rides on the message change that already exists.
	/// </summary>
	[Fact]
	public async Task MessageDelivery_CarriesTheOwnStintProof_OnHistoryAndOnDelta()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "unread on arrival");
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(m =>
			m.ChatId == sent.Message.ChatId && m.AccountId == group.Second.Account.Id && m.State == SyncMembershipState.Active);

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-own-proof");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == sent.Message.ChatId);

		SyncResult<SyncPage> history = await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(history.Failure);
		MessageDelivery fromHistory = Assert.Single(history.Value!.Changes, c => c.Kind == ChangeKind.Message).Message!;
		Assert.NotNull(fromHistory.ScopeSeen);
		Assert.Equal(stint.Id, fromHistory.ScopeSeen.MembershipId);
		Assert.False(fromHistory.ScopeSeen.Seen);
		Assert.Equal("0", fromHistory.ScopeSeen.Version);
		Assert.Null(fromHistory.ScopeSeen.CommittedSequence);

		// The same statement on the delta surface, where the status group is NOT emitted beside the body.
		SyncResult<SyncPage> delta = await context.SyncPages(db).ReadDeltaAsync(group.Second.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(delta.Failure);
		MessageDelivery fromDelta = Assert.Single(delta.Value!.Changes, c => c.Kind == ChangeKind.Message).Message!;
		Assert.Equal(fromHistory.ScopeSeen, fromDelta.ScopeSeen);
		// No extra journal entry was invented to carry it: the delta's own status fan-out is unchanged.
		Assert.DoesNotContain(delta.Value.Changes,
			c => c.Kind == ChangeKind.RecipientState && c.RecipientState!.MessageId == sent.Message.MessageId);

		// Once this stint really marks it, the SAME carrier states the transition instead - and names the
		// row's own position, not the person's canonical acceptance marker.
		ReceiptRequest request = new(SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(group.Second.Account.Id, group.Second.Device.Id, group.Second.Instance.Id), "seen-own-proof"),
			new MembershipScope(stint.ChatId, stint.Id, stint.RightsVersion.ToString()), sent.Message.MessageId,
			ReceiptKind.Seen, new SeenObservation(Services.Sessions.RfcTimestamp.Format(context.Clock.GetUtcNow().UtcDateTime), true, null, null));
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(group.Second.Principal, request)).IsSuccess);
		SyncMessageRecipientStateEntity row = await db.SyncMessageRecipientStates.AsNoTracking().SingleAsync(r =>
			r.MessageId == sent.Message.MessageId && r.MembershipId == stint.Id);

		SyncResult<SyncPage> marked = await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(marked.Failure);
		ScopeSeenProvenance proof = Assert.Single(marked.Value!.Changes, c => c.Kind == ChangeKind.Message).Message!.ScopeSeen!;
		Assert.True(proof.Seen);
		Assert.Equal(row.SeenScopeSequence!.Value.ToString(), proof.CommittedSequence);
		Assert.Equal(row.Version.ToString(), proof.Version);
		Assert.False(proof.NeverCounted);
	}

	[Fact]
	public async Task HistoryPage_DeliversTheWholeEncryptedMessage_WithAKeyThatDecryptsAndAnAuthorKeyThatVerifies()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "readable history");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-history");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));

		Assert.Null(page.Failure);
		Assert.True(page.Value!.Complete);
		SyncChange message = Assert.Single(page.Value.Changes, c => c.Kind == ChangeKind.Message);
		Assert.Equal(sent.Message.MessageId, message.Message!.Message.MessageId);
		Assert.Equal(boundary.Scope, message.Scope);

		// The granted key really opens the delivered package, and the delivered author key really
		// verifies its signature - the page hands over a readable message, not a reference to one.
		Assert.True(Base64Url.TryDecode(message.Message.Key.MessageKey, out byte[] messageKey));
		string[] parts = message.Message.Message.SignedPackage.Split('.');
		Assert.True(Base64Url.TryDecode(parts[1], out byte[] payload));
		using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(payload);
		System.Text.Json.JsonElement content = document.RootElement.GetProperty("content");
		Assert.True(Base64Url.TryDecode(content.GetProperty("nonce").GetString(), out byte[] nonce));
		Assert.True(Base64Url.TryDecode(content.GetProperty("ciphertext").GetString(), out byte[] ciphertext));
		Assert.True(Base64Url.TryDecode(content.GetProperty("tag").GetString(), out byte[] tag));

		byte[] plaintext = new byte[ciphertext.Length];
		using (AesGcm aes = new(messageKey, 16))
		{
			aes.Decrypt(nonce, ciphertext, tag, plaintext, TestAuthorKey.Aad(sent.Binding));
		}

		Assert.Equal(sent.Plaintext, Encoding.UTF8.GetString(plaintext));

		Assert.True(Base64Url.TryDecode(message.Message.AuthorVerificationKey.Spki, out byte[] spki));
		Assert.Equal(sent.Spki, spki);
		using ECDsa verifier = ECDsa.Create();
		verifier.ImportSubjectPublicKeyInfo(spki, out _);
		Assert.True(Base64Url.TryDecode(parts[2], out byte[] signature));
		Assert.True(verifier.VerifyData(
			Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature,
			HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

		// A completed content enumeration owes the scope's own metadata as well.
		Assert.Contains(page.Value.Changes, c => c.Kind == ChangeKind.Unread && c.Unread!.MembershipId == boundary.Scope!.MembershipId);
		Assert.Contains(page.Value.Changes, c => c.Kind == ChangeKind.Membership);
		Assert.Contains(page.Value.Changes, c => c.Kind == ChangeKind.MembershipEvent && c.MembershipEvent!.Kind == MembershipEventKind.Added);
		Assert.Equal(boundary.Through, page.Value.AppliedThrough);
	}

	[Fact]
	public async Task HistoryPaging_NeitherSkipsNorRepeats_WhileNewMessagesKeepArriving()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		List<string> beforeHandshake = [];
		for (int i = 0; i < 5; i++)
		{
			beforeHandshake.Add((await SendAsync(context, db, group.Founder, group.Chat.Id, $"m{i}")).Message.MessageId);
		}

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-paging");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		List<string> read = [];
		string? cursor = null;
		int pages = 0;
		while (true)
		{
			SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(
				group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, cursor, 2));

			Assert.Null(page.Failure);
			read.AddRange(page.Value!.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId));

			// A message committed WHILE the enumeration runs lands above the fixed boundary and is
			// therefore outside this view - it can neither appear here nor shift the page that follows.
			await SendAsync(context, db, group.Founder, group.Chat.Id, $"concurrent-{pages}");

			Assert.Equal(page.Value.Complete, page.Value.NextCursor is null);
			cursor = page.Value.NextCursor;
			pages++;
			if (page.Value.Complete)
			{
				break;
			}

			Assert.True(pages < 10, "The enumeration must advance or terminate.");
		}

		Assert.Equal(beforeHandshake, read);

		// The same cursor replayed after everything: the saved page, not a shifted one.
		SyncResult<SyncPage> replay = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 2));
		Assert.Null(replay.Failure);
		Assert.Equal(
			beforeHandshake.Take(2),
			replay.Value!.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId));
	}

	[Fact]
	public async Task HistoryPaging_AfterReconnect_FinishesTheOriginalRead_ThenDeltaDeliversTheRest()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember reader = group.Second;
		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "first");
		Accepted second = await SendAsync(context, db, group.Founder, group.Chat.Id, "second");
		Accepted third = await SendAsync(context, db, group.Founder, group.Chat.Id, "third");

		SyncHandshakeResponse before = await HandshakeAsync(context, db, reader, "conn-before");
		SyncBoundary original = Assert.Single(await AllBoundariesAsync(context, db, reader, before));
		SyncResult<SyncPage> start = await context.SyncPages(db).ReadHistoryAsync(
			reader.Principal, new SyncPageRequest(SyncProtocol.Version, before.SyncSessionId, original, null, 1));
		Assert.Null(start.Failure);
		Assert.NotNull(start.Value!.NextCursor);

		Accepted later = await SendAsync(context, db, group.Founder, group.Chat.Id, "between connections");
		ChatEntity other = await MembershipTestContext.CreateLegacyChatAsync(db, "Other", reader.LegacyUserId, group.Third.LegacyUserId);
		await using (var tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(other.Id, other.Name, [reader.LegacyUserId, group.Third.LegacyUserId]);
			await tx.CommitAsync();
		}

		await using AppDbContext reconnected = context.CreateContext();
		SyncHandshakeResponse after = await HandshakeAsync(context, reconnected, reader, "conn-after");
		Assert.NotEqual(before.RightsVersion, after.RightsVersion);
		SyncBoundary current = Assert.Single(await AllBoundariesAsync(context, reconnected, reader, after),
			b => b.Scope == original.Scope);
		Assert.NotEqual(original.Through, current.Through);
		SyncPageRequest request = new(SyncProtocol.Version, after.SyncSessionId, current, start.Value.NextCursor, 1);
		ISyncPageService pages = context.SyncPages(reconnected);
		SyncResult<SyncPage> refused = await pages.ReadHistoryAsync(reader.Principal, request);
		Assert.Equal(SyncErrorCode.CursorInvalid, refused.Failure?.Code);

		request = request with { AcceptOriginalBoundary = true };
		SyncResult<SyncPage> resumed = await pages.ReadHistoryAsync(reader.Principal, request);
		Assert.Null(resumed.Failure);
		Assert.Equal(after.SyncSessionId, resumed.Value!.SyncSessionId);
		Assert.Equal(original, resumed.Value.Boundary);
		Assert.Equal("0", resumed.Value.AppliedThrough.Sequence);
		Assert.NotNull(resumed.Value.NextCursor);

		SyncResult<SyncPage> replay = await pages.ReadHistoryAsync(reader.Principal, request);
		Assert.Null(replay.Failure);
		Assert.Equal(resumed.Value.NextCursor, replay.Value!.NextCursor);
		Assert.Equal(resumed.Value.Changes.Select(c => c.EventId), replay.Value.Changes.Select(c => c.EventId));

		SyncResult<SyncPage> end = await pages.ReadHistoryAsync(reader.Principal, request with { Cursor = resumed.Value.NextCursor });
		Assert.Null(end.Failure);
		Assert.True(end.Value!.Complete);
		Assert.Equal(original, end.Value.Boundary);
		Assert.Equal(original.Through, end.Value.AppliedThrough);
		Assert.Equal(original.SnapshotId, Assert.Single(end.Value.Changes, c => c.Kind == ChangeKind.Membership).Membership!.MetadataSnapshotId);
		Assert.Equal(new[] { first.Message.MessageId, second.Message.MessageId, third.Message.MessageId },
			start.Value.Changes.Concat(resumed.Value.Changes).Concat(end.Value.Changes)
				.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId));

		SyncResult<SyncPage> delta = await pages.ReadDeltaAsync(reader.Principal,
			new SyncPageRequest(SyncProtocol.Version, after.SyncSessionId, current, null, 50, end.Value.AppliedThrough.Sequence));
		Assert.Null(delta.Failure);
		Assert.True(delta.Value!.Complete);
		Assert.Equal(current.Through, delta.Value.AppliedThrough);
		Assert.Equal(later.Message.MessageId, Assert.Single(delta.Value.Changes, c => c.Kind == ChangeKind.Message).Message!.Message.MessageId);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task HistoryPaging_AfterReconnect_RefusesAnotherInstanceOrChangedMembershipRights(bool changeRights)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember reader = group.Second;
		await SendAsync(context, db, group.Founder, group.Chat.Id, "first");
		await SendAsync(context, db, group.Founder, group.Chat.Id, "second");
		SyncHandshakeResponse before = await HandshakeAsync(context, db, reader, "conn-original");
		SyncBoundary original = Assert.Single(await AllBoundariesAsync(context, db, reader, before));
		SyncResult<SyncPage> start = await context.SyncPages(db).ReadHistoryAsync(
			reader.Principal, new SyncPageRequest(SyncProtocol.Version, before.SyncSessionId, original, null, 1));
		Assert.Null(start.Failure);
		Assert.NotNull(start.Value!.NextCursor);

		if (changeRights)
		{
			Result<ChatMembershipChange> removed = await context.Membership(db).RemoveMemberAsync(
				group.Founder.Principal, group.Chat.Id, reader.LegacyUserId);
			Assert.True(removed.IsSuccess);
		}
		else
		{
			SyncLocalInstanceEntity instance = new($"inst-{Guid.NewGuid():N}", reader.Device.Id, context.Clock.GetUtcNow().UtcDateTime);
			db.SyncLocalInstances.Add(instance);
			SyncDeviceSessionEntity session = await db.SyncDeviceSessions.SingleAsync(s => s.Id == reader.Session.Id);
			session.LocalInstanceId = instance.Id;
			await db.SaveChangesAsync();
			reader = reader with { Instance = instance };
			ClaimsIdentity identity = (ClaimsIdentity)reader.Principal.Identity!;
			identity.RemoveClaim(identity.FindFirst(SessionClaimTypes.LocalInstanceId)!);
			identity.AddClaim(new Claim(SessionClaimTypes.LocalInstanceId, instance.Id));
		}

		SyncHandshakeResponse after = await HandshakeAsync(context, db, reader, "conn-reconnect");
		SyncBoundary current = Assert.Single(await AllBoundariesAsync(context, db, reader, after));
		Assert.Equal(original.Scope!.MembershipId, current.Scope!.MembershipId);
		Assert.Equal(changeRights, original.Scope.RightsVersion != current.Scope.RightsVersion);
		SyncResult<SyncPage> resumed = await context.SyncPages(db).ReadHistoryAsync(reader.Principal,
			new SyncPageRequest(SyncProtocol.Version, after.SyncSessionId, current, start.Value.NextCursor, 1, AcceptOriginalBoundary: true));
		Assert.Equal(SyncErrorCode.CursorInvalid, resumed.Failure?.Code);
	}

	[Fact]
	public async Task HistoryPage_OfAFrozenArchive_StopsAtTheFreezeAndAnswersFromItsOwnSnapshot()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted archived = await SendAsync(context, db, group.Founder, group.Chat.Id, "inside the archive");

		Result<ChatMembershipChange> removed = await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId);
		Assert.True(removed.IsSuccess);

		// Everything after the removal belongs to the chat, never to the archive.
		Accepted afterwards = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the removal");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-archive");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));

		Assert.Null(page.Failure);
		List<string> delivered = [.. page.Value!.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId)];
		Assert.Contains(archived.Message.MessageId, delivered);
		Assert.DoesNotContain(afterwards.Message.MessageId, delivered);

		SyncChange membership = Assert.Single(page.Value.Changes, c => c.Kind == ChangeKind.Membership);
		Assert.Equal(MembershipState.Frozen, membership.Membership!.State);
		// "Resolve archive metadata/status at the named snapshot, not today's state."
		Assert.Equal(boundary.Scope!.MembershipId, membership.Membership.MetadataSnapshotId);
		Assert.NotEmpty(membership.Membership.AllowedRanges);
		Assert.All(membership.Membership.AllowedRanges, range => Assert.NotNull(range.FrozenAtChangeSequence));

		// The removed subject learns that it was removed, never by whom.
		SyncChange removal = Assert.Single(
			page.Value.Changes, c => c.Kind == ChangeKind.MembershipEvent && c.MembershipEvent!.Kind == MembershipEventKind.Removed);
		Assert.Equal(group.Second.Account.Id, removal.MembershipEvent!.SubjectAccountContextId);
		Assert.Null(removal.MembershipEvent.ActorAccountContextId);

		// The statuses of an archived message come from the freeze's own copies.
		await using AppDbContext read = context.CreateContext();
		Assert.True(await read.SyncMembershipMessageStatusSnapshots
			.AnyAsync(s => s.MembershipId == boundary.Scope.MembershipId && s.MessageId == archived.Message.MessageId));
	}

	[Fact]
	public async Task FrozenArchive_OfAChatWithOnlyV1Messages_AnswersWithItsOwnStatuses_IncludingWhoNeverReported()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "first");

		// The one reachable way a v1 recipient state exists today: the Third person's OWN send marks the
		// older incoming message logically Seen with reason OwnSend. So at the freeze, one entitled person
		// has reported something about "first" and one (the departing member) has not.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Accepted second = await SendAsync(context, db, group.Third, group.Chat.Id, "second");

		// The precondition that makes this archive purely sequence-space: stage 11 acceptance writes
		// SyncMessages only, so this chat has no legacy Messages row the time-addressed pass could find.
		Assert.False(await db.Messages.AsNoTracking().AnyAsync(m => m.ChatId == group.Chat.Id));

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Result<ChatMembershipChange> removed = await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId);
		Assert.True(removed.IsSuccess);

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Accepted afterwards = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the removal");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-v1-archive");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));

		Assert.Null(page.Failure);
		List<string> delivered = [.. page.Value!.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId)];
		Assert.Equal(new[] { first.Message.MessageId, second.Message.MessageId }, delivered);

		List<MessageRecipientState> states =
			[.. page.Value.Changes.Where(c => c.Kind == ChangeKind.RecipientState).Select(c => c.RecipientState!)];

		// Without the freeze's own copies this list is empty: the live rows belong to the chat the archive
		// has left, and "Resolve archive metadata/status at the named snapshot" would deliver the message
		// with nobody having received or seen it.
		MessageRecipientState reported = Assert.Single(
			states, s => s.MessageId == first.Message.MessageId && s.RecipientAccountContextId == group.Third.Account.Id);
		Assert.Equal(SeenReason.OwnSend, reported.Seen!.Reason);

		// The archive's own DENOMINATOR: entitled to the message, never reported anything about it.
		MessageRecipientState silent = Assert.Single(
			states, s => s.MessageId == first.Message.MessageId && s.RecipientAccountContextId == group.Second.Account.Id);
		Assert.Null(silent.ReceivedAtUtc);
		Assert.Null(silent.Seen);

		// Bounded by the ranges the freeze closed: nothing committed after the exit is in the archive.
		Assert.DoesNotContain(states, s => s.MessageId == afterwards.Message.MessageId);
		await using AppDbContext read = context.CreateContext();
		Assert.False(await read.SyncMembershipMessageStatusSnapshots
			.AnyAsync(s => s.MembershipId == boundary.Scope!.MembershipId && s.MessageId == afterwards.Message.MessageId));
	}

	[Fact]
	public async Task ANewGrantForOldHistory_InvalidatesTheFixedView_AndMakesThatOldPeriodDownloadable()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted old = await SendAsync(context, db, group.Founder, group.Chat.Id, "older than the outsider");

		// The outsider holds nothing in this chat yet, and its session is fixed on exactly that view.
		SyncHandshakeResponse before = await HandshakeAsync(context, db, group.Outsider, "conn-grant");
		Assert.Empty(await AllBoundariesAsync(context, db, group.Outsider, before));

		context.Clock.Advance(TimeSpan.FromMinutes(5));
		Result<ChatMembershipChange> added = await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.Last24Hours, 0));
		Assert.True(added.IsSuccess);

		// "Ново разрешение за стара история задейства сваляне независимо от текущия курсор": the fixed
		// view is no longer the current one, whatever position the device had reached.
		SyncResult<SyncPage> stale = await context.SyncPages(db).ReadCatalogAsync(
			group.Outsider.Principal, new SyncPageRequest(SyncProtocol.Version, before.SyncSessionId, before.CatalogBoundary, null, 50));
		Assert.Equal(SyncErrorCode.RightsChanged, stale.Failure!.Code);

		// The new handshake fixes a set that CONTAINS the newly permitted old period, and the content is
		// downloadable from its start rather than from where the device had got to.
		SyncHandshakeResponse after = await HandshakeAsync(context, db, group.Outsider, "conn-grant-2");
		Assert.NotEqual(before.RightsVersion, after.RightsVersion);

		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Outsider, after), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(
			group.Outsider.Principal, new SyncPageRequest(SyncProtocol.Version, after.SyncSessionId, boundary, null, 50));

		Assert.Null(page.Failure);
		Assert.Contains(page.Value!.Changes, c => c.Kind == ChangeKind.Message && c.Message!.Message.MessageId == old.Message.MessageId);
		SyncChange membership = Assert.Single(page.Value.Changes, c => c.Kind == ChangeKind.Membership);
		Assert.NotEmpty(membership.Membership!.AllowedRanges);
	}

	[Fact]
	public async Task Page_AfterTheCallersOwnRightsChange_AnswersRightsChanged()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "before the change");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-rights");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		// This caller's OWN access changes - "RightsChanged requires new handshake/readiness".
		Result<ChatMembershipChange> removed = await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId);
		Assert.True(removed.IsSuccess);

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Equal(SyncErrorCode.RightsChanged, page.Failure!.Code);

		SyncResult<SyncBoundaryPage> boundaries = await context.SyncSessions(db).GetBoundaryPageAsync(
			group.Second.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.BoundaryCursor!, 5));
		Assert.Equal(SyncErrorCode.RightsChanged, boundaries.Failure!.Code);

		// A new handshake fixes the new view - now an archive - and reading continues inside it.
		SyncHandshakeResponse again = await HandshakeAsync(context, db, group.Second, "conn-rights-2");
		Assert.NotEqual(handshake.RightsVersion, again.RightsVersion);
		SyncBoundary fresh = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, again), b => b.Scope!.ChatId == group.Chat.Id.ToString());
		SyncResult<SyncPage> after = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, again.SyncSessionId, fresh, null, 50));
		Assert.Null(after.Failure);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Page_WhenTheCallerIsRemovedDuringTheStatusRead_AnswersRightsChanged(bool replay)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "first");
		await SendAsync(context, db, group.Founder, group.Chat.Id, "second");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Third, "conn-removal");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Third, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());
		SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 1);
		SyncResult<SyncPage> first = await context.SyncPages(db).ReadHistoryAsync(group.Third.Principal, request);
		Assert.Null(first.Failure);
		Assert.NotNull(first.Value!.NextCursor);
		request = request with { Cursor = first.Value.NextCursor };
		if (replay)
		{
			Assert.Null((await context.SyncPages(db).ReadHistoryAsync(group.Third.Principal, request)).Failure);
		}

		await using AppDbContext reader = fixture.CreateContext(
			new SyncReceiptTests.RemoveBeforeReadingRecipientStates(context, db, group));
		SyncResult<SyncPage> page = await context.SyncPages(reader).ReadHistoryAsync(group.Third.Principal, request);

		Assert.Equal(SyncErrorCode.RightsChanged, page.Failure?.Code);
		Assert.Null(page.Value);
	}

	[Fact]
	public async Task Page_WithAnUnknownOrForeignCursor_AnswersCursorInvalid()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "content");

		SyncHandshakeResponse mine = await HandshakeAsync(context, db, group.Second, "conn-mine");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, mine), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		SyncResult<SyncPage> unknown = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal,
			new SyncPageRequest(SyncProtocol.Version, mine.SyncSessionId, boundary, Base64Url.Encode(RandomNumberGenerator.GetBytes(32)), 50));
		Assert.Equal(SyncErrorCode.CursorInvalid, unknown.Failure!.Code);

		// Another member's cursor, presented by this caller: not this session's, and therefore not usable.
		SyncHandshakeResponse theirs = await HandshakeAsync(context, db, group.Third, "conn-theirs");
		SyncResult<SyncBoundaryPage> foreignBoundary = await context.SyncSessions(db).GetBoundaryPageAsync(
			group.Second.Principal, new SyncBoundaryPageRequest(SyncProtocol.Version, mine.SyncSessionId, theirs.BoundaryCursor!, 5));
		Assert.Equal(SyncErrorCode.CursorInvalid, foreignBoundary.Failure!.Code);

		// Another member's SESSION, presented by this caller: not this caller's session at all.
		SyncResult<SyncPage> foreignSession = await context.SyncPages(db).ReadHistoryAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, theirs.SyncSessionId, boundary, null, 50));
		Assert.Equal(SyncErrorCode.SessionExpired, foreignSession.Failure!.Code);
	}

	// ---------------------------------------------------------------- catalog and delta

	[Fact]
	public async Task CatalogPage_InFullMode_AnswersEveryFixedScopeWithItsMetadataAndUnread()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "one");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-catalog");

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadCatalogAsync(
			group.Second.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, handshake.CatalogBoundary, null, 50));

		Assert.Null(page.Failure);
		Assert.True(page.Value!.Complete);
		SyncChange chat = Assert.Single(page.Value.Changes, c => c.Kind == ChangeKind.Chat && c.Chat!.ChatId == group.Chat.Id.ToString());
		Assert.Equal(ChatKind.Group, chat.Chat!.Kind);
		Assert.Contains(group.Founder.Account.Id, chat.Chat.MemberAccountContextIds);
		Assert.Contains(group.Second.Account.Id, chat.Chat.MemberAccountContextIds);
		Assert.Equal("1", chat.Chat.Unread.Count);
		Assert.NotNull(chat.Chat.LastMessageId);
		Assert.Single(chat.Chat.Memberships);
		Assert.Equal(handshake.CatalogBoundary.Through, page.Value.AppliedThrough);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task AMessageWhoseKeyWaitsForItsMasterSecret_HoldsThePage_AndArrivesOnTheSameRequestLater(bool delta, bool hasCheck)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted damaged = await SendAsync(context, db, group.Founder, group.Chat.Id, "damaged for good");
		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "readable");
		Accepted waiting = await SendAsync(context, db, group.Founder, group.Chat.Id, "protected with a secret that is not mounted yet");
		await db.SyncMessageKeys.Where(k => k.MessageId == damaged.Message.MessageId)
			.ExecuteUpdateAsync(set => set.SetProperty(k => k.Tag, new byte[16]));

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-waiting-key-{delta}");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		async Task<SyncResult<SyncPage>> ReadAsync(string? cursor, int limit)
		{
			await using AppDbContext read = context.CreateContext();
			SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, cursor, limit);
			return delta
				? await context.SyncPages(read).ReadDeltaAsync(group.Second.Principal, request)
				: await context.SyncPages(read).ReadHistoryAsync(group.Second.Principal, request);
		}

		// The first page ends just before the waiting message, so its continuation is what has to be held.
		int before = delta ? int.Parse(waiting.Message.ChangeSequence) - 1 : 2;
		SyncResult<SyncPage> opening = await ReadAsync(null, before);
		Assert.Null(opening.Failure);
		Assert.False(opening.Value!.Complete);
		Assert.Equal([first.Message.MessageId], MessagesOf(opening.Value));

		string missingVersion = Guid.NewGuid().ToString("N");
		if (hasCheck)
		{
			db.SyncMasterKeyChecks.Add(new SyncMasterKeyCheckEntity(missingVersion, new byte[30], new byte[12], new byte[16], DateTime.UtcNow));
			await db.SaveChangesAsync();
		}

		await SetKeyVersionAsync(missingVersion);
		SyncResult<SyncPage> held = await ReadAsync(opening.Value.NextCursor, 50);
		Assert.Equal(SyncErrorCode.Unavailable, held.Failure?.Code);

		await SetKeyVersionAsync("v1");
		SyncResult<SyncPage> arrived = await ReadAsync(opening.Value.NextCursor, 50);
		Assert.Null(arrived.Failure);
		Assert.True(arrived.Value!.Complete);
		Assert.Equal([waiting.Message.MessageId], MessagesOf(arrived.Value));

		// A retry of an already answered page is held the same way instead of coming back without the message.
		await SetKeyVersionAsync(missingVersion);
		Assert.Equal(SyncErrorCode.Unavailable, (await ReadAsync(opening.Value.NextCursor, 50)).Failure?.Code);

		static string[] MessagesOf(SyncPage page) =>
			[.. page.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId)];

		Task SetKeyVersionAsync(string version) => db.SyncMessageKeys
			.Where(k => k.MessageId == waiting.Message.MessageId || (!hasCheck && k.MessageId == first.Message.MessageId))
			.ExecuteUpdateAsync(set => set.SetProperty(k => k.KeyVersion, version));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AMessageWhoseMissingMasterSecretIsKnownOnlyFromARecoveryEnvelope_HoldsThePage(bool delta)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted waiting = await SendAsync(context, db, group.Founder, group.Chat.Id, "waiting for the master secret");
		string missingVersion = Guid.NewGuid().ToString("N");
		await db.SyncMessageKeys.Where(k => k.MessageId == waiting.Message.MessageId)
			.ExecuteUpdateAsync(set => set.SetProperty(k => k.KeyVersion, missingVersion));
		db.SyncRecoveryEnvelopes.Add(new SyncRecoveryEnvelopeEntity(
			group.Founder.Account.Id, 1, "1", "argon2id", 19, new byte[16], 65536, 3, 1,
			missingVersion, new byte[12], new byte[30], new byte[16],
			group.Founder.Device.PublicKeySpki, group.Founder.Device.Id, DateTime.UtcNow));
		await db.SaveChangesAsync();

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-envelope-{delta}");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());
		SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50);
		SyncResult<SyncPage> page = delta
			? await context.SyncPages(db).ReadDeltaAsync(group.Second.Principal, request)
			: await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal, request);

		Assert.Equal(SyncErrorCode.Unavailable, page.Failure?.Code);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task AMessageWhoseKeyRecordHasADamagedVersion_IsLeftOut_AndDoesNotHoldThePage(bool delta, bool malformed)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted before = await SendAsync(context, db, group.Founder, group.Chat.Id, "before");
		Accepted damaged = await SendAsync(context, db, group.Founder, group.Chat.Id, "damaged version");
		Accepted after = await SendAsync(context, db, group.Founder, group.Chat.Id, "after");
		Accepted alsoDamaged = await SendAsync(context, db, group.Founder, group.Chat.Id, "damaged the same way");

		// A malformed id stays impossible however many records carry it; a well-formed one is on its own.
		string version = malformed ? "v1/../v2" : Guid.NewGuid().ToString("N");
		string otherVersion = malformed ? version : Guid.NewGuid().ToString("N");
		await SetVersionAsync(damaged, version);
		await SetVersionAsync(alsoDamaged, otherVersion);

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-damaged-version-{delta}-{malformed}");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());
		SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50);
		SyncResult<SyncPage> page = delta
			? await context.SyncPages(db).ReadDeltaAsync(group.Second.Principal, request)
			: await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal, request);

		Assert.Null(page.Failure);
		Assert.True(page.Value!.Complete);
		Assert.Equal(
			new[] { before.Message.MessageId, after.Message.MessageId }.Order(),
			page.Value.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId).Order());

		Task SetVersionAsync(Accepted message, string value) => db.SyncMessageKeys
			.Where(k => k.MessageId == message.Message.MessageId)
			.ExecuteUpdateAsync(set => set.SetProperty(k => k.KeyVersion, value));
	}

	[Fact]
	public async Task DeltaPage_WalksTheJournalFromTheUploadedPosition_AndRefusesBelowThePrunedWatermark()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "already applied");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-delta");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString());

		// The device says what it already holds; the delta continues from exactly there.
		long applied = long.Parse(boundary.Through.Sequence);
		SyncResult<SyncPositionBatchResult> resume = await context.SyncSessions(db).ExchangePositionsAsync(
			group.Second.Principal, "conn-delta",
			new SyncPositionBatch(
				SyncProtocol.Version, handshake.SyncSessionId, "conn-delta", handshake.RightsVersion,
				"exchange-resume", PositionExchangeKind.Resume, 0,
				[new StreamPosition(StreamKind.Chat, boundary.Scope!.ChatId, boundary.Scope.MembershipId, applied.ToString())], true));
		Assert.Null(resume.Failure);

		SyncResult<SyncPage> caughtUp = await context.SyncPages(db).ReadDeltaAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));
		Assert.Null(caughtUp.Failure);
		Assert.True(caughtUp.Value!.Complete);
		Assert.Empty(caughtUp.Value.Changes);

		// A device that has applied nothing walks the journal from its beginning and sees the message.
		SyncHandshakeResponse behind = await HandshakeAsync(context, db, group.Third, "conn-behind");
		SyncBoundary behindBoundary = Assert.Single(
			await AllBoundariesAsync(context, db, group.Third, behind), b => b.Scope!.ChatId == group.Chat.Id.ToString());
		SyncResult<SyncPage> journal = await context.SyncPages(db).ReadDeltaAsync(
			group.Third.Principal, new SyncPageRequest(SyncProtocol.Version, behind.SyncSessionId, behindBoundary, null, 50));
		Assert.Null(journal.Failure);
		Assert.Contains(journal.Value!.Changes, c => c.Kind == ChangeKind.Message);
		Assert.Equal(behindBoundary.Through.Sequence, journal.Value.AppliedThrough.Sequence);

		// Once the journal below that point has been cleaned, the same read cannot prove it would skip
		// nothing - so it is refused and the device reconciles instead.
		await using (AppDbContext maintenance = context.CreateContext())
		{
			await maintenance.SyncChatSequenceCounters
				.Where(c => c.ChatId == group.Chat.Id.ToString())
				.ExecuteUpdateAsync(set => set.SetProperty(c => c.PrunedThroughChangeSequence, applied));
		}

		SyncResult<SyncPage> pruned = await context.SyncPages(db).ReadDeltaAsync(
			group.Third.Principal, new SyncPageRequest(SyncProtocol.Version, behind.SyncSessionId, behindBoundary, null, 50));
		Assert.Equal(SyncErrorCode.CursorInvalid, pruned.Failure!.Code);

		// The full content surface is unaffected: it reads the entity tables, which is why the journal may
		// be cleaned at all.
		SyncResult<SyncPage> history = await context.SyncPages(db).ReadHistoryAsync(
			group.Third.Principal, new SyncPageRequest(SyncProtocol.Version, behind.SyncSessionId, behindBoundary, null, 50));
		Assert.Null(history.Failure);
		Assert.Contains(history.Value!.Changes, c => c.Kind == ChangeKind.Message);
	}

	// ---------------------------------------------------------------- position exchanges and readiness

	[Fact]
	public async Task PositionExchange_ResumeThenAcknowledge_MakesTheSessionReadyAndCompletesTheInitialRestore()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "content");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-ready");
		List<SyncBoundary> boundaries = await AllBoundariesAsync(context, db, group.Second, handshake);
		ISyncSessionService sessions = context.SyncSessions(db);

		StreamPosition[] zeroes =
		[
			new StreamPosition(StreamKind.Catalog, null, null, "0"),
			.. boundaries.Select(b => new StreamPosition(StreamKind.Chat, b.Scope!.ChatId, b.Scope.MembershipId, "0")),
		];

		SyncResult<SyncPositionBatchResult> resume = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-ready",
			new SyncPositionBatch(SyncProtocol.Version, handshake.SyncSessionId, "conn-ready", handshake.RightsVersion,
				"ex-resume", PositionExchangeKind.Resume, 0, zeroes, true));

		Assert.Null(resume.Failure);
		Assert.True(resume.Value!.Complete);
		// "ServerPositions ... covers exactly the submitted streams, in order."
		Assert.Equal(zeroes.Length, resume.Value.ServerPositions.Count);
		Assert.Empty(resume.Value.DataReadyScopes);

		// Resume alone is not readiness.
		SyncResult<SyncReadiness> midway = await sessions.GetReadinessAsync(group.Second.Principal, "conn-ready", handshake.SyncSessionId);
		Assert.Null(midway.Failure);
		Assert.False(midway.Value!.LiveReady);
		Assert.False(midway.Value.InitialRestoreComplete);

		StreamPosition[] atBoundary =
		[
			new StreamPosition(StreamKind.Catalog, null, null, handshake.CatalogBoundary.Through.Sequence),
			.. boundaries.Select(b => b.Through),
		];

		SyncResult<SyncPositionBatchResult> acknowledged = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-ready",
			new SyncPositionBatch(SyncProtocol.Version, handshake.SyncSessionId, "conn-ready", handshake.RightsVersion,
				"ex-ack", PositionExchangeKind.Acknowledge, 0, atBoundary, true));

		Assert.Null(acknowledged.Failure);
		Assert.Equal(boundaries.Count, acknowledged.Value!.DataReadyScopes.Count);

		SyncResult<SyncReadiness> ready = await sessions.GetReadinessAsync(group.Second.Principal, "conn-ready", handshake.SyncSessionId);
		Assert.True(ready.Value!.LiveReady);
		// The initial restoration of THIS SQLite copy is complete, and survives a restart.
		Assert.True(ready.Value.InitialRestoreComplete);

		// Another connection is not this session's readiness.
		SyncResult<SyncReadiness> elsewhere = await sessions.GetReadinessAsync(group.Second.Principal, "conn-elsewhere", handshake.SyncSessionId);
		Assert.False(elsewhere.Value!.LiveReady);

		// And the next handshake of this local instance is a Delta one.
		SyncHandshakeResponse next = await HandshakeAsync(context, db, group.Second, "conn-ready-2");
		Assert.Equal(SyncMode.Delta, next.Mode);
	}

	[Fact]
	public async Task LiveReady_FollowsTheLiveDependenciesAndDraining_WhileRestorationProgressAndItsMarkerDoNot()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "content");

		DependencyHealth health = MembershipTestContext.HealthyDependencies();
		ISyncSessionService sessions = context.SyncSessions(db, health, new HealthOptions { ProbeIntervalSeconds = 7 });
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-health");
		List<SyncBoundary> boundaries = await AllBoundariesAsync(context, db, group.Second, handshake);

		StreamPosition[] atBoundary =
		[
			new StreamPosition(StreamKind.Catalog, null, null, handshake.CatalogBoundary.Through.Sequence),
			.. boundaries.Select(b => b.Through),
		];

		SyncPositionBatch Batch(string exchangeId, PositionExchangeKind kind) =>
			new(SyncProtocol.Version, handshake.SyncSessionId, "conn-health", handshake.RightsVersion, exchangeId, kind, 0, atBoundary, true);

		health.Report(postgres: true, redis: false, broker: true);

		// Restoration progress does not depend on the live path, and neither does its durable marker.
		Assert.Null((await sessions.ExchangePositionsAsync(group.Second.Principal, "conn-health", Batch("ex-h-resume", PositionExchangeKind.Resume))).Failure);
		Assert.Null((await sessions.ExchangePositionsAsync(group.Second.Principal, "conn-health", Batch("ex-h-ack", PositionExchangeKind.Acknowledge))).Failure);

		SyncReadiness unavailable = (await sessions.GetReadinessAsync(group.Second.Principal, "conn-health", handshake.SyncSessionId)).Value!;
		Assert.False(unavailable.LiveReady);
		Assert.True(unavailable.InitialRestoreComplete);

		SyncFailure checkRefused = (await sessions.ExchangePositionsAsync(group.Second.Principal, "conn-health", Batch("ex-h-check", PositionExchangeKind.Check))).Failure!;
		Assert.Equal(SyncErrorCode.Unavailable, checkRefused.Code);
		Assert.Equal(7000, checkRefused.RetryAfterMs);

		SyncFailure handshakeRefused = (await sessions.HandshakeAsync(
			group.Second.Principal, "conn-health-2", new SyncHandshakeRequest(SyncProtocol.Version, SessionOf(group.Second)))).Failure!;
		Assert.Equal(SyncErrorCode.Unavailable, handshakeRefused.Code);
		Assert.Equal(7000, handshakeRefused.RetryAfterMs);

		health.Report(postgres: true, redis: true, broker: false);
		Assert.False((await sessions.GetReadinessAsync(group.Second.Principal, "conn-health", handshake.SyncSessionId)).Value!.LiveReady);

		health.Report(postgres: true, redis: true, broker: true);
		Assert.True((await sessions.GetReadinessAsync(group.Second.Principal, "conn-health", handshake.SyncSessionId)).Value!.LiveReady);
		Assert.Null((await sessions.ExchangePositionsAsync(group.Second.Principal, "conn-health", Batch("ex-h-check-2", PositionExchangeKind.Check))).Failure);

		health.BeginDraining();
		Assert.False((await sessions.GetReadinessAsync(group.Second.Principal, "conn-health", handshake.SyncSessionId)).Value!.LiveReady);
		Assert.Equal(SyncErrorCode.Unavailable, (await sessions.HandshakeAsync(
			group.Second.Principal, "conn-health-3", new SyncHandshakeRequest(SyncProtocol.Version, SessionOf(group.Second)))).Failure!.Code);
	}

	[Fact]
	public async Task PositionExchange_IsIdempotentPerBatch_AndRefusesAChangedBatchAGapOrAnythingAfterFinal()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, "conn-exchange");
		ISyncSessionService sessions = context.SyncSessions(db);
		StreamPosition catalogZero = new(StreamKind.Catalog, null, null, "0");

		SyncPositionBatch first = new(
			SyncProtocol.Version, handshake.SyncSessionId, "conn-exchange", handshake.RightsVersion,
			"ex-1", PositionExchangeKind.Resume, 0, [catalogZero], false);

		SyncResult<SyncPositionBatchResult> answered = await sessions.ExchangePositionsAsync(group.Second.Principal, "conn-exchange", first);
		Assert.Null(answered.Failure);
		Assert.False(answered.Value!.Complete);

		// The identical retry returns the SAVED result - compared field by field, because a record's own
		// equality would compare its two list members by reference.
		SyncResult<SyncPositionBatchResult> retried = await sessions.ExchangePositionsAsync(group.Second.Principal, "conn-exchange", first);
		Assert.Null(retried.Failure);
		Assert.Equal(answered.Value.ExchangeId, retried.Value!.ExchangeId);
		Assert.Equal(answered.Value.Kind, retried.Value.Kind);
		Assert.Equal(answered.Value.BatchIndex, retried.Value.BatchIndex);
		Assert.Equal(answered.Value.Complete, retried.Value.Complete);
		Assert.Equal(answered.Value.ServerPositions, retried.Value.ServerPositions);
		Assert.Equal(answered.Value.DataReadyScopes, retried.Value.DataReadyScopes);

		// A different batch under the same (exchange, index) is refused rather than applied.
		SyncResult<SyncPositionBatchResult> changed = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange", first with { Positions = [new StreamPosition(StreamKind.Catalog, null, null, "0"), catalogZero] });
		Assert.Equal(SyncErrorCode.InvalidRequest, changed.Failure!.Code);

		// A gap in the indices is refused.
		SyncResult<SyncPositionBatchResult> gap = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange", first with { BatchIndex = 2 });
		Assert.Equal(SyncErrorCode.InvalidRequest, gap.Failure!.Code);

		SyncResult<SyncPositionBatchResult> duplicate = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange", first with { ExchangeId = "same-batch", Positions = [catalogZero, catalogZero] });
		Assert.Equal(SyncErrorCode.InvalidRequest, duplicate.Failure!.Code);
		SyncResult<SyncPositionBatchResult> repeated = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange", first with { BatchIndex = 1, Final = true });
		Assert.Equal(SyncErrorCode.InvalidRequest, repeated.Failure!.Code);

		// The final batch, then anything after it.
		SyncResult<SyncPositionBatchResult> final = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange", first with { BatchIndex = 1, Positions = [], Final = true });
		Assert.Null(final.Failure);
		Assert.True(final.Value!.Complete);

		SyncResult<SyncPositionBatchResult> afterFinal = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange", first with { BatchIndex = 2, Final = true });
		Assert.Equal(SyncErrorCode.InvalidRequest, afterFinal.Failure!.Code);

		// Another connection's claim about this session is not this session's exchange.
		SyncResult<SyncPositionBatchResult> otherConnection = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-elsewhere", first with { ExchangeId = "ex-2", ConnectionId = "conn-elsewhere" });
		Assert.Equal(SyncErrorCode.InvalidRequest, otherConnection.Failure!.Code);

		// A stale rights version is refused before anything is recorded.
		SyncResult<SyncPositionBatchResult> staleRights = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange", first with { ExchangeId = "ex-3", RightsVersion = "999999" });
		Assert.Equal(SyncErrorCode.RightsChanged, staleRights.Failure!.Code);

		// A position whose ids are not the contract's id tokens ("IDs are case-sensitive ASCII tokens
		// matching [A-Za-z0-9_-]{1,128}") is refused outright. Accepting one would let a caller spell the
		// separators a batch's own identity is built from inside an id, so a CHANGED batch could be hashed
		// to an earlier one's identity and answered with its saved result instead of InvalidRequest.
		SyncResult<SyncPositionBatchResult> forgedIds = await sessions.ExchangePositionsAsync(
			group.Second.Principal, "conn-exchange",
			first with
			{
				ExchangeId = "ex-4",
				Positions = [new StreamPosition(StreamKind.Chat, "7:m;Chat:7", "m", "0")],
			});
		Assert.Equal(SyncErrorCode.InvalidRequest, forgedIds.Failure!.Code);
	}
}
