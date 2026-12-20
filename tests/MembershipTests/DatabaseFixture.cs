using Database.Context;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MembershipTests;

/// <summary>
/// Same pattern as the stage 02/04/05/06 suites: a real disposable PostgreSQL the full migration chain is
/// applied to once, on this stage's own port/database so no suite shares rows with another.
/// </summary>
public class DatabaseFixture : IDisposable
{
	public string ConnectionString { get; }

	public DatabaseFixture() : this("MEMBERSHIPTESTS_PG_DB", "chatapp_plan07_membership_test")
	{
	}

	protected DatabaseFixture(string databaseVariable, string defaultDatabase)
	{
		string host = Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PG_HOST") ?? "127.0.0.1";
		string port = Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PG_PORT") ?? "55437";
		string username = Environment.GetEnvironmentVariable("MEMBERSHIPTESTS_PG_USER") ?? "postgres";
		string database = Environment.GetEnvironmentVariable(databaseVariable) ?? defaultDatabase;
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
public sealed class RetentionDatabaseFixture() : DatabaseFixture("MEMBERSHIPTESTS_RETENTION_PG_DB", "chatapp_plan07_membership_retention_test");

[CollectionDefinition(Name)]
public sealed class RetentionDatabaseCollection : ICollectionFixture<RetentionDatabaseFixture>
{
	public const string Name = "Membership retention database collection";
}
