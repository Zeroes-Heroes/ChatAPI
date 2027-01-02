using System.Data.Common;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Services.Sessions.Service;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// The operations that end a context or a device lock the account row and then its devices. A handshake on the
/// same account must take the same rows in the same order: PostgreSQL otherwise aborts one of them with 40P01.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class AccountLockOrderTests(DatabaseFixture fixture)
{
	private const int Rounds = 40;
	private const int HandshakesPerDevice = 2;

	[Fact]
	public async Task FirstAddToALegacyChat_LocksTheLowerNumberedAdditionBeforeTheFounders()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var target = await context.CreateMemberAsync(db);
		var group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await MembershipTestContext.BefriendAsync(db, group.Founder.LegacyUserId, target.LegacyUserId);
		var chat = await MembershipTestContext.CreateLegacyChatAsync(db, "legacy",
			group.Founder.LegacyUserId, group.Second.LegacyUserId, group.Third.LegacyUserId);

		await using var tx = await db.Database.BeginTransactionAsync();
		await db.Database.ExecuteSqlInterpolatedAsync(
			$"""SELECT 1 FROM "SyncAccountCatalogCounters" WHERE "AccountId" = {target.Account.Id} FOR UPDATE""");
		await using var writer = context.CreateContext();
		var add = context.Membership(writer).AddMembersAsync(group.Founder.Principal, chat.Id, [target.LegacyUserId]);
		await WaitUntilBlockedByAsync(db);
		await db.Database.ExecuteSqlInterpolatedAsync(
			$"""SELECT 1 FROM "SyncAccountCatalogCounters" WHERE "AccountId" = {group.Founder.Account.Id} FOR UPDATE NOWAIT""");
		await tx.CommitAsync();
		Assert.True((await add).IsSuccess);
	}

	[Fact]
	public async Task AFreshStart_WaitsForAnUncommittedAddition_AndRecordsItsChatAndPosition()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		var group = await SharedHistoryTests.Group.CreateAsync(context, db);
		var sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "before the addition");
		var credential = await fixture.BootstrapAsync(group.Outsider.LegacyUserId);
		await using AppDbContext starter = context.CreateContext();
		Task<SyncAccountEntity>? start = null;
		await using AppDbContext writer = fixture.CreateContext(new BeforeCommit(async holder =>
		{
			start = new SyncAccountProvisioningService().StartNewAccountContextAsync(
				starter, credential, $"fresh-{Guid.NewGuid():N}", context.Clock.GetUtcNow().UtcDateTime);
			await WaitUntilBlockedByAsync(holder);
		}));

		var add = await context.Membership(writer).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId]);
		Assert.True(add.IsSuccess);
		SyncAccountEntity fresh = await start!;

		Assert.True(await db.SyncLegacyContextExclusions.AnyAsync(e => e.AccountId == fresh.Id && e.LegacyChatId == group.Chat.Id));
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(
			m => m.ChatId == sent.Message.ChatId && m.AccountId == group.Outsider.Account.Id);
		Assert.Equal(long.Parse(sent.Message.MessageSequence), stint.LastMessageSequenceAtAccountEnd);
	}

	[Fact]
	public async Task AFreshStart_WaitsForAnAddition_WhenTheAccountAppearsAfterTheInitialLocks()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		var group = await SharedHistoryTests.Group.CreateAsync(context, db);
		var sent = await SendAsync(context, db, group.Founder, group.Chat.Id, "before the addition");
		UserEntity target = new($"Test {Guid.NewGuid():N}", MembershipTestContext.NewPhone());
		db.Users.Add(target);
		await db.SaveChangesAsync();
		await MembershipTestContext.BefriendAsync(db, group.Founder.LegacyUserId, target.Id);
		var credential = await fixture.BootstrapAsync(target.Id);
		await using AppDbContext starter = context.CreateContext();
		SyncAccountProvisioningService accounts = new();
		SyncAccountEntity? account = null;
		Task<SyncAccountEntity>? start = null;
		await using AppDbContext writer = fixture.CreateContext(new BeforeChatLock(async () =>
		{
			account = await accounts.GetOrCreateActiveAccountAsync(db, target.Id, context.Clock.GetUtcNow().UtcDateTime);
		}), new BeforeCommit(async holder =>
		{
			Assert.NotNull(account);
			start = accounts.StartNewAccountContextAsync(
				starter, credential, $"fresh-{Guid.NewGuid():N}", context.Clock.GetUtcNow().UtcDateTime);
			await WaitUntilBlockedByAsync(holder);
		}));

		var add = await context.Membership(writer).AddMembersAsync(group.Founder.Principal, group.Chat.Id, [target.Id]);
		Assert.True(add.IsSuccess);
		SyncAccountEntity fresh = await start!;

		Assert.True(await db.SyncLegacyContextExclusions.AnyAsync(e => e.AccountId == fresh.Id && e.LegacyChatId == group.Chat.Id));
		SyncMembershipEntity stint = await db.SyncMemberships.AsNoTracking().SingleAsync(
			m => m.ChatId == sent.Message.ChatId && m.AccountId == account!.Id);
		Assert.Equal(long.Parse(sent.Message.MessageSequence), stint.LastMessageSequenceAtAccountEnd);
	}

	private sealed class BeforeChatLock(Func<Task> action) : DbCommandInterceptor
	{
		private bool _done;

		public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
			DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
		{
			if (!_done && command.CommandText.Contains("FROM \"SyncChatSequenceCounters\"") && command.CommandText.Contains("FOR UPDATE"))
			{
				_done = true;
				await action();
			}

			return result;
		}
	}

	private sealed class BeforeCommit(Func<AppDbContext, Task> action) : DbTransactionInterceptor
	{
		public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
			DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
		{
			await action((AppDbContext)eventData.Context!);
			return result;
		}
	}

	[Fact]
	public async Task AHandshakeWaitingForTheAccountRow_HoldsNoDeviceRowTheOwnerOfThatRowNeedsNext()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		await using IDbContextTransaction owner = await db.Database.BeginTransactionAsync();
		await db.Database.ExecuteSqlInterpolatedAsync(
			$"""SELECT 1 FROM "SyncAccounts" WHERE "Id" = {member.Account.Id} FOR UPDATE""");

		Task<SyncResult<SyncHandshakeResponse>> handshake = HandshakeOnOwnConnectionAsync(context, member, "conn-waiting");
		await WaitUntilBlockedByAsync(db);

		await db.Database.ExecuteSqlInterpolatedAsync(
			$"""SELECT 1 FROM "SyncDeviceRegistrations" WHERE "Id" = {member.Device.Id} FOR UPDATE""");
		await owner.CommitAsync();

		Assert.Null((await handshake).Failure);
	}

	[Fact]
	public async Task AFreshStart_RacingTheHandshakesOfEveryDevice_CreatesExactlyOneSuccessor()
	{
		MembershipTestContext context = new(fixture);
		for (int round = 0; round < Rounds; round++)
		{
			await using AppDbContext db = context.CreateContext();
			(TestMember first, TestMember second) = await TwoDevicesAsync(context, db);
			string operationId = $"op-{Guid.NewGuid():N}";

			await RaceAsync(context, first, second, async raceDb =>
				await new SyncAccountProvisioningService().StartNewAccountContextAsync(
					raceDb, await fixture.BootstrapAsync(first.LegacyUserId), operationId, context.Clock.GetUtcNow().UtcDateTime));

			SyncAccountEntity[] contexts = await db.SyncAccounts.AsNoTracking()
				.Where(a => a.LegacyUserId == first.LegacyUserId).ToArrayAsync();
			Assert.Equal(2, contexts.Length);
			Assert.Equal(operationId, Assert.Single(contexts, a => a.EndedAtUtc == null).FreshStartOperationId);
		}
	}

	[Fact]
	public async Task ARevoke_RacingTheHandshakesOfEveryDevice_IsCarriedOutOnce()
	{
		MembershipTestContext context = new(fixture);
		for (int round = 0; round < Rounds; round++)
		{
			await using AppDbContext db = context.CreateContext();
			(TestMember first, TestMember second) = await TwoDevicesAsync(context, db);

			await RaceAsync(context, first, second, async raceDb =>
				await new DeviceTrustService().RevokeDeviceAsync(
					raceDb, first.Account.Id, first.Device.Id, first.Device.TrustVersion, second.Device.Id,
					context.Clock.GetUtcNow().UtcDateTime, first.Session.Id));

			SyncDeviceRegistrationEntity revoked = await db.SyncDeviceRegistrations.AsNoTracking()
				.SingleAsync(d => d.Id == second.Device.Id);
			Assert.Equal(second.Device.TrustVersion + 1, revoked.TrustVersion);
			Assert.NotNull(revoked.RevokedAtUtc);
		}
	}

	[Fact]
	public async Task ALogout_RacingTheHandshakesOfEveryDevice_EndsThatDevicesSession()
	{
		MembershipTestContext context = new(fixture);
		for (int round = 0; round < Rounds; round++)
		{
			await using AppDbContext db = context.CreateContext();
			(TestMember first, TestMember second) = await TwoDevicesAsync(context, db);

			await RaceAsync(context, first, second, async raceDb =>
				await new DeviceTrustService().LogOutDeviceAsync(
					raceDb, second.Account.Id, second.Device.Id, second.Session.Id, context.Clock.GetUtcNow().UtcDateTime));

			Assert.NotNull((await db.SyncDeviceSessions.AsNoTracking().SingleAsync(s => s.Id == second.Session.Id)).EndedAtUtc);
			Assert.Null((await db.SyncDeviceSessions.AsNoTracking().SingleAsync(s => s.Id == first.Session.Id)).EndedAtUtc);
		}
	}

	private static async Task<(TestMember First, TestMember Second)> TwoDevicesAsync(MembershipTestContext context, AppDbContext db)
	{
		TestMember first = await context.CreateMemberAsync(db);
		return (first, await context.AddDeviceAsync(db, first));
	}

	/// <summary>Any database error of either side fails the test; a handshake refused because its session ended does not.</summary>
	private static async Task RaceAsync(
		MembershipTestContext context, TestMember first, TestMember second, Func<AppDbContext, Task> operation)
	{
		Task<SyncResult<SyncHandshakeResponse>>[] handshakes =
		[
			.. new[] { first, second }.SelectMany(member => Enumerable.Range(0, HandshakesPerDevice)
				.Select(i => HandshakeOnOwnConnectionAsync(context, member, $"conn-{member.Device.Id}-{i}"))),
		];
		await using AppDbContext db = context.CreateContext();
		await operation(db);

		Assert.All(await Task.WhenAll(handshakes), answer => Assert.True(answer.Failure?.Code is null or SyncErrorCode.SessionExpired));
	}

	private static async Task<SyncResult<SyncHandshakeResponse>> HandshakeOnOwnConnectionAsync(
		MembershipTestContext context, TestMember member, string connectionId)
	{
		await using AppDbContext db = context.CreateContext();
		return await context.SyncSessions(db).HandshakeAsync(
			member.Principal, connectionId, new SyncHandshakeRequest(SyncProtocol.Version, SessionOf(member)));
	}

	internal static async Task WaitUntilBlockedByAsync(AppDbContext holder)
	{
		for (int attempt = 0; attempt < 100; attempt++)
		{
			int waiting = await holder.Database.SqlQuery<int>(
				$"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE pg_backend_pid() = ANY(pg_blocking_pids(pid))""").SingleAsync();
			if (waiting > 0)
			{
				return;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(50));
		}

		Assert.Fail("The operation never waited for the held lock.");
	}
}
