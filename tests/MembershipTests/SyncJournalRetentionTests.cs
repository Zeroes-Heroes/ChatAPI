using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Services.Sessions.Service;
using Microsoft.EntityFrameworkCore;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The journal prune and the expired-session purge act on every chat and account, so this runs on its own
/// database (<see cref="RetentionDatabaseFixture"/>) and touches no other test's fixture rows.
/// </summary>
[Collection(RetentionDatabaseCollection.Name)]
public class SyncJournalRetentionTests(RetentionDatabaseFixture fixture)
{
	/// <summary>
	/// Runs the bounded sweep until it stops removing anything, and answers how much it removed in total.
	/// One call visits at most a fixed number of streams by design; this is how a test makes sure its own
	/// chat was among them without weakening that bound.
	/// </summary>
	private static async Task<int> SweepUntilQuietAsync(MembershipTestContext context, AppDbContext db, int maxSweeps = 25)
	{
		int removed = 0;
		for (int sweep = 0; sweep < maxSweeps; sweep++)
		{
			JournalPruneOutcome outcome = await context.SyncRetention(db).PruneJournalsAsync();
			removed += outcome.ChatChangesRemoved;
			if (outcome.ChatChangesRemoved == 0 && outcome.CatalogEntriesRemoved == 0)
			{
				break;
			}
		}

		return removed;
	}

	[Fact]
	public async Task ARecentChangeBelowAnOlderSequence_IsKeptUntilItAgesOut()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string chatId = group.Chat.Id.ToString();
		context.Clock.Advance(TimeSpan.FromDays(40));
		DateTime recent = context.Clock.GetUtcNow().UtcDateTime;
		await db.SyncChatChanges.Where(c => c.ChatId == chatId && c.ChangeSequence == 1)
			.ExecuteUpdateAsync(u => u.SetProperty(c => c.OccurredAtUtc, recent));
		await SweepUntilQuietAsync(context, db);
		Assert.Equal(1, (await db.SyncChatChanges.SingleAsync(c => c.ChatId == chatId)).ChangeSequence);
		long watermark = await db.SyncChatSequenceCounters.Where(c => c.ChatId == chatId)
			.Select(c => c.PrunedThroughChangeSequence).SingleAsync();
		Assert.True(watermark > 1);

