using System.Data.Common;
using System.Security.Claims;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Services.Contacts.Interface;
using Services.Contacts.Models;
using Services.Friendship.Models;
using Services.Hubs.Models;
using Services.Membership.Models;
using Services.Sync.Contracts;
using Services.Utilities;
using Services.Utilities.Statics;
using Xunit;

namespace MembershipTests;

/// <summary>
/// Stage 09 (plan/09-contacts-privacy.md): personal blocking/removal, the correspondence gate it closes
/// and the profile visibility it changes - over the REAL relation writer, the REAL access authority and
/// the REAL profile resolver against a real PostgreSQL. Only push delivery is a no-op sink (it leaves
/// the process).
/// </summary>
[Collection(DatabaseCollection.Name)]
public class PersonalRelationTests(DatabaseFixture fixture)
{
	private sealed class CancelAfterCommit(CancellationTokenSource request) : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
	{
		public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
			Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
		{
			request.Cancel();
			return Task.CompletedTask;
		}
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RequestCancelledOnCommit_DoesNotCancelTheBroadcast(bool membership)
	{
		MembershipTestContext context = new(fixture);
		await using var setup = context.CreateContext();
		var group = await SharedHistoryTests.Group.CreateAsync(context, setup);
		using var request = new CancellationTokenSource();
		await using var db = fixture.CreateContext(new CancelAfterCommit(request));
		if (membership)
			Assert.True((await context.Membership(db).LeaveAsync(group.Third.Principal, group.Chat.Id, request.Token)).IsSuccess);
		else
			Assert.True((await context.PersonalRelations(db).BlockAsync(group.Founder.Principal, group.Outsider.LegacyUserId, request.Token)).IsSuccess);

		Assert.True(request.IsCancellationRequested);
		Assert.NotEmpty(context.Hub.Sent);
	}

	[Fact]
	public async Task Blocking_StopsNewPersonalCorrespondence_ButKeepsTheHistoryReadableAndItsStatusTraffic()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		(TestMember a, TestMember b, ChatEntity chat) = await context.PersonalChatAsync(db);

		DateTime before = context.Clock.GetUtcNow().UtcDateTime;
		ChatAccess open = await context.Authority(db).GetAsync(a.Principal, chat.Id);
		Assert.True(open.CanSendNewMessages);
		Assert.False(open.PersonalCorrespondenceSuspended);

		context.Clock.Advance(TimeSpan.FromMinutes(5));
		Result<PersonalRelationChange> blocked = await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);
		Assert.True(blocked.IsSuccess);

