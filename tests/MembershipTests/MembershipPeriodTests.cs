using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Membership.Interface;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// Which membership events and which members a stint may see: those of its own period, by the order the chat
/// lock gave the changes and not by the clocks that stamped them. A second <see cref="MembershipTestContext"/>
/// with its own clock stands in for a replica whose clock is off.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class MembershipPeriodTests(DatabaseFixture fixture)
{
	private MembershipTestContext ReplicaOf(MembershipTestContext context, int offsetSeconds) =>
		new(fixture, context.Clock.GetUtcNow() + TimeSpan.FromSeconds(offsetSeconds));

	/// <summary>The membership events a device that has applied nothing yet reads in the scope of one stint.</summary>
	internal static async Task<(string Subject, MembershipEventKind Kind)[]> EventsAsync(
		MembershipTestContext context, TestMember reader, int legacyChatId, SyncMembershipState state, bool delta)
	{
		await using AppDbContext db = context.CreateContext();
		string chatId = legacyChatId.ToString();
		string stintId = await db.SyncMemberships
			.Where(m => m.ChatId == chatId && m.AccountId == reader.Account.Id && m.State == state)
			.Select(m => m.Id).SingleAsync();
		SyncHandshakeResponse handshake = await HandshakeAsync(context, db, reader, $"conn-{Guid.NewGuid():N}");
		SyncBoundary boundary = Assert.Single(
			await AllBoundariesAsync(context, db, reader, handshake), b => b.Scope!.MembershipId == stintId);

		List<(string, MembershipEventKind)> events = [];
		string? cursor = null;
		do
		{
			SyncPageRequest request = new(SyncProtocol.Version, handshake.SyncSessionId, boundary, cursor, 50);
			SyncResult<SyncPage> page = delta
				? await context.SyncPages(db).ReadDeltaAsync(reader.Principal, request)
				: await context.SyncPages(db).ReadHistoryAsync(reader.Principal, request);
			Assert.Null(page.Failure);
			events.AddRange(page.Value!.Changes.Where(c => c.Kind == ChangeKind.MembershipEvent)
				.Select(c => (c.MembershipEvent!.SubjectAccountContextId, c.MembershipEvent.Kind)));
			cursor = page.Value.NextCursor;
		}
		while (cursor is not null);
		return [.. events];
	}

	[Theory]
	[InlineData(false, 0)]
	[InlineData(false, -60)]
	[InlineData(false, 60)]
	[InlineData(true, 0)]
	[InlineData(true, -60)]
	[InlineData(true, 60)]
	public async Task AnAddedMember_SeesTheEventsSinceItsAddition_AndNoneBefore(bool delta, int addingClockOffsetSeconds)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		Assert.True((await ReplicaOf(context, addingClockOffsetSeconds).Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		Assert.Equal(
			[(group.Outsider.Account.Id, MembershipEventKind.Added), (group.Second.Account.Id, MembershipEventKind.Removed)],
			await EventsAsync(context, group.Outsider, group.Chat.Id, SyncMembershipState.Active, delta));
	}

	[Theory]
	[InlineData(false, -60)]
	[InlineData(false, 60)]
	[InlineData(true, -60)]
	[InlineData(true, 60)]
	public async Task AnArchive_KeepsTheEventsUpToItsFreeze_AndNoneAfter(bool delta, int freezingClockOffsetSeconds)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);

		Assert.True((await ReplicaOf(context, freezingClockOffsetSeconds).Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		Assert.True((await context.Membership(db).LeaveAsync(group.Second.Principal, group.Chat.Id)).IsSuccess);

		(string Subject, MembershipEventKind Kind)[] seen =
			await EventsAsync(context, group.Third, group.Chat.Id, SyncMembershipState.Frozen, delta);

		Assert.Equal((group.Third.Account.Id, MembershipEventKind.Removed), seen[^1]);
		Assert.Equal(
			new[] { group.Founder, group.Second, group.Third, group.Outsider }.Select(m => m.Account.Id).Order(StringComparer.Ordinal),
			seen[..^1].Where(e => e.Kind == MembershipEventKind.Added).Select(e => e.Subject).Order(StringComparer.Ordinal));
		Assert.Equal(5, seen.Length);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task MembersAddedTogether_SeeEachOthersAddition(bool delta)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember another = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, group.Founder.LegacyUserId, another.LegacyUserId);

		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId, another.LegacyUserId])).IsSuccess);

		foreach (TestMember reader in new[] { group.Outsider, another })
		{
			Assert.Equal(
				new[] { group.Outsider.Account.Id, another.Account.Id }.Order(StringComparer.Ordinal),
				(await EventsAsync(context, reader, group.Chat.Id, SyncMembershipState.Active, delta))
					.Select(e => e.Subject).Order(StringComparer.Ordinal));
		}
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-120)]
	public async Task AStintWithoutARecordedStart_TakesItFromTheJournal(int addingClockOffsetSeconds)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await ReplicaOf(context, addingClockOffsetSeconds).Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);
		string chatId = group.Chat.Id.ToString();
		await db.SyncMemberships.Where(m => m.ChatId == chatId)
			.ExecuteUpdateAsync(set => set.SetProperty(m => m.StartedAtChangeSequence, (long?)null));

		foreach (bool delta in new[] { false, true })
		{
			Assert.Equal(
				[(group.Outsider.Account.Id, MembershipEventKind.Added)],
				await EventsAsync(context, group.Outsider, group.Chat.Id, SyncMembershipState.Active, delta));
		}
	}

	[Theory]
	[InlineData(-60)]
	[InlineData(60)]
	public async Task TheMemberListOfAnArchive_IsTheOneOfItsFreeze(int freezingClockOffsetSeconds)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Assert.True((await ReplicaOf(context, freezingClockOffsetSeconds).Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		Assert.True((await context.Membership(db).LeaveAsync(group.Second.Principal, group.Chat.Id)).IsSuccess);
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);

		ChatMembershipView archive =
			(await context.Membership(db).DescribeAsync(group.Third.Principal, [group.Chat.Id]))[group.Chat.Id];

		Assert.True(archive.IsArchived);
		Assert.Equal(
			new[] { group.Founder.LegacyUserId, group.Second.LegacyUserId }.Order(),
			archive.MemberLegacyUserIds.Order());
	}
}
