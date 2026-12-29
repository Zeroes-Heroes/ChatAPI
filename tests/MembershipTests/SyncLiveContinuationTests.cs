using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Membership.Models;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// What one unchanged connection is told about messages accepted after its handshake: the ranges that
/// permit them and the delta that reaches them.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SyncLiveContinuationTests(DatabaseFixture fixture)
{
	private static async Task<SyncBoundary> BoundaryAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, SyncHandshakeResponse handshake, int legacyChatId) =>
		Assert.Single(
			await AllBoundariesAsync(context, db, member, handshake), b => b.Scope!.ChatId == legacyChatId.ToString());

	private static async Task<IReadOnlyList<HistoryRange>> RangesAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, SyncHandshakeResponse handshake, SyncBoundary boundary)
	{
		SyncResult<SyncPage> page = await context.SyncPages(db).ReadHistoryAsync(
			member.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 100));
		Assert.Null(page.Failure);
		return Assert.Single(page.Value!.Changes, c => c.Kind == ChangeKind.Membership).Membership!.AllowedRanges;
	}

	private static bool Covers(IEnumerable<HistoryRange> ranges, Accepted message)
	{
		long sequence = long.Parse(message.Message.MessageSequence);
		return ranges.Any(r => long.Parse(r.FromMessageSequence) <= sequence && sequence <= long.Parse(r.ThroughMessageSequence));
	}

	[Fact]
	public async Task OpenGrant_PermitsMessagesAcceptedAfterTheHandshake()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted before = await SendAsync(context, db, group.Founder, group.Chat.Id, "before the handshake");

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-{Guid.NewGuid():N}");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Second, handshake, group.Chat.Id);
		IReadOnlyList<HistoryRange> ranges = await RangesAsync(context, db, group.Second, handshake, boundary);

		Accepted after = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the handshake");

		Assert.True(Covers(ranges, before));
		Assert.True(Covers(ranges, after), $"ranges {string.Join(", ", ranges)} do not cover message {after.Message.MessageSequence}");
	}

	[Fact]
	public async Task OpenGrant_OfAnEmptyChat_PermitsItsFirstMessage()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-{Guid.NewGuid():N}");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Second, handshake, group.Chat.Id);
		IReadOnlyList<HistoryRange> ranges = await RangesAsync(context, db, group.Second, handshake, boundary);

		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "the first message");

		Assert.True(Covers(ranges, first), $"{ranges.Count} ranges do not cover message {first.Message.MessageSequence}");
	}

	[Fact]
	public async Task Delta_OnOneConnection_ReachesEveryMessageAcceptedAfterTheHandshake()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id, "before the handshake");

		string connection = $"conn-{Guid.NewGuid():N}";
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, connection);
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Second, handshake, group.Chat.Id);

		string first = (await SendAsync(context, db, group.Founder, group.Chat.Id, "one")).Message.MessageId;
		string second = (await SendAsync(context, db, group.Third, group.Chat.Id, "two")).Message.MessageId;

		// The periodic check of this same connection is what tells the device it is behind.
		SyncResult<SyncPositionBatchResult> check = await context.SyncSessions(db).ExchangePositionsAsync(
			group.Second.Principal, connection,
			new SyncPositionBatch(
				SyncProtocol.Version, handshake.SyncSessionId, connection, handshake.RightsVersion,
				"exchange-check", PositionExchangeKind.Check, 0, [boundary.Through], true));
		Assert.Null(check.Failure);
		StreamPosition server = Assert.Single(check.Value!.ServerPositions);
		Assert.True(long.Parse(server.Sequence) > long.Parse(boundary.Through.Sequence));

		SyncResult<SyncPage> page = await context.SyncPages(db).ReadDeltaAsync(
			group.Second.Principal, new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 100, boundary.Through.Sequence));

		Assert.Null(page.Failure);
		Assert.True(page.Value!.Complete);
		Assert.Equal(server.Sequence, page.Value.AppliedThrough.Sequence);
		Assert.Equal(
			[first, second],
			page.Value.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId).TakeLast(2));
	}

	private static Task<SyncResult<SyncPage>> DeltaAsync(
		MembershipTestContext context, AppDbContext db, TestMember member, SyncHandshakeResponse handshake,
		SyncBoundary boundary, string appliedThrough, string? cursor = null, int limit = 100) =>
		context.SyncPages(db).ReadDeltaAsync(
			member.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, cursor, limit, appliedThrough));

	[Fact]
	public async Task Delta_PastTheHandshake_PagesWithoutSkippingWhileMessagesKeepArriving()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-{Guid.NewGuid():N}");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Second, handshake, group.Chat.Id);

		List<string> sent = [];
		for (int i = 0; i < 3; i++)
		{
			sent.Add((await SendAsync(context, db, group.Founder, group.Chat.Id, $"message {i}")).Message.MessageId);
		}

		List<string> received = [];
		string applied = boundary.Through.Sequence;
		string? cursor = null;
		bool late = false;
		do
		{
			SyncResult<SyncPage> page = await DeltaAsync(context, db, group.Second, handshake, boundary, applied, cursor, limit: 2);
			Assert.Null(page.Failure);
			Assert.Equal(boundary, page.Value!.Boundary);
			received.AddRange(page.Value.Changes.Where(c => c.Kind == ChangeKind.Message).Select(c => c.Message!.Message.MessageId));
			applied = page.Value.AppliedThrough.Sequence;
			cursor = page.Value.NextCursor;
			if (!late)
			{
				late = true;
				sent.Add((await SendAsync(context, db, group.Third, group.Chat.Id, "during the read")).Message.MessageId);
			}
		}
		while (cursor is not null);

		// The read ends where its first page fixed it; the next one continues from there.
		Assert.Equal(sent.Take(3), received);
		SyncResult<SyncPage> next = await DeltaAsync(context, db, group.Second, handshake, boundary, applied);
		Assert.Equal(sent[3], Assert.Single(next.Value!.Changes, c => c.Kind == ChangeKind.Message).Message!.Message.MessageId);
		applied = next.Value.AppliedThrough.Sequence;

		SyncResult<SyncPage> nothingNew = await DeltaAsync(context, db, group.Second, handshake, boundary, applied);
		Assert.True(nothingNew.Value!.Complete);
		Assert.Empty(nothingNew.Value.Changes);
		Assert.Equal(applied, nothingNew.Value.AppliedThrough.Sequence);

		Assert.Equal(SyncErrorCode.CursorInvalid,
			(await DeltaAsync(context, db, group.Second, handshake, boundary, (long.Parse(applied) + 1).ToString())).Failure!.Code);
	}

	[Fact]
	public async Task Delta_PastTheHandshake_NeverReachesPastTheEndOfAStint()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string allowed = (await SendAsync(context, db, group.Founder, group.Chat.Id, "while a member")).Message.MessageId;
		SyncHandshakeResponse before = await HandshakeAsync(context, db, group.Second, $"conn-{Guid.NewGuid():N}");
		SyncBoundary open = await BoundaryAsync(context, db, group.Second, before, group.Chat.Id);

		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);
		Accepted afterwards = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the removal");

		Assert.Equal(SyncErrorCode.RightsChanged,
			(await DeltaAsync(context, db, group.Second, before, open, open.Through.Sequence)).Failure!.Code);

		SyncHandshakeResponse archived = await HandshakeAsync(context, db, group.Second, $"conn-{Guid.NewGuid():N}");
		SyncBoundary frozen = await BoundaryAsync(context, db, group.Second, archived, group.Chat.Id);
		SyncResult<SyncPage> page = await DeltaAsync(context, db, group.Second, archived, frozen, "0");

		Assert.Null(page.Failure);
		Assert.Equal(frozen.Through.Sequence, page.Value!.AppliedThrough.Sequence);
		Assert.Equal(allowed, Assert.Single(page.Value.Changes, c => c.Kind == ChangeKind.Message).Message!.Message.MessageId);
		IReadOnlyList<HistoryRange> ranges = await RangesAsync(context, db, group.Second, archived, frozen);
		Assert.NotEmpty(ranges);
		Assert.All(ranges, r => Assert.NotNull(r.FrozenAtChangeSequence));
		Assert.False(Covers(ranges, afterwards));

		// A rejoin opens its own stint; what was sent in between stays outside every range of both.
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Second.LegacyUserId], null)).IsSuccess);
		Accepted rejoined = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the rejoin");
		SyncHandshakeResponse again = await HandshakeAsync(context, db, group.Second, $"conn-{Guid.NewGuid():N}");
		List<HistoryRange> all = [];
		foreach (SyncBoundary boundary in (await AllBoundariesAsync(context, db, group.Second, again))
			.Where(b => b.Scope!.ChatId == group.Chat.Id.ToString()))
		{
			all.AddRange(await RangesAsync(context, db, group.Second, again, boundary));
		}

		Assert.True(Covers(all, rejoined));
		Assert.False(Covers(all, afterwards));
	}

	[Fact]
	public async Task AppliedThrough_IsRefusedAnywhereButAChatDelta()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, group.Second, $"conn-{Guid.NewGuid():N}");
		SyncBoundary boundary = await BoundaryAsync(context, db, group.Second, handshake, group.Chat.Id);
		SyncPageRequest chat = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 100, "0");
		SyncPageRequest catalog = chat with { Boundary = handshake.CatalogBoundary };

		Assert.Equal(SyncErrorCode.InvalidRequest, (await context.SyncPages(db).ReadHistoryAsync(group.Second.Principal, chat)).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest, (await context.SyncPages(db).ReadCatalogAsync(group.Second.Principal, catalog)).Failure!.Code);
		Assert.Equal(SyncErrorCode.InvalidRequest, (await context.SyncPages(db).ReadDeltaAsync(group.Second.Principal, catalog)).Failure!.Code);
		foreach (string malformed in new[] { "", "-1", "01", "9223372036854775808" })
		{
			Assert.Equal(SyncErrorCode.InvalidRequest,
				(await DeltaAsync(context, db, group.Second, handshake, boundary, malformed)).Failure!.Code);
		}
	}
}
