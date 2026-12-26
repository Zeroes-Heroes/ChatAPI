using Database.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MembershipTests;

/// <summary>
/// Same pattern as the stage 02/04/05/06 suites: a real disposable PostgreSQL the full migration chain is
/// applied to once, on this stage's own port/database so no suite shares rows with another.
/// </summary>
public class DatabaseFixture : IDisposable
{
	public string ConnectionString { get; }

	public DatabaseFixture() : this(MembershipDatabase)
	{
	}

	protected DatabaseFixture(string database)
	{
		string host = Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PG_HOST") ?? "127.0.0.1";
		string port = Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PG_PORT") ?? "55437";
		string username = Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PG_USER") ?? "postgres";
		ConnectionString = $"Host={host};Port={port};Username={username};Database={database}";

		using AppDbContext migrateContext = CreateContext();
		migrateContext.Database.Migrate();
	}

	protected static string MembershipDatabase =>
		Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PG_DB") ?? "chatapp_plan07_membership_test";

	public AppDbContext CreateContext(params IInterceptor[] interceptors)
	{
		DbContextOptionsBuilder<AppDbContext> optionsBuilder = new();
		optionsBuilder.UseNpgsql(ConnectionString).AddInterceptors(interceptors);
		return new AppDbContext(optionsBuilder.Options);
	}

	public async Task<Services.Sessions.Authorization.BootstrapCredential> BootstrapAsync(int userId)
	{
		await using AppDbContext db = CreateContext();
		Database.Entities.UserDeviceEntity? device = await db.UserDevices.FirstOrDefaultAsync(d => d.UserId == userId && d.VerificationId != null);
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
	public const string Name = "Membership database collection";
}

/// <summary>
/// For tests whose code under test purges every chat's and account's rows: their own database, so the
/// purge reaches no other test's fixture rows.
/// </summary>
public sealed class RetentionDatabaseFixture() : DatabaseFixture(
	Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_RETENTION_PG_DB") ?? $"{MembershipDatabase}_retention");

[CollectionDefinition(Name)]
public sealed class RetentionDatabaseCollection : ICollectionFixture<RetentionDatabaseFixture>
{
	public const string Name = "Membership retention database collection";
}

/// <summary>
/// For the random lives of groups: they also run the journal retention, and leave more sessions than the
/// retention tests can sweep past.
/// </summary>
public sealed class LifeDatabaseFixture() : DatabaseFixture(
	Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_LIFE_PG_DB") ?? $"{MembershipDatabase}_life");

[CollectionDefinition(Name)]
public sealed class LifeDatabaseCollection : ICollectionFixture<LifeDatabaseFixture>
{
	public const string Name = "Membership life database collection";
}

/// <summary>
/// For the push dispatcher tests: a claim takes every due task of its database, so the tasks every
/// accepted message writes in the shared database must not be claimable here.
/// </summary>
public sealed class PushDatabaseFixture() : DatabaseFixture(
	Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PUSH_PG_DB") ?? $"{MembershipDatabase}_push");

[CollectionDefinition(Name)]
public sealed class PushDatabaseCollection : ICollectionFixture<PushDatabaseFixture>
{
	public const string Name = "Membership push database collection";
}

/// <summary>
/// For the master-secret rewrap tests: a rewrap takes every record of its database that an older master
/// secret protects, and the other suites know only one secret version.
/// </summary>
public sealed class RewrapDatabaseFixture() : DatabaseFixture(
	Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_REWRAP_PG_DB") ?? $"{MembershipDatabase}_rewrap");

[CollectionDefinition(Name)]
public sealed class RewrapDatabaseCollection : ICollectionFixture<RewrapDatabaseFixture>
{
	public const string Name = "Membership rewrap database collection";
}
