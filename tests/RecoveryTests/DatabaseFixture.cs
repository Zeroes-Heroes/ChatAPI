using Database.Context;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace RecoveryTests;

/// <summary>
/// Same pattern as the stage 02/04/05 suites: a real disposable PostgreSQL the full migration chain is
/// applied to once, on this stage's own port/database so no suite shares rows with another.
/// </summary>
public sealed class DatabaseFixture : IDisposable
{
	public string ConnectionString { get; }

	public DatabaseFixture()
	{
		string host = Environment.GetEnvironmentVariable("RECOVERYTESTS_PG_HOST") ?? "127.0.0.1";
		string port = Environment.GetEnvironmentVariable("RECOVERYTESTS_PG_PORT") ?? "55436";
		string username = Environment.GetEnvironmentVariable("RECOVERYTESTS_PG_USER") ?? "postgres";
		string database = Environment.GetEnvironmentVariable("RECOVERYTESTS_PG_DB") ?? "chatapp_plan06_recovery_test";
		ConnectionString = $"Host={host};Port={port};Username={username};Database={database}";

		using AppDbContext migrateContext = CreateContext();
		migrateContext.Database.Migrate();
	}

	public AppDbContext CreateContext()
	{
		DbContextOptionsBuilder<AppDbContext> optionsBuilder = new();
		optionsBuilder.UseNpgsql(ConnectionString);
		return new AppDbContext(optionsBuilder.Options);
	}

	public async Task<Services.Sessions.Authorization.BootstrapCredential> BootstrapAsync(int userId)
	{
		await using AppDbContext db = CreateContext();
		Database.Entities.UserDeviceEntity? device = await db.UserDevices.FirstOrDefaultAsync(d => d.UserId == userId);
		if (device is null)
		{
			device = new($"device-{Guid.NewGuid():N}") { UserId = userId, VerificationId = Guid.NewGuid(), IsVerified = true };
			db.UserDevices.Add(device);
			await db.SaveChangesAsync();
		}
		return new(userId, device.DeviceId, device.VerificationId!.Value);
	}

	public void Dispose()
	{
	}
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
	public const string Name = "Recovery database collection";
}
