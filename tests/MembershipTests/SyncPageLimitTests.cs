using System.Text;
using System.Text.Json;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Services.Membership.Models;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// "Pages are bounded by both 100 items and 1048576 serialized UTF-8 bytes": every page of every surface,
/// also the last and a repeated one, and an enumeration still answers everything once. A device refuses a
/// larger page, so one of them stops it for good.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SyncPageLimitTests(DatabaseFixture fixture)
{
	private static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	private delegate Task<SyncResult<SyncPage>> Surface(AppDbContext db, SyncPageRequest request);

	/// <summary>A projected chat of <paramref name="size"/> people; two of them make it a personal one.</summary>
	private static async Task<(TestMember[] Members, ChatEntity Chat)> ChatOfAsync(MembershipTestContext context, AppDbContext db, int size)
	{
		TestMember[] members = new TestMember[size];
		for (int i = 0; i < size; i++)
		{
			members[i] = await context.CreateMemberAsync(db);
		}

		if (size == 2)
		{
			await MembershipTestContext.BefriendAsync(db, members[0].LegacyUserId, members[1].LegacyUserId);
		}

		return (members, await ChatOfAsync(context, db, members));
	}

	private static async Task<ChatEntity> ChatOfAsync(MembershipTestContext context, AppDbContext db, TestMember[] members)
	{
		int[] ids = [.. members.Select(m => m.LegacyUserId)];
		ChatEntity chat = await MembershipTestContext.CreateLegacyChatAsync(db, ids.Length == 2 ? null : "Group", ids);
		await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync();
		await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, ids);
		await tx.CommitAsync();
		return chat;
	}

	private static async Task<List<string>> SendManyAsync(
		MembershipTestContext context, AppDbContext db, TestMember sender, ChatEntity chat, int count, string text = "text")
	{
		List<string> ids = [];
		for (int i = 0; i < count; i++)
		{
			ids.Add((await SendAsync(context, db, sender, chat.Id, text)).Message.MessageId);
			db.ChangeTracker.Clear();
		}

		return ids;
	}

	private static async Task ReceivedAsync(MembershipTestContext context, AppDbContext db, TestMember member, ChatEntity chat, string messageId)
	{
		string chatId = chat.Id.ToString();
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking()
			.SingleAsync(m => m.ChatId == chatId && m.AccountId == member.Account.Id && m.State == SyncMembershipState.Active);
		SyncResult<Services.Statuses.Models.ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			member.Principal,
			new ReceiptRequest(
				SyncProtocol.Version,
				new OperationIdentity(new DeviceContext(member.Account.Id, member.Device.Id, member.Instance.Id), $"rcpt-{Guid.NewGuid():N}"),
				new MembershipScope(chatId, stint.Id, stint.RightsVersion.ToString()), messageId, ReceiptKind.Received, null));
		Assert.Equal(ReceiptDisposition.Applied, result.Value!.Result.Disposition);
		db.ChangeTracker.Clear();
	}

	private sealed record View(SyncHandshakeResponse Handshake, SyncBoundary Boundary, Surface Read)
	{
		public SyncPageRequest Request(string? cursor, string? applied = null) =>
			new(SyncProtocol.Version, Handshake.SyncSessionId, Boundary, cursor, SyncProtocol.MaxPageItems, applied);
	}

	private static async Task<View> HistoryOfAsync(MembershipTestContext context, AppDbContext db, TestMember member, ChatEntity chat)
	{
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, member, $"conn-{Guid.NewGuid():N}");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, member, handshake), b => b.Scope!.ChatId == chat.Id.ToString());
		return new View(handshake, boundary, (read, request) => context.SyncPages(read).ReadHistoryAsync(member.Principal, request));
	}

	private static async Task<SyncPage> PageAsync(MembershipTestContext context, View view, string? cursor, string? applied = null)
	{
		await using AppDbContext db = context.CreateContext();
		SyncResult<SyncPage> result = await view.Read(db, view.Request(cursor, applied));
		Assert.Null(result.Failure);
		SyncPage page = result.Value!;
		Assert.True(page.Changes.Count <= SyncProtocol.MaxPageItems, $"The page holds {page.Changes.Count} changes.");
		int bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(page, SyncJson));
		Assert.True(bytes <= SyncProtocol.MaxPageBytes, $"The page holds {bytes} bytes.");
		Assert.Equal(page.NextCursor is null, page.Complete);
		return page;
	}

	private static string[] EventsOf(SyncPage page) => [.. page.Changes.Select(c => c.EventId)];

	/// <summary>
	/// Reads to the end from a cursor, repeating every page as a device that lost the answer does. Nothing
	/// may come twice.
	/// </summary>
	private static async Task<List<SyncPage>> WalkAsync(
		MembershipTestContext context, View view, string? cursor = null, string? applied = null, Func<int, Task>? between = null)
	{
		List<SyncPage> pages = [];
		do
		{
			SyncPage page = await PageAsync(context, view, cursor, applied);
			if (cursor is not null)
			{
				SyncPage again = await PageAsync(context, view, cursor, applied);
				Assert.Equal(EventsOf(page), EventsOf(again));
				Assert.Equal((page.NextCursor, page.Complete, page.AppliedThrough), (again.NextCursor, again.Complete, again.AppliedThrough));
			}

			pages.Add(page);
			cursor = page.NextCursor;
			Assert.True(pages.Count < 100, "The enumeration does not end.");
			if (between is not null)
			{
				await between(pages.Count);
			}
		}
		while (cursor is not null);

		string[] events = [.. pages.SelectMany(p => p.Changes).Select(c => $"{c.EventId}@{c.Position.Sequence}")];
		Assert.Equal(events.Length, events.Distinct(StringComparer.Ordinal).Count());
		return pages;
	}

	private static string[] MessagesOf(IEnumerable<SyncPage> pages) =>
		[.. pages.SelectMany(p => p.Changes).Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId)];

	private static int CountOf(IEnumerable<SyncPage> pages, ChangeKind kind) => pages.SelectMany(p => p.Changes).Count(c => c.Kind == kind);

	private static void AssertOneClosingPart(List<SyncPage> pages, View view, int events)
	{
		Assert.Equal(1, CountOf(pages, ChangeKind.Membership));
		Assert.Equal(1, CountOf(pages, ChangeKind.Unread));
		Assert.Equal(1, CountOf(pages, ChangeKind.Chat));
		Assert.Equal(events, CountOf(pages, ChangeKind.MembershipEvent));
		Assert.Equal(view.Boundary.Through, pages[^1].AppliedThrough);
		Assert.All(pages.SkipLast(1), p => Assert.Equal("0", p.AppliedThrough.Sequence));
	}

	[Theory]
	[InlineData(93, new[] { 99 })]
	[InlineData(94, new[] { 100 })]
	[InlineData(95, new[] { 100, 1 })]
	[InlineData(99, new[] { 100, 5 })]
	[InlineData(100, new[] { 100, 6 })]
	[InlineData(101, new[] { 100, 7 })]
	public async Task History_WithItsClosingPart_FillsPagesToTheLimitAndNoFurther(int messages, int[] sizes)
	{
		// The author of messages nobody confirmed: one change each, and a closing part of one membership, one
		// unread, three events and one chat.
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember[] members, ChatEntity chat) = await ChatOfAsync(context, db, 3);
		List<string> sent = await SendManyAsync(context, db, members[0], chat, messages);

		View view = await HistoryOfAsync(context, db, members[0], chat);
		List<SyncPage> pages = await WalkAsync(context, view);

		Assert.Equal(sizes, pages.Select(p => p.Changes.Count));
		Assert.Equal(sent, MessagesOf(pages));
		AssertOneClosingPart(pages, view, events: 3);
	}

	[Theory]
	[InlineData(2, 25, false)]
	[InlineData(2, 49, false)]
	[InlineData(4, 25, false)]
	[InlineData(4, 33, false)]
	[InlineData(4, 25, true)]
	[InlineData(4, 33, true)]
	[InlineData(12, 25, false)]
	[InlineData(12, 25, true)]
	public async Task FirstHistory_OfAGroupThatReadsEverything_IsWhole(int size, int messages, bool removed)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember[] members, ChatEntity chat) = await ChatOfAsync(context, db, size);
		List<string> sent = await SendManyAsync(context, db, members[0], chat, messages);
		foreach (string message in sent)
		{
			// The reading device is new and has confirmed nothing.
			foreach (TestMember member in members[1..^1])
			{
				await ReceivedAsync(context, db, member, chat, message);
			}
		}

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		if (removed)
		{
			Assert.True((await context.Membership(db).RemoveMemberAsync(members[0].Principal, chat.Id, members[^1].LegacyUserId)).IsSuccess);
		}

		View view = await HistoryOfAsync(context, db, members[^1], chat);
		List<SyncPage> pages = await WalkAsync(context, view);

		Assert.Equal(sent, MessagesOf(pages));
		// Everybody but the author, the reader's own unread mark included.
		Assert.Equal(messages * (size - 1), CountOf(pages, ChangeKind.RecipientState));
		AssertOneClosingPart(pages, view, events: size + (removed ? 1 : 0));
	}

	/// <summary>The state a server that closed a full page too large left behind: the device repeats this cursor for ever.</summary>
	[Fact]
	public async Task ACursorIssuedWithATooLargeLastPage_ContinuesAfterTheUpdate()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember[] members, ChatEntity chat) = await ChatOfAsync(context, db, 3);
		List<string> sent = await SendManyAsync(context, db, members[0], chat, 199);
		View view = await HistoryOfAsync(context, db, members[0], chat);
		SyncPage first = await PageAsync(context, view, null);
		string stuck = first.NextCursor!;
		await db.SyncCursors.Where(c => c.Id == stuck).ExecuteUpdateAsync(u => u
			.SetProperty(c => c.IssuedThroughSequence, c => c.UpperBoundSequence)
			.SetProperty(c => c.IsTerminal, true));

		List<SyncPage> rest = await WalkAsync(context, view, stuck);

		Assert.Equal([100, 5], rest.Select(p => p.Changes.Count));
		Assert.Equal(sent, MessagesOf([first, .. rest]));
		AssertOneClosingPart([first, .. rest], view, events: 3);
	}

	[Fact]
	public async Task ARetriedPage_ThatNoLongerFits_IsAnsweredAnew()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember[] members, ChatEntity chat) = await ChatOfAsync(context, db, 3);
		List<string> sent = await SendManyAsync(context, db, members[0], chat, 194);
		View view = await HistoryOfAsync(context, db, members[0], chat);
		SyncPage first = await PageAsync(context, view, null);
		SyncPage lost = await PageAsync(context, view, first.NextCursor);
		Assert.Equal(100, lost.Changes.Count);
		Assert.True(lost.Complete);

		await ReceivedAsync(context, db, members[2], chat, sent[150]);

		List<SyncPage> rest = await WalkAsync(context, view, first.NextCursor);
		Assert.Equal([100, 1], rest.Select(p => p.Changes.Count));
		Assert.Equal(sent, MessagesOf([first, .. rest]));
		Assert.Equal(1, CountOf(rest, ChangeKind.RecipientState));
		AssertOneClosingPart([first, .. rest], view, events: 3);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AMessageWithMoreStatusesThanAPageHolds_IsContinued(bool removed)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember[] members, ChatEntity chat) = await ChatOfAsync(context, db, 224);
		List<string> sent = await SendManyAsync(context, db, members[0], chat, 3);
		TestMember reader = members[1];
		TestMember late = members[2];
		foreach (TestMember member in members[3..])
		{
			await ReceivedAsync(context, db, member, chat, sent[1]);
		}

		await ReceivedAsync(context, db, reader, chat, sent[1]);
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		if (removed)
		{
			Assert.True((await context.Membership(db).RemoveMemberAsync(members[0].Principal, chat.Id, reader.LegacyUserId)).IsSuccess);
		}

		View view = await HistoryOfAsync(context, db, reader, chat);
		// Somebody reports while the device is between two pages of that message.
		List<SyncPage> pages = await WalkAsync(context, view, between: read =>
			read == 2 ? ReceivedAsync(context, db, late, chat, sent[1]) : Task.CompletedTask);

		Assert.Equal(sent, MessagesOf(pages));
		string[] people = [.. pages.SelectMany(p => p.Changes).Where(c => c.RecipientState?.MessageId == sent[1]).Select(c => c.RecipientState!.RecipientAccountContextId)];
		Assert.Equal(people.Length, people.Distinct().Count());
		Assert.Empty(members[3..].Append(reader).Select(m => m.Account.Id).Except(people));
		Assert.Equal(1, CountOf(pages, ChangeKind.DeviceState));
		AssertOneClosingPart(pages, view, events: 224 + (removed ? 1 : 0));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AClosingPartLargerThanAPage_IsContinued(bool archive)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await MembershipTestContext.BefriendAsync(db, group.Founder.LegacyUserId, group.Third.LegacyUserId);
		List<string> sent = await SendManyAsync(context, db, group.Founder, group.Chat, 2);
		for (int i = 0; i < 60; i++)
		{
			context.Clock.Advance(TimeSpan.FromSeconds(1));
			Assert.True((await context.Membership(db).RemoveMemberAsync(group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
			context.Clock.Advance(TimeSpan.FromSeconds(1));
			Assert.True((await context.Membership(db).AddMembersAsync(group.Founder.Principal, group.Chat.Id, [group.Third.LegacyUserId], null)).IsSuccess);
			db.ChangeTracker.Clear();
		}

		context.Clock.Advance(TimeSpan.FromSeconds(1));
		if (archive)
		{
			Assert.True((await context.Membership(db).RemoveMemberAsync(group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);
		}

		View view = await HistoryOfAsync(context, db, group.Second, group.Chat);
		List<SyncPage> pages = await WalkAsync(context, view);

		Assert.Equal(sent, MessagesOf(pages));
		AssertOneClosingPart(pages, view, events: 123 + (archive ? 1 : 0));
	}

	[Fact]
	public async Task TheByteLimit_HoldsTogetherWithTheClosingPart()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember[] members, ChatEntity chat) = await ChatOfAsync(context, db, 3);
		List<string> sent = await SendManyAsync(context, db, members[0], chat, 90, new string('x', 8_000));

		View view = await HistoryOfAsync(context, db, members[1], chat);
		List<SyncPage> pages = await WalkAsync(context, view);

		Assert.True(pages.Count > 1);
		Assert.Equal(sent, MessagesOf(pages));
		AssertOneClosingPart(pages, view, events: 3);
	}

	[Fact]
	public async Task DeltaAndCatalog_KeepTheLimitToo()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember[] members, ChatEntity chat) = await ChatOfAsync(context, db, 3);
		for (int i = 0; i < 101; i++)
		{
			await ChatOfAsync(context, db, members);
			db.ChangeTracker.Clear();
		}

		View history = await HistoryOfAsync(context, db, members[1], chat);
		List<string> sent = await SendManyAsync(context, db, members[0], chat, 101);

		View delta = history with { Read = (read, request) => context.SyncPages(read).ReadDeltaAsync(members[1].Principal, request) };
		Assert.Equal(sent, MessagesOf(await WalkAsync(context, delta, applied: history.Boundary.Through.Sequence)));

		View catalog = history with
		{
			Boundary = history.Handshake.CatalogBoundary,
			Read = (read, request) => context.SyncPages(read).ReadCatalogAsync(members[1].Principal, request),
		};
		List<SyncPage> chats = await WalkAsync(context, catalog);
		Assert.Equal([100, 2], chats.Select(p => p.Changes.Count));
		Assert.Equal(102, chats.SelectMany(p => p.Changes).Select(c => c.Chat!.ChatId).Distinct().Count());
	}
}
