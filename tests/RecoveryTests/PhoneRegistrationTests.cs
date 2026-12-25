using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Numerics;
using Database.Context;
using Database.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Services.Repositories.User.Repository;
using Services.Token.Interface;
using Services.Token.Models;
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
		Users(db).Register(Registration(phone));

	private static UserService Users(AppDbContext db) =>
		new(new UserRepository(db), new IssuedTokens(), Options.Create(new AppSettings()));

	/// <summary>The check the controller runs before the action.</summary>
	private static bool PassesValidation(object payload) =>
		Validator.TryValidateObject(payload, new ValidationContext(payload), [], validateAllProperties: true);

	/// <summary>The same number in ways that are not the one stored form.</summary>
	public static TheoryData<string> RefusedForms() =>
	[
		$"{NewPhone()}\n",
		InDigitsFrom('\u0660', NewPhone()),
		InDigitsFrom('\u06f0', NewPhone()),
		InDigitsFrom('\uff10', NewPhone()),
	];

	private static string InDigitsFrom(char zero, string phone) =>
		string.Concat(phone.Select(c => c == '+' ? c : (char)(zero + (c - '0'))));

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

	[Theory]
	[MemberData(nameof(RefusedForms))]
	public async Task APhoneInAnotherForm_IsRefusedByEveryEndpoint(string phone)
	{
		await using AppDbContext db = fixture.CreateContext();

		Assert.False(PassesValidation(Registration(phone)));
		Assert.Equal((int)HttpStatusCode.BadRequest, (await Users(db).RequestSmsCode(new(phone, "device"))).StatusCode);
		Assert.Equal((int)HttpStatusCode.BadRequest, (await Users(db).VerifySmsCode(Verification(phone, "device"))).StatusCode);
		Assert.Equal((int)HttpStatusCode.Unauthorized, (await Users(db).Login(new(phone, "device", Guid.NewGuid()))).StatusCode);
	}

	/// <summary>Text no stored phone can hold: the database refuses the character, or the text has no UTF-8 form.</summary>
	public static TheoryData<string> UnstorableForms() => [$"{NewPhone()}\0", "\0", $"{NewPhone()}\ud800", $"\udc00{NewPhone()}"];

	[Theory]
	[MemberData(nameof(UnstorableForms), DisableDiscoveryEnumeration = true)]
	public async Task APhoneThatCannotBeStored_IsRefusedLikeAnyOtherInvalidOne(string phone)
	{
		await using AppDbContext db = fixture.CreateContext();

		Assert.False(PassesValidation(Registration(phone)));
		Assert.Equal((int)HttpStatusCode.BadRequest, (await Users(db).RequestSmsCode(new(phone, "device"))).StatusCode);
		Assert.Equal((int)HttpStatusCode.BadRequest, (await Users(db).VerifySmsCode(Verification(phone, "device"))).StatusCode);
	}

	[Theory]
	[MemberData(nameof(UnstorableForms), DisableDiscoveryEnumeration = true)]
	public async Task ALoginWithAPhoneThatCannotBeStored_IsRefusedAsWrongCredentials(string phone)
	{
		await using AppDbContext db = fixture.CreateContext();

		Assert.Equal((int)HttpStatusCode.Unauthorized, (await Users(db).Login(new(phone, "device", Guid.NewGuid()))).StatusCode);
	}

	[Fact]
	public async Task APhoneInTheStoredForm_IsAccepted_AndAnUnknownOneIsNotFound()
	{
		string phone = NewPhone();
		await using AppDbContext db = fixture.CreateContext();

		Assert.True(PassesValidation(Registration(phone)));
		Assert.True((await Users(db).RequestSmsCode(new(phone, "device"))).IsSuccess);
		Assert.Equal((int)HttpStatusCode.NotFound, (await Users(db).VerifySmsCode(Verification(phone, "device"))).StatusCode);
	}

	[Theory]
	[MemberData(nameof(RefusedForms))]
	public async Task AUserStoredUnderARefusedForm_StillSignsIn(string phone)
	{
		await using AppDbContext db = fixture.CreateContext();
		UserEntity user = new("Test", phone);
		db.Users.Add(user);
		await db.SaveChangesAsync();
		string deviceId = $"device-{Guid.NewGuid():N}";
		VerifySmsCodeDTO verification = Verification(phone, deviceId);

		Assert.True((await Users(db).RequestSmsCode(new(phone, deviceId))).IsSuccess);
		Assert.True(PassesValidation(verification));
		Result<SecretLoginCodeDTO> verified = await Users(db).VerifySmsCode(verification);
		Assert.True(verified.IsSuccess);
		Result<UserLoginResponseDTO> login = await Users(db).Login(new(phone, deviceId, verified.Data.SecretLoginCode));

		Assert.True(login.IsSuccess);
		Assert.Equal(user.Id, login.Data.UserId);
	}

	private static VerifySmsCodeDTO Verification(string phone, string deviceId) =>
		new() { Phone = phone, DeviceId = deviceId, SmsVerificationCode = "000000" };

	private sealed class IssuedTokens : ITokenService
	{
		public Task<TokensDTO> GenerateTokens(int userId, string deviceId) => Task.FromResult(new TokensDTO("access", "refresh"));
		public Task RevokeTokens(int userId) => throw new NotSupportedException();
		public Task<bool> ValidateAccessToken(string accessToken) => throw new NotSupportedException();
		public Task<bool> ValidateRefreshToken(string refreshToken) => throw new NotSupportedException();
	}
}
