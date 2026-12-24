using System.Numerics;
using Database.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Services.Repositories.User.Repository;
using Services.User.Models;
using Services.User.Service;
using Services.Utilities;
using Services.Utilities.Models;
using Xunit;

namespace RecoveryTests;

/// <summary>A phone belongs to one user, however many registrations for it arrive at once and at whichever replica.</summary>
[Collection(DatabaseCollection.Name)]
public class PhoneRegistrationTests(DatabaseFixture fixture)
{
	static PhoneRegistrationTests()
	{
		// Development sends no SMS.
		IConfiguration configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> { ["ASPNETCORE_ENVIRONMENT"] = "Development" })
			.Build();
		ServiceLocator.Configure(new ServiceCollection().AddSingleton(configuration).BuildServiceProvider());
	}

	private static string NewPhone() => $"+1555{new BigInteger(Guid.NewGuid().ToByteArray(), isUnsigned: true)}";

	private static UserRegisterDTO Registration(string phone) =>
		new() { Phone = phone, Name = "Test", DeviceId = $"device-{Guid.NewGuid():N}" };

	/// <summary>One connection and one service each, as two replicas have.</summary>
	private static Task<Result> RegisterAsync(AppDbContext db, string phone) =>
		new UserService(new UserRepository(db), null!, Options.Create(new AppSettings())).Register(Registration(phone));

	[Fact]
	public async Task ConcurrentRegistrationsOfOnePhone_CreateOneUser_AndTheOthersAreToldItIsInUse()
	{
		string phone = NewPhone();
		List<AppDbContext> contexts = [.. Enumerable.Range(0, 8).Select(_ => fixture.CreateContext())];
		try
		{
			// Open connections first, so the registrations overlap instead of following each other.
			foreach (AppDbContext context in contexts)
			{
				await context.Database.OpenConnectionAsync();
			}

			Result[] results = await Task.WhenAll(contexts.Select(context => Task.Run(() => RegisterAsync(context, phone))));

			Assert.Single(results, r => r.IsSuccess);
			Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Equal("This number is already in use.", r.Error));
		}
		finally
		{
			foreach (AppDbContext context in contexts)
			{
				await context.DisposeAsync();
			}
		}

		await using AppDbContext verify = fixture.CreateContext();
		Assert.Equal(1, await verify.Users.CountAsync(u => u.Phone == phone));
	}

	[Fact]
	public async Task ARepeatedRegistration_IsRefused_AndAnotherPhoneIsNot()
	{
		string phone = NewPhone();
		await using AppDbContext db = fixture.CreateContext();

		Assert.True((await RegisterAsync(db, phone)).IsSuccess);
		Assert.False((await RegisterAsync(db, phone)).IsSuccess);
		Assert.True((await RegisterAsync(db, NewPhone())).IsSuccess);

		Assert.Equal(1, await db.Users.CountAsync(u => u.Phone == phone));
	}
}
