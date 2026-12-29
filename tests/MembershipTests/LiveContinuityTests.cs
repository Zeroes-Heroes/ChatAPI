using System.Text.Json;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Delivery.Models;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// What a connected device can apply from live events alone: statuses, its own unread counter, and the
/// positions of the shared chat stream that carry nothing for it.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class LiveContinuityTests(DatabaseFixture fixture)
{
	private static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	private static async Task<SyncMembershipEntity> StintAsync(AppDbContext db, TestMember member, int legacyChatId)
	{
		string chatId = legacyChatId.ToString();
		return await db.SyncMemberships.AsNoTracking()
			.SingleAsync(m => m.ChatId == chatId && m.AccountId == member.Account.Id && m.State == SyncMembershipState.Active);
	}

	private static async Task ReportAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, Accepted message, ReceiptKind kind)
	{
		SyncMembershipEntity stint = await StintAsync(db, member, int.Parse(message.Message.ChatId));
		SeenObservation? observation = kind == ReceiptKind.Seen
			? new(Services.Sessions.RfcTimestamp.Format(context.Clock.GetUtcNow().UtcDateTime), WasOffline: true, null, null)
			: null;
		SyncResult<Services.Statuses.Models.ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			member.Principal,
			new ReceiptRequest(
				SyncProtocol.Version,
				new OperationIdentity(new DeviceContext(member.Account.Id, member.Device.Id, member.Instance.Id), $"rcpt-{Guid.NewGuid():N}"),
				new MembershipScope(stint.ChatId, stint.Id, stint.RightsVersion.ToString()),
				message.Message.MessageId, kind, observation),
			receiptConnectionId: "conn-continuity");
		Assert.Equal(ReceiptDisposition.Applied, result.Value!.Result.Disposition);
	}

	/// <summary>Delivers every task of the chat in the order it was queued.</summary>
	private static async Task DeliverAllAsync(MembershipTestContext context, int legacyChatId, long afterPosition = 0)
	{
		string chatId = legacyChatId.ToString();
		await using AppDbContext db = context.CreateContext();
		context.Hub.Sent.Clear();
		foreach (SyncOutboxEntity row in await db.SyncOutbox.AsNoTracking()
			.Where(o => o.ChatId == chatId && o.ChangeSequence > afterPosition).OrderBy(o => o.Id).ToListAsync())
		{
			Assert.False((await context.Delivery(db).DeliverAsync(new DeliveryTask(
				SyncProtocol.Version, row.Id, row.ChatId, row.MessageId, row.ChangeSequence.ToString(),
				DeliveryEventId.ForChatChange(row.ChatId, row.ChangeSequence)))).IsUnprocessable);
		}
	}

	private static LiveEvent EventOf(SentEvent sent) =>
		JsonSerializer.Deserialize<LiveEvent>(Assert.IsType<string>(sent.Payload), SyncJson)!;

	/// <summary>Everything sent to this one copy, in order.</summary>
	private static LiveEvent[] EventsTo(MembershipTestContext context, TestMember member) =>
		[.. context.Hub.Sent
			.Where(s => s.Audience.Single() == $"session:{member.Session.Id}" || s.Audience.Single() == $"sync-instance:{member.Instance.Id}")
			.Select(EventOf)];

	private static long PositionOf(LiveEvent live) => long.Parse(live.Change.Position.Sequence);

	private static bool Continues(LiveEvent live, long applied) =>
		PositionOf(live) == applied + 1
		|| (live.ContinuesFromSequence is string from && long.Parse(from) <= applied && applied < PositionOf(live));

	/// <summary>Applies the events as the client does and returns the position reached; a gap fails the test.</summary>
	private static long Apply(IEnumerable<LiveEvent> events, long applied)
	{
		foreach (LiveEvent live in events.Where(e => PositionOf(e) > applied))
		{
			Assert.True(Continues(live, applied),
				$"{live.Change.Kind} at {PositionOf(live)} continues from {live.ContinuesFromSequence}, applied is {applied}");
			applied = PositionOf(live);
		}

		return applied;
	}

	[Fact]
	public async Task MessagesStatusesAndUnread_ContinueOneAnother_OnEveryDevice_AndTheCheckAgrees()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember tablet = await context.AddDeviceAsync(db, group.Second);
		TestMember[] copies = [group.Founder, group.Second, tablet, group.Third];
		Dictionary<TestMember, (string Connection, SyncHandshakeResponse Handshake, SyncBoundary Boundary)> sessions = [];
		foreach (TestMember copy in copies)
		{
			string connection = $"conn-{Guid.NewGuid():N}";
			SyncHandshakeResponse handshake = await HandshakeAsync(context, db, copy, connection);
			sessions[copy] = (connection, handshake, Assert.Single(
				await AllBoundariesAsync(context, db, copy, handshake), b => b.Scope!.ChatId == group.Chat.Id.ToString()));
		}

		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "one");
		await ReportAsync(context, db, group.Second, first, ReceiptKind.Received);
		await ReportAsync(context, db, group.Second, first, ReceiptKind.Seen);
		await ReportAsync(context, db, group.Third, first, ReceiptKind.Received);
		await SendAsync(context, db, group.Third, group.Chat.Id, "two");
		await SendAsync(context, db, group.Founder, group.Chat.Id, "three");

		await DeliverAllAsync(context, group.Chat.Id);

		foreach (TestMember copy in copies)
		{
			(string connection, SyncHandshakeResponse handshake, SyncBoundary boundary) = sessions[copy];
			long applied = Apply(EventsTo(context, copy), long.Parse(boundary.Through.Sequence));

			StreamPosition reached = boundary.Through with { Sequence = applied.ToString() };
			SyncResult<SyncPositionBatchResult> check = await context.SyncSessions(db).ExchangePositionsAsync(
				copy.Principal, connection,
				new SyncPositionBatch(
					SyncProtocol.Version, handshake.SyncSessionId, connection, handshake.RightsVersion,
					"exchange-check", PositionExchangeKind.Check, 0, [reached], true));
			Assert.Null(check.Failure);
			Assert.Equal(reached, Assert.Single(check.Value!.ServerPositions));
		}
	}

	[Theory]
	[InlineData(false, false, JsonValueKind.True)]
	[InlineData(true, false, JsonValueKind.False)]
	[InlineData(true, true, JsonValueKind.Null)]
	public async Task Check_ReportsWhetherOnlyMembershipChanged(bool sendMessage, bool prune, JsonValueKind expected)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string chatId = group.Chat.Id.ToString();
		string connection = $"conn-{Guid.NewGuid():N}";
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, connection);
		StreamPosition submitted = Assert.Single(
			await AllBoundariesAsync(context, db, group.Second, handshake), b => b.Scope!.ChatId == chatId).Through;

		if (sendMessage)
		{
			Accepted message = await SendAsync(context, db, group.Second, group.Chat.Id, "before removal");
			if (prune)
			{
				long through = long.Parse(message.Message.ChangeSequence);
				await db.SyncChatChanges.Where(e => e.ChatId == chatId && e.ChangeSequence <= through).ExecuteDeleteAsync();
				await db.SyncChatSequenceCounters.Where(c => c.ChatId == chatId)
					.ExecuteUpdateAsync(u => u.SetProperty(c => c.PrunedThroughChangeSequence, through));
			}
		}

		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		SyncResult<SyncPositionBatchResult> check = await context.SyncSessions(db).ExchangePositionsAsync(
			group.Second.Principal, connection,
			new SyncPositionBatch(
				SyncProtocol.Version, handshake.SyncSessionId, connection, handshake.RightsVersion,
				"exchange-check", PositionExchangeKind.Check, 0, [submitted], true));
		Assert.Null(check.Failure);
		Assert.True(long.Parse(Assert.Single(check.Value!.ServerPositions).Sequence) > long.Parse(submitted.Sequence));
		JsonElement result = JsonSerializer.SerializeToElement(check.Value, SyncJson);
		Assert.True(result.TryGetProperty("checkGaps", out JsonElement gaps));
		JsonElement gap = Assert.Single(gaps.EnumerateArray());
		Assert.Equal(chatId, gap.GetProperty("chatId").GetString());
		Assert.Equal(submitted.MembershipId, gap.GetProperty("membershipId").GetString());
		Assert.Equal(expected, gap.GetProperty("membershipOnly").ValueKind);
	}

	[Fact]
	public async Task AReadOnOneDevice_MovesTheCounterOnThatPersonsDevices_AndOnNobodyElses()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember tablet = await context.AddDeviceAsync(db, group.Second);
		Accepted message = await SendAsync(context, db, group.Founder, group.Chat.Id, "read me");

		await ReportAsync(context, db, group.Second, message, ReceiptKind.Seen);
		await DeliverAllAsync(context, group.Chat.Id, afterPosition: long.Parse(message.Message.ChangeSequence));

		SentEvent[] counters = [.. context.Hub.Sent.Where(s => EventOf(s).Change.Kind == ChangeKind.Unread)];
		Assert.Equal(
			new[] { $"session:{group.Second.Session.Id}", $"session:{tablet.Session.Id}" }.Order(StringComparer.Ordinal),
			counters.Select(s => s.Audience.Single()).Order(StringComparer.Ordinal));
		Assert.All(counters, s =>
		{
			UnreadState unread = EventOf(s).Change.Unread!;
			Assert.Equal(group.Second.Account.Id, unread.AccountContextId);
			Assert.Equal("0", unread.Count);
		});
	}

	[Fact]
	public async Task AMessage_BringsEachRecipientItsOwnCounter_RightAfterIt()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "count me");

		await DeliverAllAsync(context, group.Chat.Id);

		foreach (TestMember recipient in new[] { group.Second, group.Third })
		{
			LiveEvent[] events = EventsTo(context, recipient);
			Assert.Equal([ChangeKind.Message, ChangeKind.Unread], events.Select(e => e.Change.Kind));
			Assert.Equal(recipient.Account.Id, events[1].Change.Unread!.AccountContextId);
			Assert.Equal("1", events[1].Change.Unread!.Count);
		}

		Assert.Equal([ChangeKind.Message], EventsTo(context, group.Founder).Select(e => e.Change.Kind));
	}

	[Fact]
	public async Task AMembershipChange_WithoutALiveEvent_StaysAGap()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted before = await SendAsync(context, db, group.Founder, group.Chat.Id, "before");
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		Accepted after = await SendAsync(context, db, group.Founder, group.Chat.Id, "after");

		await DeliverAllAsync(context, group.Chat.Id);

		LiveEvent[] events = EventsTo(context, group.Second);
		LiveEvent next = Assert.Single(events, e => e.Change.Message?.Message.MessageId == after.Message.MessageId);
		long applied = events.Where(e => PositionOf(e) < PositionOf(next)).Max(PositionOf);
		Assert.True(applied >= long.Parse(before.Message.ChangeSequence));
		Assert.False(Continues(next, applied));
	}

	[Fact]
	public async Task APrunedPosition_IsNeverSkipped()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "one");
		Accepted second = await SendAsync(context, db, group.Founder, group.Chat.Id, "two");
		string chatId = group.Chat.Id.ToString();

		await DeliverAllAsync(context, group.Chat.Id);
		Assert.Equal(first.Message.ChangeSequence, EventsTo(context, group.Founder).Last().ContinuesFromSequence);

		long pruned = long.Parse(second.Message.ChangeSequence) - 1;
		await db.SyncChatSequenceCounters.Where(c => c.ChatId == chatId)
			.ExecuteUpdateAsync(u => u.SetProperty(c => c.PrunedThroughChangeSequence, pruned));

		await DeliverAllAsync(context, group.Chat.Id);
		Assert.Equal(pruned.ToString(), EventsTo(context, group.Founder).Last().ContinuesFromSequence);
	}

	[Theory]
	[InlineData(2, 2)]
	[InlineData(26, 1)]
	public async Task AnOwnSend_MakesItsSeenMarksLive_ButNotAWholeHistoryOfThem(int unread, int live)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string last = string.Empty;
		for (int i = 0; i < unread; i++)
		{
			last = (await SendAsync(context, db, group.Founder, group.Chat.Id, $"message {i}")).Message.MessageId;
		}

		await SendAsync(context, db, group.Second, group.Chat.Id, "reply");

		string chatId = group.Chat.Id.ToString();
		List<SyncOutboxEntity> marks = await db.SyncOutbox.AsNoTracking()
			.Where(o => o.ChatId == chatId && o.ChangeKind == SyncChangeKind.RecipientState).OrderBy(o => o.Id).ToListAsync();
		Assert.Equal(live, marks.Count);
		Assert.Equal(last, marks[^1].MessageId);
		Assert.All(marks, m => Assert.Equal(group.Second.Account.Id, m.SecondaryId));
	}
}