		context.Clock.Advance(TimeSpan.FromDays(31));
		await SweepUntilQuietAsync(context, db);
		Assert.False(await db.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));
		Assert.Equal(watermark, await db.SyncChatSequenceCounters.Where(c => c.ChatId == chatId)
			.Select(c => c.PrunedThroughChangeSequence).SingleAsync());
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task HistoryAfterPruning_ReturnsTheMemberListVisibleToTheMembership(bool frozen)
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Assert.True((await context.Membership(db).LeaveAsync(group.Third.Principal, group.Chat.Id)).IsSuccess);
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);

		context.Clock.Advance(TimeSpan.FromDays(40));
		await SweepUntilQuietAsync(context, db);
		string chatId = group.Chat.Id.ToString();
		Assert.False(await db.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));

		var member = frozen ? group.Third : group.Second;
		var handshake = await SyncHistoryApiTests.HandshakeAsync(context, db, member, "history-after-pruning");
		var boundary = Assert.Single(await SyncHistoryApiTests.AllBoundariesAsync(context, db, member, handshake),
			b => b.Scope!.ChatId == chatId);
		var page = await context.SyncPages(db).ReadHistoryAsync(member.Principal,
			new SyncPageRequest(SyncProtocol.Version, handshake.SyncSessionId, boundary, null, 50));

		Assert.Null(page.Failure);
		Assert.True(page.Value!.Complete);
		var change = Assert.Single(page.Value.Changes, c => c.Kind == ChangeKind.Chat);
		Assert.Equal(boundary.Through, change.Position);
		string[] expected = [group.Founder.Account.Id, group.Second.Account.Id, frozen ? group.Third.Account.Id : group.Outsider.Account.Id];
		Assert.Equal(expected.Order(), change.Chat!.MemberAccountContextIds.Order());
	}

	[Fact]
	public async Task AnAcknowledgedArchive_DoesNotPinLaterChanges_ButAnUnfinishedOneStillDoes()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Assert.True((await context.Membership(db).LeaveAsync(group.Third.Principal, group.Chat.Id)).IsSuccess);
		await SyncHistoryApiTests.SendAsync(context, db, group.Founder, group.Chat.Id, "after departure");
		context.Clock.Advance(TimeSpan.FromDays(40));
		var session = await SyncHistoryApiTests.HandshakeAsync(context, db, group.Third, "archive");
		string chatId = group.Chat.Id.ToString();
		await SweepUntilQuietAsync(context, db);
		Assert.True(await db.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));
		await db.SyncSessionBoundaries.Where(b => b.SyncSessionId == session.SyncSessionId && b.IsFrozen)
			.ExecuteUpdateAsync(u => u.SetProperty(b => b.AcknowledgedSequence, b => b.ThroughChangeSequence)
				.SetProperty(b => b.AcknowledgedAtUtc, context.Clock.GetUtcNow().UtcDateTime));
		await SweepUntilQuietAsync(context, db);
		Assert.False(await db.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));
		Assert.True(await db.SyncMembershipMetadataSnapshots.AnyAsync(m => m.Membership.ChatId == chatId));
	}

	[Fact]
	public async Task PinnedStreams_DoNotConsumeTheSweep_AndExpiredSessionsDrainBeyondTwenty()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var member = await context.CreateMemberAsync(db);
		for (int i = 0; i < 21; i++)
		{
			var other = await context.CreateMemberAsync(db);
			var chat = await MembershipTestContext.CreateLegacyChatAsync(db, null, member.LegacyUserId, other.LegacyUserId);
			await using var tx = await db.Database.BeginTransactionAsync();
			await context.Membership(db).ProjectCreatedChatAsync(chat.Id, null, [member.LegacyUserId, other.LegacyUserId]);
			await tx.CommitAsync();
		}
		context.Clock.Advance(TimeSpan.FromDays(40));
		for (int i = 0; i < 21; i++)
			await SyncHistoryApiTests.HandshakeAsync(context, db, member, $"pinned-{i}");

		await SweepUntilQuietAsync(context, db);
		Assert.Equal(0, (await context.SyncRetention(db).PruneJournalsAsync()).StreamsVisited);
		context.Clock.Advance(TimeSpan.FromDays(2));
		await context.SyncRetention(db).PurgeExpiredSessionsAsync();
		Assert.False(await db.SyncSessions.AnyAsync(s => s.AccountId == member.Account.Id));
	}

	[Fact]
	public async Task RotationCleanup_ClosesAnExpiredFamilyBeforeRemovingABoundedPartOfItsHistory()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var member = await context.CreateMemberAsync(db);
		var now = context.Clock.GetUtcNow().UtcDateTime;
		member.Session.RefreshTokenExpiresAtUtc = now.AddMinutes(1);
		for (int i = 0; i < 501; i++)
			db.SyncRefreshTokenRotations.Add(new SyncRefreshTokenRotationEntity(member.Session.Id, $"rotation-{i}",
				new byte[32], new byte[32], now, now.AddMinutes(5), null));
		await db.SaveChangesAsync();

		context.Clock.Advance(TimeSpan.FromMinutes(10));
		await context.SyncRetention(db).PurgeFinishedWorkAsync();
		Assert.Equal(501, await db.SyncRefreshTokenRotations.CountAsync(r => r.SessionId == member.Session.Id));
		context.Clock.Advance(TimeSpan.FromHours(1));
		await context.SyncRetention(db).PurgeFinishedWorkAsync();
		Assert.NotNull((await db.SyncDeviceSessions.AsNoTracking().SingleAsync(s => s.Id == member.Session.Id)).EndedAtUtc);
		Assert.Equal(1, await db.SyncRefreshTokenRotations.CountAsync(r => r.SessionId == member.Session.Id));
		await context.SyncRetention(db).PurgeFinishedWorkAsync();
		Assert.False(await db.SyncDeviceSessions.AnyAsync(s => s.Id == member.Session.Id));
	}

	[Fact]
	public async Task FinishedWork_PreservesLiveReplayEvidenceClockSamplesAndRetryablePushes()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var member = await context.CreateMemberAsync(db);
		var ended = await context.AddDeviceAsync(db, member);
		var expired = await context.AddDeviceAsync(db, member);
		var now = context.Clock.GetUtcNow().UtcDateTime;
		ended.Session.EndedAtUtc = now;
		expired.Session.RefreshTokenExpiresAtUtc = now.AddMinutes(1);
		foreach (var device in new[] { member, ended, expired })
			db.SyncRefreshTokenRotations.Add(new SyncRefreshTokenRotationEntity(device.Session.Id, "rotation",
				new byte[32], new byte[32], now, now.AddMinutes(5), null));

		string sampleId = Guid.NewGuid().ToString("N");
		db.SyncClockSamples.Add(new SyncClockSampleEntity(sampleId, member.Account.Id, member.Device.Id,
			member.Instance.Id, "probe", now, now, now));
		var completed = new SyncPushTaskEntity(SyncPushKind.FriendRequest, member.LegacyUserId, now, now)
		{
			Status = SyncPushTaskStatus.Completed, CompletedAtUtc = now,
			Recipients = [new SyncPushTaskRecipientEntity(0, ended.LegacyUserId)],
		};
		var failed = new SyncPushTaskEntity(SyncPushKind.FriendRequest, member.LegacyUserId, now, now)
			{ Status = SyncPushTaskStatus.Failed };
		db.SyncPushTasks.AddRange(completed, failed);
		var challenge = await new DeviceChallengeService(context.Clock).IssueSessionBindingChallengeAsync(
			db, member.Account.Id, member.Device.Id, member.Session.Id, "new");
		context.Clock.Advance(TimeSpan.FromHours(1));
		await context.SyncRetention(db).PurgeFinishedWorkAsync();

		Assert.False(await db.SyncDeviceChallenges.AnyAsync(c => c.Id == challenge.ChallengeId));
		Assert.False(await db.SyncDeviceSessions.AnyAsync(s => s.Id == ended.Session.Id || s.Id == expired.Session.Id));
		Assert.False(await db.SyncRefreshTokenRotations.AnyAsync(r => r.SessionId == ended.Session.Id || r.SessionId == expired.Session.Id));
		Assert.True(await db.SyncRefreshTokenRotations.AnyAsync(r => r.SessionId == member.Session.Id));
		Assert.True(await db.SyncClockSamples.AnyAsync(s => s.Id == sampleId));
		Assert.False(await db.SyncPushTasks.AnyAsync(t => t.Id == completed.Id));
		Assert.False(await db.SyncPushTaskRecipients.AnyAsync(t => t.TaskId == completed.Id));
		Assert.True(await db.SyncPushTasks.AnyAsync(t => t.Id == failed.Id));
	}

	[Fact]
	public async Task JournalRetention_KeepsWhatALiveSessionStillNeeds_AndRaisesTheWatermarkForWhatItRemoves()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SyncHistoryApiTests.SendAsync(context, db, group.Founder, group.Chat.Id, "old");

		string chatId = group.Chat.Id.ToString();
		ISyncRetention retention = context.SyncRetention(db);

		// Nothing of this chat is past the horizon yet, so nothing of it is pruned.
		await retention.PruneJournalsAsync();
		await using (AppDbContext read = context.CreateContext())
		{
			Assert.True(await read.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));
		}

		// Far past the retention horizon, but a live session of this chat has acknowledged nothing: the
		// journal stays exactly where it is.
		context.Clock.Advance(TimeSpan.FromDays(40));
		SyncHandshakeResponse handshake = await SyncHistoryApiTests.HandshakeAsync(context, db, group.Second, $"conn-retention-{Guid.NewGuid():N}");

		// Swept repeatedly on purpose: one sweep is a BOUNDED portion of the streams over the horizon, and
		// this durable test database holds earlier runs' chats too - so the chat under test is only
		// certainly visited after the sweeps stop finding anything new.
		await SweepUntilQuietAsync(context, db);
		await using (AppDbContext read = context.CreateContext())
		{
			Assert.True(await read.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));
			Assert.Equal(0, await read.SyncChatSequenceCounters.Where(c => c.ChatId == chatId).Select(c => c.PrunedThroughChangeSequence).SingleAsync());
		}

		// Once that session has expired, nothing live pins the journal any more. Bounded per call, like
		// the journal sweep, so this repeats until this test's own session is gone.
		context.Clock.Advance(TimeSpan.FromDays(2));
		int purged = 0;
		for (int sweep = 0; sweep < 25; sweep++)
		{
			purged += await context.SyncRetention(db).PurgeExpiredSessionsAsync();
			await using AppDbContext probe = context.CreateContext();
			if (!await probe.SyncSessions.AnyAsync(s => s.Id == handshake.SyncSessionId))
			{
				break;
			}
		}

		Assert.True(purged > 0);
		await using (AppDbContext read = context.CreateContext())
		{
			Assert.False(await read.SyncSessions.AnyAsync(s => s.Id == handshake.SyncSessionId));
			// Cursors and boundaries follow the session they belong to.
			Assert.False(await read.SyncCursors.AnyAsync(c => c.SyncSessionId == handshake.SyncSessionId));
			Assert.False(await read.SyncSessionBoundaries.AnyAsync(b => b.SyncSessionId == handshake.SyncSessionId));
		}

		int removed = await SweepUntilQuietAsync(context, db);
		Assert.True(removed > 0);

		await using (AppDbContext read = context.CreateContext())
		{
			Assert.False(await read.SyncChatChanges.AnyAsync(c => c.ChatId == chatId));
			// The watermark moved in the same transaction, so a delta below it is refused rather than
			// answered with a hole - and the messages themselves are untouched.
			Assert.True(await read.SyncChatSequenceCounters.Where(c => c.ChatId == chatId).Select(c => c.PrunedThroughChangeSequence).SingleAsync() > 0);
			Assert.True(await read.SyncMessages.AnyAsync(m => m.ChatId == chatId));
		}
	}
}