		foreach (TestMember side in new[] { a, b })
		{
			ChatAccess access = await context.Authority(db).GetAsync(side.Principal, chat.Id);

			// The one thing a block closes.
			Assert.False(access.CanSendNewMessages);
			Assert.True(access.PersonalCorrespondenceSuspended);

			// ...and the things it must NOT close: the archive is not frozen, the chat stays readable and
			// the stint stays active, which is what keeps Seen/Received flowing for what already exists
			// ("Разрешените стари съобщения остават достъпни и продължават да получават статусни промени").
			Assert.Equal(ChatAccessState.Active, access.State);
			Assert.True(access.CanRead);
			Assert.True(access.CanSend);
			Assert.True(access.PermitsMessageAt(before));
		}
	}

	[Fact]
	public async Task Unblocking_RestoresNewCorrespondence_WithoutHavingStoredThePreviousStatus()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		(TestMember a, TestMember b, ChatEntity chat) = await context.PersonalChatAsync(db);

		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);
		Assert.False((await context.Authority(db).GetAsync(b.Principal, chat.Id)).CanSendNewMessages);

		await context.PersonalRelations(db).UnblockAsync(a.Principal, b.LegacyUserId);

		// The legacy Accepted row was never overwritten, so it simply applies again.
		Assert.True((await context.Authority(db).GetAsync(a.Principal, chat.Id)).CanSendNewMessages);
		Assert.True((await context.Authority(db).GetAsync(b.Principal, chat.Id)).CanSendNewMessages);
		Assert.Equal(FriendshipStatus.Accepted,
			(await db.Friendships.AsNoTracking().FirstAsync(f => f.SenderUserId == a.LegacyUserId && f.TargetUserId == b.LegacyUserId)).Status);
	}

	[Fact]
	public async Task RemovingAContact_SuspendsCorrespondence_AndLeavesThePersonAddableAgain()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		(TestMember a, TestMember b, ChatEntity chat) = await context.PersonalChatAsync(db);

		// Removal is available to EITHER party - b is the TARGET of the original request here, a is the
		// sender, and the legacy status endpoint only ever let the target act.
		Result<PersonalRelationChange> removed = await context.PersonalRelations(db).RemoveContactAsync(a.Principal, b.LegacyUserId);
		Assert.True(removed.IsSuccess);

		Assert.False((await context.Authority(db).GetAsync(a.Principal, chat.Id)).CanSendNewMessages);
		Assert.False((await context.Authority(db).GetAsync(b.Principal, chat.Id)).CanSendNewMessages);

		// Rejected is the legacy "no current contact, may be requested again" state.
		Assert.Equal(FriendshipStatus.Rejected,
			(await db.Friendships.AsNoTracking().FirstAsync(f => f.SenderUserId == a.LegacyUserId && f.TargetUserId == b.LegacyUserId)).Status);

		// ...and no block was created by a removal: removing is not blocking.
		PersonalBlockPair pair = await MembershipTestContext.Relations(db).BlocksBetweenAsync(a.LegacyUserId, b.LegacyUserId);
		Assert.False(pair.AnyBlock);
	}

	[Fact]
	public async Task PersonalBlock_LeavesASharedGroupCompletelyAlone()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		TestMember c = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);

		ChatEntity group = await MembershipTestContext.CreateLegacyChatAsync(db, "Trip", a.LegacyUserId, b.LegacyUserId, c.LegacyUserId);
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(group.Id, group.Name, [a.LegacyUserId, b.LegacyUserId, c.LegacyUserId]);
			await tx.CommitAsync();
		}

		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);

		// "Личното блокиране запазва активното участие и кореспонденцията в общи групи."
		foreach (TestMember side in new[] { a, b, c })
		{
			ChatAccess access = await context.Authority(db).GetAsync(side.Principal, group.Id);
			Assert.True(access.CanSendNewMessages);
			Assert.False(access.PersonalCorrespondenceSuspended);
		}
	}

	[Fact]
	public async Task ProfileVisibility_FollowsTheRelation_AndIsDirectional()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		TestMember stranger = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);

		IProfileVisibility profiles = MembershipTestContext.Profiles(db);

		// A stranger sharing nothing but a group is unknown, with no phone.
		ProfileIdentity unknown = await profiles.ResolveAsync(a.LegacyUserId, stranger.LegacyUserId);
		Assert.False(unknown.IsKnown);
		Assert.Equal(ProfileIdentity.UnknownName, unknown.Name);
		Assert.Equal(string.Empty, unknown.Phone);

		// An accepted contact is known in both directions.
		Assert.True((await profiles.ResolveAsync(a.LegacyUserId, b.LegacyUserId)).IsKnown);
		Assert.True((await profiles.ResolveAsync(b.LegacyUserId, a.LegacyUserId)).IsKnown);

		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);

		// The blocker keeps the profile its contact already disclosed; the blocked party loses the
		// blocker's profile.
		Assert.True((await profiles.ResolveAsync(a.LegacyUserId, b.LegacyUserId)).IsKnown);
		ProfileIdentity blockerAsSeenByBlocked = await profiles.ResolveAsync(b.LegacyUserId, a.LegacyUserId);
		Assert.False(blockerAsSeenByBlocked.IsKnown);
		Assert.Equal(ProfileIdentity.UnknownName, blockerAsSeenByBlocked.Name);

		// The transposed question the push fan-out asks answers the same way.
		IReadOnlySet<int> knowsA = await profiles.ViewersWhoKnowAsync(a.LegacyUserId, [b.LegacyUserId, stranger.LegacyUserId]);
		Assert.DoesNotContain(b.LegacyUserId, knowsA);
		Assert.DoesNotContain(stranger.LegacyUserId, knowsA);
	}

	[Fact]
	public async Task RemovedContact_BecomesUnknown_WhileAPendingRequestStaysDisclosing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		TestMember pending = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);
		db.Friendships.Add(new FriendshipEntity(pending.LegacyUserId, a.LegacyUserId));
		await db.SaveChangesAsync();

		IProfileVisibility profiles = MembershipTestContext.Profiles(db);

		// A pending request HAS to disclose: its recipient needs the identity to answer it at all.
		Assert.True((await profiles.ResolveAsync(a.LegacyUserId, pending.LegacyUserId)).IsKnown);

		await context.PersonalRelations(db).RemoveContactAsync(a.Principal, b.LegacyUserId);

		Assert.False((await profiles.ResolveAsync(a.LegacyUserId, b.LegacyUserId)).IsKnown);
		Assert.False((await profiles.ResolveAsync(b.LegacyUserId, a.LegacyUserId)).IsKnown);
	}

	[Fact]
	public async Task BlockedParty_CannotAddItsBlockerToAGroup_WhileAnyoneElseStillCan()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember blocked = await context.CreateMemberAsync(db);
		TestMember other = await context.CreateMemberAsync(db);
		TestMember third = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, blocked.LegacyUserId, blocker.LegacyUserId);

		await context.PersonalRelations(db).BlockAsync(blocker.Principal, blocked.LegacyUserId);
		await MembershipTestContext.BefriendAsync(db, other.LegacyUserId, blocker.LegacyUserId);

		ChatEntity group = await MembershipTestContext.CreateLegacyChatAsync(db, "Trip", blocked.LegacyUserId, other.LegacyUserId, third.LegacyUserId);
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(group.Id, group.Name, [blocked.LegacyUserId, other.LegacyUserId, third.LegacyUserId]);
			await tx.CommitAsync();
		}

		Result<ChatMembershipChange> refused = await context.Membership(db).AddMembersAsync(blocked.Principal, group.Id, [blocker.LegacyUserId]);
		Assert.False(refused.IsSuccess);

		Result<ChatMembershipChange> allowed = await context.Membership(db).AddMembersAsync(other.Principal, group.Id, [blocker.LegacyUserId]);
		Assert.True(allowed.IsSuccess);
	}

	[Fact]
	public async Task ALegacyBlockedRow_IsStillHonoured_WithNoBackfill()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember blocked = await context.CreateMemberAsync(db);

		// Exactly what the pre-stage-09 API could write: Status = Blocked, blocker = TargetUserId.
		await MembershipTestContext.BlockAsync(db, blocker.LegacyUserId, blocked.LegacyUserId);

		PersonalBlockPair pair = await MembershipTestContext.Relations(db).BlocksBetweenAsync(blocked.LegacyUserId, blocker.LegacyUserId);
		Assert.True(pair.SubjectBlockedViewer);
		Assert.False(pair.ViewerBlockedSubject);

		Assert.False((await MembershipTestContext.Profiles(db).ResolveAsync(blocked.LegacyUserId, blocker.LegacyUserId)).IsKnown);

		// ...and lifting it clears the legacy status too, or the block would survive its own removal.
		await context.PersonalRelations(db).UnblockAsync(blocker.Principal, blocked.LegacyUserId);
		Assert.False((await MembershipTestContext.Relations(db).BlocksBetweenAsync(blocked.LegacyUserId, blocker.LegacyUserId)).AnyBlock);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RemovingTheContact_BehindALegacyBlockedRow_DoesNotLiftTheBlock(bool blockedPartyRemoves)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember blocked = await context.CreateMemberAsync(db);
		await MembershipTestContext.BlockAsync(db, blocker.LegacyUserId, blocked.LegacyUserId);

		(TestMember remover, TestMember other) = blockedPartyRemoves ? (blocked, blocker) : (blocker, blocked);
		Assert.True((await context.PersonalRelations(db).RemoveContactAsync(remover.Principal, other.LegacyUserId)).IsSuccess);

		PersonalBlockPair pair = await MembershipTestContext.Relations(db).BlocksBetweenAsync(blocked.LegacyUserId, blocker.LegacyUserId);
		Assert.True(pair.SubjectBlockedViewer);
		Assert.False(pair.ViewerBlockedSubject);
		string phone = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == blocker.LegacyUserId)).Phone;
		Assert.Equal((int)System.Net.HttpStatusCode.Forbidden,
			(await context.Friendships(db).AddFriend(blocked.LegacyUserId, phone, blocked.Principal)).StatusCode);

		// Only the blocker lifts it, and what is left is a removed contact.
		await context.PersonalRelations(db).UnblockAsync(blocked.Principal, blocker.LegacyUserId);
		Assert.True((await MembershipTestContext.Relations(db).BlocksBetweenAsync(blocked.LegacyUserId, blocker.LegacyUserId)).AnyBlock);
		await context.PersonalRelations(db).UnblockAsync(blocker.Principal, blocked.LegacyUserId);
		Assert.False((await MembershipTestContext.Relations(db).BlocksBetweenAsync(blocked.LegacyUserId, blocker.LegacyUserId)).AnyBlock);
		Assert.Equal(FriendshipStatus.Rejected, (await db.Friendships.AsNoTracking()
			.SingleAsync(f => f.SenderUserId == blocked.LegacyUserId && f.TargetUserId == blocker.LegacyUserId)).Status);
	}

	private sealed class AfterFirstRead(Func<Task> action) : DbCommandInterceptor
	{
		public int Reads { get; private set; }
		public int FriendshipReads { get; private set; }

		public override async ValueTask<DbDataReader> ReaderExecutedAsync(
			DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
		{
			Reads++;
			if (command.CommandText.Contains(nameof(AppDbContext.Friendships), StringComparison.Ordinal) && ++FriendshipReads == 1)
			{
				await action();
			}

			return result;
		}
	}

	[Fact]
	public async Task RemovalThenUnblock_DuringProfileResolution_KeepsTheBlockerUnknown()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember blocked = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, blocked.LegacyUserId, blocker.LegacyUserId);
		IPersonalRelationService relations = context.PersonalRelations(db);
		Assert.True((await relations.BlockAsync(blocker.Principal, blocked.LegacyUserId)).IsSuccess);

		AfterFirstRead change = new(async () =>
		{
			Assert.True((await relations.RemoveContactAsync(blocked.Principal, blocker.LegacyUserId)).IsSuccess);
			Assert.True((await relations.UnblockAsync(blocker.Principal, blocked.LegacyUserId)).IsSuccess);
		});
		await using AppDbContext read = fixture.CreateContext(change);
		IReadOnlyDictionary<int, ProfileIdentity> profiles = await MembershipTestContext.Profiles(read)
			.ResolveAsync(blocked.LegacyUserId, [blocker.LegacyUserId]);

		Assert.Equal(ProfileIdentity.Unknown(blocker.LegacyUserId), profiles[blocker.LegacyUserId]);
		Assert.Equal(1, change.FriendshipReads);
		Assert.Equal(1, change.Reads);
	}

	[Fact]
	public async Task RemovalThenUnblock_DuringTheAudienceCheck_ExcludesTheBlockedViewer()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember blocked = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, blocked.LegacyUserId, blocker.LegacyUserId);
		IPersonalRelationService relations = context.PersonalRelations(db);
		Assert.True((await relations.BlockAsync(blocker.Principal, blocked.LegacyUserId)).IsSuccess);

		AfterFirstRead change = new(async () =>
		{
			Assert.True((await relations.RemoveContactAsync(blocked.Principal, blocker.LegacyUserId)).IsSuccess);
			Assert.True((await relations.UnblockAsync(blocker.Principal, blocked.LegacyUserId)).IsSuccess);
		});
		await using AppDbContext read = fixture.CreateContext(change);
		IReadOnlySet<int> viewers = await MembershipTestContext.Profiles(read)
			.ViewersWhoKnowAsync(blocker.LegacyUserId, [blocked.LegacyUserId]);

		Assert.DoesNotContain(blocked.LegacyUserId, viewers);
		Assert.Equal(1, change.FriendshipReads);
		Assert.Equal(1, change.Reads);
	}

	[Fact]
	public async Task RemovalThenUnblock_DuringTheCorrespondenceCheck_KeepsCorrespondenceSuspended()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember blocked = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, blocked.LegacyUserId, blocker.LegacyUserId);
		IPersonalRelationService relations = context.PersonalRelations(db);
		Assert.True((await relations.BlockAsync(blocker.Principal, blocked.LegacyUserId)).IsSuccess);

		AfterFirstRead change = new(async () =>
		{
			Assert.True((await relations.RemoveContactAsync(blocked.Principal, blocker.LegacyUserId)).IsSuccess);
			Assert.True((await relations.UnblockAsync(blocker.Principal, blocked.LegacyUserId)).IsSuccess);
		});
		await using AppDbContext read = fixture.CreateContext(change);
		IReadOnlySet<int> suspended = await MembershipTestContext.Relations(read)
			.SuspendedCorrespondentsAsync(blocked.LegacyUserId, [blocker.LegacyUserId]);

		Assert.Contains(blocker.LegacyUserId, suspended);
		Assert.Equal(1, change.Reads);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RemovingALegacyBlockedContact_DuringABlockRead_PreservesTheBlock(bool allBlocks)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember blocked = await context.CreateMemberAsync(db);
		await MembershipTestContext.BlockAsync(db, blocker.LegacyUserId, blocked.LegacyUserId);

		AfterFirstRead change = new(async () =>
		{
			Assert.True((await context.PersonalRelations(db).RemoveContactAsync(blocked.Principal, blocker.LegacyUserId)).IsSuccess);
		});
		await using AppDbContext read = fixture.CreateContext(change);
		IPersonalRelationDirectory directory = MembershipTestContext.Relations(read);
		IReadOnlyDictionary<int, PersonalBlockPair> blocks = allBlocks
			? await directory.AllBlocksAsync(blocked.LegacyUserId)
			: await directory.BlocksBetweenAsync(blocked.LegacyUserId, [blocker.LegacyUserId]);

		Assert.True(blocks.TryGetValue(blocker.LegacyUserId, out PersonalBlockPair pair));
		Assert.True(pair.SubjectBlockedViewer);
		Assert.False(pair.ViewerBlockedSubject);
		Assert.Equal(1, change.Reads);
	}

	[Fact]
	public async Task RepeatedBlockAndUnblock_Converge_WithOneRowPerOrderedPair()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);

		// A lost response followed by a retry is the normal case, so the second attempt must write the
		// same state rather than a second record of the same fact.
		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);
		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);
		Assert.Equal(1, await db.SyncPushTasks.CountAsync(t =>
			t.SubjectUserId == a.LegacyUserId && t.Kind == Database.Enums.Sync.SyncPushKind.Blocked));
		Assert.Equal(1, await db.SyncPersonalBlocks.CountAsync(x => x.BlockerUserId == a.LegacyUserId && x.SubjectUserId == b.LegacyUserId));

		await context.PersonalRelations(db).UnblockAsync(a.Principal, b.LegacyUserId);
		await context.PersonalRelations(db).UnblockAsync(a.Principal, b.LegacyUserId);
		Assert.Equal(1, await db.SyncPersonalBlocks.CountAsync(x => x.BlockerUserId == a.LegacyUserId && x.SubjectUserId == b.LegacyUserId));
		Assert.False((await MembershipTestContext.Relations(db).BlocksBetweenAsync(a.LegacyUserId, b.LegacyUserId)).AnyBlock);

		// Re-blocking reuses the same row.
		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);
		Assert.Equal(1, await db.SyncPersonalBlocks.CountAsync(x => x.BlockerUserId == a.LegacyUserId && x.SubjectUserId == b.LegacyUserId));
		Assert.Equal(2, await db.SyncPushTasks.CountAsync(t =>
			t.SubjectUserId == a.LegacyUserId && t.Kind == Database.Enums.Sync.SyncPushKind.Blocked));
		Assert.True((await MembershipTestContext.Relations(db).BlocksBetweenAsync(a.LegacyUserId, b.LegacyUserId)).AnyBlock);
	}

	[Fact]
	public async Task BothParties_GetTheirOwnCopyOfTheChange_OverTheSameResolverHttpUses()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);

		context.Hub.Sent.Clear();
		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);

		SentEvent[] published = [.. context.Hub.Sent.Where(e => e.Event == "personal-relation-changed")];
		Assert.Equal(2, published.Length);

		PersonalRelationChange toActor = (PersonalRelationChange)published
			.Single(e => e.Audience.Contains(a.LegacyUserId.ToString())).Payload!;
		PersonalRelationChange toSubject = (PersonalRelationChange)published
			.Single(e => e.Audience.Contains(b.LegacyUserId.ToString())).Payload!;

		// The blocker's copy: it blocked, it keeps the profile, and the legacy "blocker is not the
		// initiator" convention the blocked-contacts list filters by holds.
		Assert.True(toActor.BlockedByMe);
		Assert.False(toActor.IsInitiator);
		Assert.True(toActor.Profile.IsKnown);

		// The blocked party's copy: it did not block, and the blocker is unknown to it.
		Assert.False(toSubject.BlockedByMe);
		Assert.True(toSubject.IsInitiator);
		Assert.False(toSubject.Profile.IsKnown);
		Assert.Equal(ProfileIdentity.UnknownName, toSubject.Profile.Name);

		Assert.True(toActor.CorrespondenceSuspended);
		Assert.True(toSubject.CorrespondenceSuspended);
	}

	[Fact]
	public async Task ARefusedBlock_WritesNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);

		Result<PersonalRelationChange> self = await context.PersonalRelations(db).BlockAsync(a.Principal, a.LegacyUserId);
		Assert.False(self.IsSuccess);

		Result<PersonalRelationChange> unknown = await context.PersonalRelations(db).BlockAsync(a.Principal, int.MaxValue);
		Assert.False(unknown.IsSuccess);

		Assert.Equal(0, await db.SyncPersonalBlocks.CountAsync(x => x.BlockerUserId == a.LegacyUserId));
	}

	[Fact]
	public async Task AnUntrustedCaller_CannotChangeARelation()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);

		// Revoked at the device, which is exactly what TrustedMutation re-checks while holding that row.
		SyncDeviceRegistrationEntity device = await db.SyncDeviceRegistrations.FirstAsync(d => d.Id == a.Device.Id);
		device.TrustState = Database.Enums.Sync.DeviceTrustState.Revoked;
		device.RevokedAtUtc = context.Clock.GetUtcNow().UtcDateTime;
		await db.SaveChangesAsync();

		Result<PersonalRelationChange> refused = await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);

		Assert.False(refused.IsSuccess);
		Assert.Equal((int)System.Net.HttpStatusCode.Unauthorized, refused.StatusCode);
		Assert.Equal(0, await db.SyncPersonalBlocks.CountAsync(x => x.BlockerUserId == a.LegacyUserId));
	}

	[Theory]
	[InlineData(FriendshipStatus.Accepted)]
	[InlineData(FriendshipStatus.Rejected)]
	public async Task AnsweringARequest_SignalsBothAccounts_EachNamingTheOtherParty(FriendshipStatus answer)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember sender = await context.CreateMemberAsync(db);
		TestMember responder = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, responder.LegacyUserId));
		await db.SaveChangesAsync();

		context.Hub.Sent.Clear();
		Result result = await context.Friendships(db).RespondToFriendRequest(
			sender.LegacyUserId, responder.LegacyUserId, answer, responder.Principal);
		Assert.True(result.IsSuccess);

		SentEvent[] published = [.. context.Hub.Sent.Where(e => e.Event == LiveEvents.FriendRequestAnswer)];
		Assert.Equal(2, published.Length);

		FriendRequestModelAnswerModel toSender = (FriendRequestModelAnswerModel)published
			.Single(e => e.Audience.SequenceEqual([sender.LegacyUserId.ToString()])).Payload!;
		FriendRequestModelAnswerModel toResponder = (FriendRequestModelAnswerModel)published
			.Single(e => e.Audience.SequenceEqual([responder.LegacyUserId.ToString()])).Payload!;

		Assert.Equal(new FriendRequestModelAnswerModel(responder.LegacyUserId, (int)answer), toSender);
		Assert.Equal(new FriendRequestModelAnswerModel(sender.LegacyUserId, (int)answer), toResponder);
	}

	[Fact]
	public async Task AcceptingAnInvitationAfterTheSenderBlockedTheRecipient_ShowsTheBlockToBoth()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember sender = await context.CreateMemberAsync(db);
		TestMember target = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, target.LegacyUserId));
		await db.SaveChangesAsync();
		Assert.True((await context.PersonalRelations(db).BlockAsync(sender.Principal, target.LegacyUserId)).IsSuccess);
		context.Hub.Sent.Clear();
		Assert.True((await context.Friendships(db).RespondToFriendRequest(
			sender.LegacyUserId, target.LegacyUserId, FriendshipStatus.Accepted, target.Principal)).IsSuccess);

		foreach (var (viewer, other) in new[] { (sender, target), (target, sender) })
		{
			var sent = Assert.Single(context.Hub.Sent, e => e.Event == LiveEvents.FriendRequestAnswer
				&& e.Audience.SequenceEqual([viewer.LegacyUserId.ToString()]));
			Assert.Equal(new FriendRequestModelAnswerModel(other.LegacyUserId, (int)FriendshipStatus.Blocked), sent.Payload);
		}
	}

	[Fact]
	public async Task AnsweringARequest_AwaitsTheResponderCopy_BeforeItCompletes()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember sender = await context.CreateMemberAsync(db);
		TestMember responder = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, responder.LegacyUserId));
		await db.SaveChangesAsync();

		// Only the responder's copy is held, so completing before it is released means it was not awaited.
		string responderAudience = responder.LegacyUserId.ToString();
		context.Hub.Gated = e => e.Event == LiveEvents.FriendRequestAnswer && e.Audience.SequenceEqual([responderAudience]);
		context.Hub.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		Task<Result> answering = context.Friendships(db).RespondToFriendRequest(
			sender.LegacyUserId, responder.LegacyUserId, FriendshipStatus.Accepted, responder.Principal);

		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
		while (!context.Hub.Sent.ToArray().Any(context.Hub.Gated))
		{
			Assert.False(answering.IsCompleted, "RespondToFriendRequest completed without sending the responder's copy.");
			await Task.Delay(10, timeout.Token);
		}

		await Task.WhenAny(answering, Task.Delay(TimeSpan.FromMilliseconds(200)));
		Assert.False(answering.IsCompleted);
		context.Hub.SendGate.SetResult();

		Assert.True((await answering).IsSuccess);
		Assert.Equal(2, context.Hub.Sent.Count(e => e.Event == LiveEvents.FriendRequestAnswer));
	}

	[Fact]
	public async Task RenewingARejectedRequest_TakesThePairsLock_AndMakesItPendingAgain()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember sender = await context.CreateMemberAsync(db);
		TestMember target = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, target.LegacyUserId) { Status = FriendshipStatus.Rejected });
		await db.SaveChangesAsync();
		string phone = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.LegacyUserId)).Phone;

		await using AppDbContext holder = context.CreateContext();
		Task<Result<FriendshipDTO>> renewing;
		await using (IDbContextTransaction held = await holder.Database.BeginTransactionAsync())
		{
			await Services.Contacts.Service.PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync(
				holder, MembershipTestContext.Relations(holder), sender.LegacyUserId, target.LegacyUserId, default);

			await using AppDbContext adding = context.CreateContext();
			renewing = new MembershipTestContext(fixture).Friendships(adding).AddFriend(sender.LegacyUserId, phone, sender.Principal);
			await WaitForAdvisoryWaiterAsync(holder, renewing);
			await held.CommitAsync();
			Assert.True((await renewing).IsSuccess);
		}

		Assert.Equal(FriendshipStatus.Pending, (await db.Friendships.AsNoTracking()
			.SingleAsync(f => f.SenderUserId == sender.LegacyUserId && f.TargetUserId == target.LegacyUserId)).Status);
	}

	[Fact]
	public async Task RenewingARejectedRequest_DoesNotOverwriteAnAnswerCommittedWhileItWaited()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember sender = await context.CreateMemberAsync(db);
		TestMember target = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, target.LegacyUserId) { Status = FriendshipStatus.Rejected });
		await db.SaveChangesAsync();
		string phone = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.LegacyUserId)).Phone;

		await using AppDbContext holder = context.CreateContext();
		Result<FriendshipDTO> renewed;
		await using (IDbContextTransaction held = await holder.Database.BeginTransactionAsync())
		{
			await Services.Contacts.Service.PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync(
				holder, MembershipTestContext.Relations(holder), sender.LegacyUserId, target.LegacyUserId, default);

			await using AppDbContext adding = context.CreateContext();
			Task<Result<FriendshipDTO>> renewing =
				new MembershipTestContext(fixture).Friendships(adding).AddFriend(sender.LegacyUserId, phone, sender.Principal);
			await WaitForAdvisoryWaiterAsync(holder, renewing);

			// Another device of the target accepts the earlier request while the renewal waits.
			FriendshipEntity row = await holder.Friendships
				.SingleAsync(f => f.SenderUserId == sender.LegacyUserId && f.TargetUserId == target.LegacyUserId);
			row.Status = FriendshipStatus.Accepted;
			await holder.SaveChangesAsync();
			await held.CommitAsync();
			renewed = await renewing;
		}

		Assert.False(renewed.IsSuccess);
		Assert.Equal((int)System.Net.HttpStatusCode.Conflict, renewed.StatusCode);
		Assert.Equal(FriendshipStatus.Accepted, (await db.Friendships.AsNoTracking()
			.SingleAsync(f => f.SenderUserId == sender.LegacyUserId && f.TargetUserId == target.LegacyUserId)).Status);
	}

	[Fact]
	public async Task BlockingAStrangerMetInAGroup_RevealsNothing_AndTheBlockStaysListedAndLiftable()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		(TestMember a, TestMember stranger, TestMember former) = await GroupOfStrangersAsync(context, db);

		context.Hub.Sent.Clear();
		Result<PersonalRelationChange> blocked = await context.PersonalRelations(db).BlockAsync(a.Principal, stranger.LegacyUserId);

		Assert.True(blocked.IsSuccess);
		Assert.True(blocked.Data.BlockedByMe);
		ProfileIdentity unknown = ProfileIdentity.Unknown(stranger.LegacyUserId);
		Assert.Equal(unknown, blocked.Data.Profile);

		PersonalRelationChange liveCopy = (PersonalRelationChange)context.Hub.Sent.Single(e =>
			e.Event == LiveEvents.PersonalRelationChanged && e.Audience.Contains(a.LegacyUserId.ToString())).Payload!;
		Assert.Equal(unknown, liveCopy.Profile);

		FriendshipDTO listed = Assert.Single(await context.Friendships(db).GetUserFriendships(a.LegacyUserId, FriendshipStatus.Blocked, isInitiator: false));
		Assert.Equal((stranger.LegacyUserId, unknown.Name, unknown.Phone, false, true),
			(listed.UserId, listed.Name, listed.Phone, listed.IsKnown, listed.BlockedByMe));

		MemberProfile v1 = Assert.Single((await MembershipTestContext.SyncProfiles(db).ResolveAsync(
			a.Principal, new ProfileQuery(SyncProtocol.Version, [stranger.Account.Id]))).Value!.Profiles);
		Assert.False(v1.Known);
		Assert.Empty(await MembershipTestContext.Profiles(db).ViewersWhoKnowAsync(stranger.LegacyUserId, [a.LegacyUserId]));

		Result<PersonalRelationChange> lifted = await context.PersonalRelations(db).UnblockAsync(a.Principal, stranger.LegacyUserId);
		Assert.True(lifted.IsSuccess);
		Assert.False(lifted.Data.BlockedByMe);
		Assert.Equal(unknown, lifted.Data.Profile);
		Assert.Empty(await context.Friendships(db).GetUserFriendships(a.LegacyUserId));

		// Someone who is no longer in the group has still met its people.
		Assert.True((await context.PersonalRelations(db).BlockAsync(former.Principal, stranger.LegacyUserId)).IsSuccess);
	}

	public enum RelationWrite
	{
		Block,
		Unblock,
		Remove,
		BlockThroughRequestRespond,
	}

	[Theory]
	[InlineData(RelationWrite.Block)]
	[InlineData(RelationWrite.Unblock)]
	[InlineData(RelationWrite.Remove)]
	[InlineData(RelationWrite.BlockThroughRequestRespond)]
	public async Task APersonNeverMet_IsAnsweredExactlyLikeAnIdNobodyHas(RelationWrite write)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember a = await context.CreateMemberAsync(db);
		TestMember neverMet = await context.CreateMemberAsync(db);

		async Task<(bool, string, int)> AnswerAsync(int userId)
		{
			if (write is RelationWrite.BlockThroughRequestRespond)
			{
				Result answered = await context.Friendships(db).RespondToFriendRequest(userId, a.LegacyUserId, FriendshipStatus.Blocked, a.Principal);
				return (answered.IsSuccess, answered.Error, answered.StatusCode);
			}

			IPersonalRelationService relations = context.PersonalRelations(db);
			Result<PersonalRelationChange> changed = await (write switch
			{
				RelationWrite.Block => relations.BlockAsync(a.Principal, userId),
				RelationWrite.Unblock => relations.UnblockAsync(a.Principal, userId),
				_ => relations.RemoveContactAsync(a.Principal, userId),
			});
			return (changed.IsSuccess, changed.Error, changed.StatusCode);
		}

		context.Hub.Sent.Clear();
		(bool isSuccess, string _, int statusCode) = await AnswerAsync(neverMet.LegacyUserId);

		Assert.False(isSuccess);
		Assert.Equal((int)System.Net.HttpStatusCode.NotFound, statusCode);
		Assert.Equal(await AnswerAsync(int.MaxValue), await AnswerAsync(neverMet.LegacyUserId));
		Assert.Empty(context.Hub.Sent);
		Assert.Equal(0, await db.SyncPersonalBlocks.CountAsync(x => x.BlockerUserId == a.LegacyUserId));
	}

	[Fact]
	public async Task ABlockedParty_DoesNotReadItsBlocker_ByBlockingBack()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);
		await context.PersonalRelations(db).BlockAsync(a.Principal, b.LegacyUserId);

		Result<PersonalRelationChange> back = await context.PersonalRelations(db).BlockAsync(b.Principal, a.LegacyUserId);

		Assert.True(back.IsSuccess);
		Assert.Equal(ProfileIdentity.Unknown(a.LegacyUserId), back.Data.Profile);
	}

	[Theory]
	[InlineData(FriendshipStatus.Accepted, true)]
	[InlineData(FriendshipStatus.Pending, true)]
	[InlineData(FriendshipStatus.Rejected, false)]
	public async Task ABlock_KeepsWhatTheBlockerCouldAlreadySee_AndAddsNothing(FriendshipStatus status, bool isKnown)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember blocker = await context.CreateMemberAsync(db);
		TestMember other = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(other.LegacyUserId, blocker.LegacyUserId) { Status = status });
		await db.SaveChangesAsync();

		Result<PersonalRelationChange> blocked = await context.PersonalRelations(db).BlockAsync(blocker.Principal, other.LegacyUserId);

		Assert.True(blocked.IsSuccess);
		Assert.Equal(isKnown, blocked.Data.Profile.IsKnown);
	}

	[Fact]
	public async Task ARequestSentBackAfterARemoval_CanBeAnsweredOnlyByItsRecipient()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		await MembershipTestContext.BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);
		await context.PersonalRelations(db).RemoveContactAsync(a.Principal, b.LegacyUserId);

		Assert.True((await context.Friendships(db).AddFriend(b.LegacyUserId, await PhoneOfAsync(db, a), b.Principal)).IsSuccess);

		FriendshipEntity pending = await PairRowAsync(context, a, b);
		Assert.Equal((b.LegacyUserId, a.LegacyUserId, FriendshipStatus.Pending), (pending.SenderUserId, pending.TargetUserId, pending.Status));
		Assert.False(Assert.Single(await context.Friendships(db).GetUserFriendships(a.LegacyUserId)).IsInitiator);

		Result own = await context.Friendships(db).RespondToFriendRequest(a.LegacyUserId, b.LegacyUserId, FriendshipStatus.Accepted, b.Principal);
		Assert.Equal((int)System.Net.HttpStatusCode.NotFound, own.StatusCode);
		Assert.Equal(FriendshipStatus.Pending, (await PairRowAsync(context, a, b)).Status);

		Result accepted = await context.Friendships(db).RespondToFriendRequest(b.LegacyUserId, a.LegacyUserId, FriendshipStatus.Accepted, a.Principal);
		Assert.True(accepted.IsSuccess);
		Assert.Equal(FriendshipStatus.Accepted, (await PairRowAsync(context, a, b)).Status);
	}

	[Theory]
	[InlineData(FriendshipStatus.Rejected, FriendshipStatus.Accepted)]
	[InlineData(FriendshipStatus.Accepted, FriendshipStatus.Rejected)]
	public async Task AnAnswerToARequestThatIsNotPending_ChangesNothing(FriendshipStatus current, FriendshipStatus answer)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember sender = await context.CreateMemberAsync(db);
		TestMember target = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, target.LegacyUserId) { Status = current });
		await db.SaveChangesAsync();

		context.Hub.Sent.Clear();
		Result result = await context.Friendships(db).RespondToFriendRequest(sender.LegacyUserId, target.LegacyUserId, answer, target.Principal);

		Assert.Equal((int)System.Net.HttpStatusCode.Conflict, result.StatusCode);
		Assert.Equal(current, (await PairRowAsync(context, sender, target)).Status);
		Assert.Empty(context.Hub.Sent);
	}

	[Fact]
	public async Task ARepeatedAnswer_Succeeds_WithoutAnnouncingItAgain()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember sender = await context.CreateMemberAsync(db);
		TestMember target = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, target.LegacyUserId));
		await db.SaveChangesAsync();
		Assert.True((await context.Friendships(db).RespondToFriendRequest(
			sender.LegacyUserId, target.LegacyUserId, FriendshipStatus.Accepted, target.Principal)).IsSuccess);

		context.Hub.Sent.Clear();
		Result repeated = await context.Friendships(db).RespondToFriendRequest(
			sender.LegacyUserId, target.LegacyUserId, FriendshipStatus.Accepted, target.Principal);

		Assert.True(repeated.IsSuccess);
		Assert.Empty(context.Hub.Sent);
		Assert.Equal(1, await db.SyncPushTasks.CountAsync(t =>
			t.SubjectUserId == target.LegacyUserId && t.Kind == Database.Enums.Sync.SyncPushKind.FriendAccepted));
	}

	[Fact]
	public async Task ConcurrentRequestsFromBothSides_LeaveOnePendingRequest_OwnedByTheOneThatWon()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(a.LegacyUserId, b.LegacyUserId) { Status = FriendshipStatus.Rejected });
		await db.SaveChangesAsync();
		string phoneOfA = await PhoneOfAsync(db, a);
		string phoneOfB = await PhoneOfAsync(db, b);

		await using AppDbContext holder = context.CreateContext();
		await using AppDbContext dbA = context.CreateContext();
		await using AppDbContext dbB = context.CreateContext();
		Result<FriendshipDTO> fromA;
		Result<FriendshipDTO> fromB;
		await using (IDbContextTransaction held = await holder.Database.BeginTransactionAsync())
		{
			await Services.Contacts.Service.PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync(
				holder, MembershipTestContext.Relations(holder), a.LegacyUserId, b.LegacyUserId, default);

			// B queues first, so the winner is the side that did not send the original request.
			Task<Result<FriendshipDTO>> asking = new MembershipTestContext(fixture).Friendships(dbB).AddFriend(b.LegacyUserId, phoneOfA, b.Principal);
			await WaitForAdvisoryWaiterAsync(holder, asking);
			Task<Result<FriendshipDTO>> askingToo = new MembershipTestContext(fixture).Friendships(dbA).AddFriend(a.LegacyUserId, phoneOfB, a.Principal);
			await WaitForAdvisoryWaiterAsync(holder, askingToo, waiters: 2);
			await held.CommitAsync();
			fromB = await asking;
			fromA = await askingToo;
		}

		Assert.True(fromB.IsSuccess);
		Assert.Equal((int)System.Net.HttpStatusCode.Conflict, fromA.StatusCode);
		FriendshipEntity row = await PairRowAsync(context, a, b);
		Assert.Equal((b.LegacyUserId, a.LegacyUserId, FriendshipStatus.Pending), (row.SenderUserId, row.TargetUserId, row.Status));
		Assert.True((await context.Friendships(db).RespondToFriendRequest(
			b.LegacyUserId, a.LegacyUserId, FriendshipStatus.Accepted, a.Principal)).IsSuccess);
	}

	[Theory]
	[InlineData(false, System.Net.HttpStatusCode.Conflict)]
	[InlineData(true, System.Net.HttpStatusCode.NotFound)]
	public async Task AnAcceptThatWaitedBehindARemoval_DoesNotRestoreTheContact(bool askedBack, System.Net.HttpStatusCode expected)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember sender = await context.CreateMemberAsync(db);
		TestMember target = await context.CreateMemberAsync(db);
		db.Friendships.Add(new FriendshipEntity(sender.LegacyUserId, target.LegacyUserId));
		await db.SaveChangesAsync();
		FriendshipStatus committed = askedBack ? FriendshipStatus.Pending : FriendshipStatus.Rejected;

		await using AppDbContext holder = context.CreateContext();
		await using AppDbContext answering = context.CreateContext();
		Result accepted;
		await using (IDbContextTransaction held = await holder.Database.BeginTransactionAsync())
		{
			await Services.Contacts.Service.PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync(
				holder, MembershipTestContext.Relations(holder), sender.LegacyUserId, target.LegacyUserId, default);

			Task<Result> accepting = new MembershipTestContext(fixture).Friendships(answering).RespondToFriendRequest(
				sender.LegacyUserId, target.LegacyUserId, FriendshipStatus.Accepted, target.Principal);
			await WaitForAdvisoryWaiterAsync(holder, accepting);

			// The other side withdraws the request; in the second case the target's other device then asks itself.
			FriendshipEntity row = await holder.Friendships.SingleAsync(f => f.SenderUserId == sender.LegacyUserId && f.TargetUserId == target.LegacyUserId);
			row.Status = committed;
			if (askedBack)
			{
				(row.SenderUserId, row.TargetUserId) = (row.TargetUserId, row.SenderUserId);
			}

			await holder.SaveChangesAsync();
			await held.CommitAsync();
			accepted = await accepting;
		}

		Assert.Equal((int)expected, accepted.StatusCode);
		Assert.Equal(committed, (await PairRowAsync(context, sender, target)).Status);
	}

	/// <summary>Three people who share a group and nothing else; the last one has already been removed from it.</summary>
	private static async Task<(TestMember A, TestMember Stranger, TestMember Former)> GroupOfStrangersAsync(MembershipTestContext context, AppDbContext db)
	{
		TestMember a = await context.CreateMemberAsync(db);
		TestMember stranger = await context.CreateMemberAsync(db);
		TestMember former = await context.CreateMemberAsync(db);
		int[] everyone = [a.LegacyUserId, stranger.LegacyUserId, former.LegacyUserId];
		ChatEntity group = await MembershipTestContext.CreateLegacyChatAsync(db, "Trip", everyone);
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(group.Id, group.Name, everyone);
			await tx.CommitAsync();
		}

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(a.Principal, group.Id, former.LegacyUserId)).IsSuccess);
		return (a, stranger, former);
	}

	private static async Task<string> PhoneOfAsync(AppDbContext db, TestMember member) =>
		(await db.Users.AsNoTracking().SingleAsync(u => u.Id == member.LegacyUserId)).Phone;

	private static async Task<FriendshipEntity> PairRowAsync(MembershipTestContext context, TestMember a, TestMember b)
	{
		int[] pair = [a.LegacyUserId, b.LegacyUserId];
		await using AppDbContext read = context.CreateContext();
		return await read.Friendships.AsNoTracking().SingleAsync(f => pair.Contains(f.SenderUserId) && pair.Contains(f.TargetUserId));
	}

	private static async Task WaitForAdvisoryWaiterAsync(AppDbContext holder, Task pending, int waiters = 1)
	{
		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
		while (await SyncRecipientsAndCapabilitiesTests.AdvisoryWaitersAsync(holder) < waiters)
		{
			Assert.False(pending.IsCompleted, "The request did not wait for the pair's lock.");
			await Task.Delay(10, timeout.Token);
		}
	}
}

