using Database.Context;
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
