using Database.Context;
using Database.Entities.Sync;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace ServerDataTests;

/// <summary>
/// The relational shape of the stage-17 clock evidence (docs/sync-clock.md), proved at the database level
/// like every other composite binding in this suite: a sample can only ever name a registration of its own
/// account and a SQLite copy of that same registration, and it can never carry a server interval that runs
/// backwards. A "globally unique id" foreign key alone would catch none of these.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class ClockSampleIntegrityTests(DatabaseFixture fixture)
{
	private static readonly DateTime ClientSent = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

	private static SyncClockSampleEntity Sample(
		string accountId, string deviceRegistrationId, string localInstanceId,
		int serverReceivedOffsetMs = 20, int serverSentOffsetMs = 30) =>
		new(TestData.NewId("clock"), accountId, deviceRegistrationId, localInstanceId, "conn-1",
			ClientSent,
			ClientSent.AddMilliseconds(serverReceivedOffsetMs),
			ClientSent.AddMilliseconds(serverSentOffsetMs));

	[Fact]
	public async Task Sample_OfTheCallersOwnDeviceAndInstance_IsStored()
	{
		using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		(SyncDeviceRegistrationEntity device, SyncLocalInstanceEntity instance) = await TestData.CreateDeviceAsync(db, account);

		SyncClockSampleEntity sample = Sample(account.Id, device.Id, instance.Id);
		db.SyncClockSamples.Add(sample);
		await db.SaveChangesAsync();

		SyncClockSampleEntity stored = await db.SyncClockSamples.AsNoTracking().SingleAsync(s => s.Id == sample.Id);
		Assert.Equal("conn-1", stored.ConnectionId);
		Assert.Equal(ClientSent, stored.ClientSentAtUtc);
		Assert.True(stored.ServerSentAtUtc >= stored.ServerReceivedAtUtc);
	}

	[Fact]
	public async Task Sample_WithADeviceRegistrationFromAnotherAccount_IsRejected()
	{
		using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity owningAccount = await TestData.CreateAccountAsync(db);
		SyncAccountEntity otherAccount = await TestData.CreateAccountAsync(db);
		(SyncDeviceRegistrationEntity otherDevice, SyncLocalInstanceEntity otherInstance) = await TestData.CreateDeviceAsync(db, otherAccount);

		// The registration and copy genuinely exist - they just belong to someone else, which is exactly
		// the "one account's device launders another's clock" shape the composite key exists to stop.
		db.SyncClockSamples.Add(Sample(owningAccount.Id, otherDevice.Id, otherInstance.Id));

		DbUpdateException exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
		Assert.IsType<PostgresException>(exception.InnerException);
		Assert.Equal("23503", ((PostgresException)exception.InnerException!).SqlState); // foreign_key_violation
	}

	[Fact]
	public async Task Sample_WithALocalInstanceFromAnotherRegistration_IsRejected()
	{
		using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		(SyncDeviceRegistrationEntity device, _) = await TestData.CreateDeviceAsync(db, account);
		SyncAccountEntity otherAccount = await TestData.CreateAccountAsync(db);
		(_, SyncLocalInstanceEntity otherInstance) = await TestData.CreateDeviceAsync(db, otherAccount);

		db.SyncClockSamples.Add(Sample(account.Id, device.Id, otherInstance.Id));

		DbUpdateException exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
		Assert.IsType<PostgresException>(exception.InnerException);
		Assert.Equal("23503", ((PostgresException)exception.InnerException!).SqlState);
	}

	[Fact]
	public async Task Sample_WithServerInstantsOutOfOrder_IsRejected()
	{
		using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		(SyncDeviceRegistrationEntity device, SyncLocalInstanceEntity instance) = await TestData.CreateDeviceAsync(db, account);

		// Answered before it arrived: evidence whose own interval is inverted is not evidence.
		db.SyncClockSamples.Add(Sample(
			account.Id, device.Id, instance.Id, serverReceivedOffsetMs: 30, serverSentOffsetMs: 20));

		DbUpdateException exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
		Assert.IsType<PostgresException>(exception.InnerException);
		Assert.Equal("23514", ((PostgresException)exception.InnerException!).SqlState); // check_violation
	}
}