/// <summary>
/// Stage 09's prepared author rights (plan/09-contacts-privacy.md). The operations stay a later stage;
/// what is checked here is the RIGHT, including the case the plan names explicitly - an own message
/// inside a read-only archive.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class MessageAuthorshipTests(DatabaseFixture fixture)
{
	[Fact]
	public async Task AnAuthorKeepsItsRight_OverItsOwnMessageInAFrozenArchive_AndNeverOverSomebodyElsesMessage()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();

		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		TestMember c = await context.CreateMemberAsync(db);
		ChatEntity chat = await MembershipTestContext.CreateLegacyChatAsync(db, "Trip", a.LegacyUserId, b.LegacyUserId, c.LegacyUserId);
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await context.Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, [a.LegacyUserId, b.LegacyUserId, c.LegacyUserId]);
			await tx.CommitAsync();
		}

		DateTime inside = context.Clock.GetUtcNow().UtcDateTime;
		MessageEntity mine = await MembershipTestContext.SendLegacyAsync(db, chat, c.LegacyUserId, "mine", inside);
		MessageEntity theirs = await MembershipTestContext.SendLegacyAsync(db, chat, a.LegacyUserId, "theirs", inside);

		context.Clock.Advance(TimeSpan.FromMinutes(10));
		await context.Membership(db).RemoveMemberAsync(a.Principal, chat.Id, c.LegacyUserId);

		context.Clock.Advance(TimeSpan.FromMinutes(10));
		DateTime afterRemoval = context.Clock.GetUtcNow().UtcDateTime;
		MessageEntity later = await MembershipTestContext.SendLegacyAsync(db, chat, a.LegacyUserId, "later", afterRemoval);

		ChatAccess archive = await context.Authority(db).GetAsync(c.Principal, chat.Id);
		Assert.Equal(ChatAccessState.Frozen, archive.State);

		IReadOnlySet<int> revisable = new Services.Authorship.Service.MessageAuthorshipAuthority().RevisableByAuthor(
			c.Principal,
			archive,
			[
				new Services.Authorship.Models.AuthoredMessage(mine.Id, mine.SenderId, mine.CreatedAt),
				new Services.Authorship.Models.AuthoredMessage(theirs.Id, theirs.SenderId, theirs.CreatedAt),
				new Services.Authorship.Models.AuthoredMessage(later.Id, later.SenderId, later.CreatedAt),
			]);

		// "включително за собствените съобщения в архив само за четене"
		Assert.Contains(mine.Id, revisable);
		// Somebody else's message is never the caller's to revise...
		Assert.DoesNotContain(theirs.Id, revisable);
		// ...and neither is anything outside every window this caller still holds.
		Assert.DoesNotContain(later.Id, revisable);
	}

	[Fact]
	public void ACallerWithoutTheDeviceClaims_HoldsNoAuthorRightsAtAll()
	{
		ClaimsPrincipal bare = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "7")], "test"));

		IReadOnlySet<int> revisable = new Services.Authorship.Service.MessageAuthorshipAuthority().RevisableByAuthor(
			bare,
			ChatAccess.UnboundedActive,
			[new Services.Authorship.Models.AuthoredMessage(1, 7, DateTime.UtcNow)]);

		// Fail closed rather than falling back to the legacy user id.
		Assert.Empty(revisable);
	}
}
