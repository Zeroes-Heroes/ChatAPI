using Database.Context;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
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

	private static async Task WaitUntilBlockedByAsync(AppDbContext holder)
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

		Assert.Fail("The handshake never waited for the held account row.");
	}
}
