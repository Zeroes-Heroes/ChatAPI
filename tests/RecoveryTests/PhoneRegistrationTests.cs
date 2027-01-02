using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Numerics;
using Database.Context;
using Database.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Services.Repositories.User.Repository;
using Services.Token.Service;
using Services.Sessions.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using Microsoft.IdentityModel.JsonWebTokens;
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
	private static string NewPhone() => $"+1555{new BigInteger(Guid.NewGuid().ToByteArray(), isUnsigned: true)}";

	private static UserRegisterDTO Registration(string phone) =>
		new() { Phone = phone, Name = "Test", DeviceId = $"device-{Guid.NewGuid():N}" };

	/// <summary>One connection and one service each, as two replicas have.</summary>
	private static Task<Result> RegisterAsync(AppDbContext db, string phone) =>
		Users(db).Register(Registration(phone));

	private static UserService Users(AppDbContext db, string environment = "Development")
	{
		var options = Options.Create(new AppSettings
		{
			ASPNETCORE_ENVIRONMENT = environment, TokenSigningKey = new string('k', 64),
			TokenIssuer = "test-issuer", TokenAudience = "test-audience", TwillioVerificationSid = "test"
		});
		return new(new UserRepository(db), new TokenService(options), options);
	}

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

	private sealed class VerifyResponse(HttpStatusCode status, string body) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
			Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
	}

	private static void TwilioResponse(HttpStatusCode status, string body)
	{
		var http = new Twilio.Http.SystemNetHttpClient(new HttpClient(new VerifyResponse(status, body)));
		Twilio.TwilioClient.SetRestClient(new Twilio.Clients.TwilioRestClient("test", "test", httpClient: http));
	}

	[Theory]
	[InlineData("approved", true)]
	[InlineData("pending", false)]
	[InlineData("canceled", false)]
	[InlineData("expired", false)]
	[InlineData("unknown", false)]
	[InlineData(null, false)]
	public async Task OnlyAnApprovedCheckVerifiesTheDevice(string? status, bool approved)
	{
		await using var db = fixture.CreateContext();
		string phone = NewPhone();
		await RegisterAsync(db, phone);
		TwilioResponse(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new { status }));
		var result = await Users(db, "Production").VerifySmsCode(Verification(phone, "device"));
		Assert.Equal(approved, result.IsSuccess);
		Assert.Equal(approved, await db.UserDevices.AnyAsync(d => d.User!.Phone == phone && d.IsVerified));
	}

	[Theory]
	[InlineData(60200, "Wrong phone number.")]
	[InlineData(60203, "You can not send more codes at the moment. Please try again later.")]
	public async Task FailedSms_DoesNotReserveTheNumber_AndCheckErrorsDoNotVerify(int code, string error)
	{
		await using var db = fixture.CreateContext();
		string phone = NewPhone();
		var users = Users(db, "Production");
		TwilioResponse(HttpStatusCode.BadRequest, $$"""{"code":{{code}},"message":"test","status":400}""");
		Result failed = await users.Register(Registration(phone));
		Assert.Equal(400, failed.StatusCode);
		Assert.Equal(error, failed.Error);
		Assert.False(await db.Users.AnyAsync(u => u.Phone == phone));
		TwilioResponse(HttpStatusCode.OK, """{"status":"failed"}""");
		Assert.Equal(400, (await users.Register(Registration(phone))).StatusCode);
		TwilioResponse(HttpStatusCode.OK, """{"status":"pending"}""");
		Assert.Equal(201, (await users.Register(Registration(phone))).StatusCode);
		TwilioResponse(HttpStatusCode.BadRequest, """{"code":60200,"message":"test","status":400}""");
		Assert.Equal(400, (await users.VerifySmsCode(Verification(phone, "device"))).StatusCode);
		Assert.False(await db.UserDevices.AnyAsync(d => d.User!.Phone == phone && d.IsVerified));
	}

	[Fact]
	public async Task PreMigrationSharedCode_CannotAuthenticateEitherDevice()
	{
		await using var db = fixture.CreateContext();
		string phone = NewPhone();
		UserEntity user = new("Test", phone);
		Guid shared = Guid.NewGuid();
		foreach (string id in new[] { "owner", "second" })
			db.UserDevices.Add(new UserDeviceEntity(user, id) { IsVerified = true, UserLoginCode = new(0, shared) });
		await db.SaveChangesAsync();

		var users = Users(db);
		foreach (string id in new[] { "owner", "second" })
			Assert.Equal(401, (await users.Login(new(phone, id, shared))).StatusCode);
		var verified = await users.VerifySmsCode(Verification(phone, "owner"));
		Assert.True((await users.Login(new(phone, "owner", verified.Data.SecretLoginCode))).IsSuccess);
		Assert.Equal(401, (await users.Login(new(phone, "second", shared))).StatusCode);
	}

	[Fact]
	public async Task AnonymousLimits_SharePhoneBudgetsAcrossEndpointsAndDevices()
	{
		await using var db = fixture.CreateContext();
		var controller = new Turbo.Controllers.Authorization.Controller.AuthorizationController(Users(db));
		string phone = NewPhone();
		Assert.Equal(201, ((Microsoft.AspNetCore.Mvc.ObjectResult)await controller.Register(Registration(phone))).StatusCode);
		for (int i = 0; i < 2; i++)
			Assert.Equal(204, ((Microsoft.AspNetCore.Mvc.ObjectResult)await controller.RequestSmsCode(new(phone, $"device-{i}"))).StatusCode);
		Assert.Equal(429, ((Microsoft.AspNetCore.Mvc.StatusCodeResult)await controller.Register(Registration(phone))).StatusCode);
		Assert.Equal(429, ((Microsoft.AspNetCore.Mvc.StatusCodeResult)await controller.RequestSmsCode(new(phone, "other"))).StatusCode);
		Assert.Equal(204, ((Microsoft.AspNetCore.Mvc.ObjectResult)await controller.RequestSmsCode(new(NewPhone(), "other"))).StatusCode);
		for (int i = 0; i < 10; i++)
			Assert.Equal(401, ((Microsoft.AspNetCore.Mvc.ObjectResult)(await controller.Login(new(phone, $"device-{i}", Guid.NewGuid()))).Result!).StatusCode);
		Assert.Equal(429, ((Microsoft.AspNetCore.Mvc.StatusCodeResult)(await controller.VerifySmsCode(Verification(phone, "other"))).Result!).StatusCode);
		Assert.Equal(429, ((Microsoft.AspNetCore.Mvc.StatusCodeResult)(await controller.Login(new(phone, "other", Guid.NewGuid()))).Result!).StatusCode);
	}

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

	[Fact]
	public async Task ConcurrentVerifications_CreateOneDeviceAndOnlyTheLastCodeWorks()
	{
		string phone = NewPhone();
		await using var db = fixture.CreateContext();
		await RegisterAsync(db, phone);
		var codes = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
		{
			await using var other = fixture.CreateContext();
			return (await Users(other).VerifySmsCode(Verification(phone, "second"))).Data.SecretLoginCode;
		}));
		Assert.Equal(codes.Length, codes.Distinct().Count());
		Assert.Single(await db.UserDevices.Where(d => d.User!.Phone == phone && d.DeviceId == "second").ToListAsync());
		int successes = 0;
		foreach (Guid code in codes)
			if ((await Users(db).Login(new(phone, "second", code))).IsSuccess) successes++;
		Assert.Equal(1, successes);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Revocation_RequiresFreshSmsForLoginEnrollmentAndStartOver(bool linked)
	{
		using RecoveryTestContext ctx = new();
		await using var db = fixture.CreateContext();
		string phone = NewPhone();
		await RegisterAsync(db, phone);
		var users = Users(db);
		var ownerCode = (await users.VerifySmsCode(Verification(phone, "owner"))).Data.SecretLoginCode;
		var code = (await users.VerifySmsCode(Verification(phone, "second"))).Data.SecretLoginCode;
		Assert.NotEqual(ownerCode, code);
		Assert.False((await users.Login(new(phone, "owner", code))).IsSuccess);
		var login = (await users.Login(new(phone, "second", code))).Data;
		var token = new JsonWebToken(login.Tokens!.AccessToken);
		ClaimsPrincipal caller = new(new ClaimsIdentity(token.Claims, "test"));
		BootstrapCredential credential = BootstrapCredential.From(caller);
		BootstrapAuthorizationHandler handler = new(db);
		var before = new AuthorizationHandlerContext([BootstrapRequirement.Instance], caller, null);
		await handler.HandleAsync(before);
		Assert.True(before.HasSucceeded);

		var (spki, key) = TestData.NewDeviceKey();
		string id = TestData.NewId("dev"), instance = TestData.NewId("inst");
		var enrollment = ctx.Enrollment();
		var challenge = await enrollment.RequestEnrollmentChallengeAsync(db, login.UserId, id, "key", spki, instance);
		var tokens = await enrollment.RegisterDeviceAsync(db, credential, instance, RecoveryTestContext.Sign("chat-device-proof-v1", challenge, key), null);
		var account = await db.SyncAccounts.SingleAsync(a => a.Id == challenge.AccountContextId);
		var target = await db.SyncDeviceRegistrations.SingleAsync(d => d.Id == id);
		Assert.Equal((await db.UserDevices.SingleAsync(d => d.UserId == login.UserId && d.DeviceId == "second")).Id, target.UserDeviceId);
		if (!linked)
		{
			target.UserDeviceId = null;
			await db.SaveChangesAsync();
		}
		var owner = await TestData.CreateTrustedDeviceAsync(db, account, TestData.NewDeviceKey().Spki, "owner", false);
		var local = await TestData.CreateLocalInstanceAsync(db, owner);
		var session = await TestData.CreateSessionAsync(db, account, owner, local, "test-token");
		await ctx.Trust.RevokeDeviceAsync(db, account.Id, owner.Id, owner.TrustVersion, id, DateTime.UtcNow, session.Id);
		db.ChangeTracker.Clear();
		var rejected = await users.Login(new(phone, "second", code));
		Assert.Equal(401, rejected.StatusCode);
		Assert.Equal("SmsVerificationRequired", rejected.Error);
		Assert.Equal(linked, (await users.Login(new(phone, "owner", ownerCode))).IsSuccess);
		Assert.Null((await db.SyncDeviceSessions.FindAsync(session.Id))!.EndedAtUtc);
		Assert.NotNull((await db.SyncDeviceSessions.FindAsync(tokens.Session.SessionId))!.EndedAtUtc);
		DefaultHttpContext http = new();
		var after = new AuthorizationHandlerContext([BootstrapRequirement.Instance], caller, http);
		await handler.HandleAsync(after);
		Assert.False(after.HasSucceeded);
		Assert.Equal("true", http.Response.Headers[BootstrapCredential.RejectionHeader].ToString());
		await Assert.ThrowsAsync<SmsVerificationRequiredException>(() => ctx.Accounts.StartNewAccountContextAsync(db, credential, "old", DateTime.UtcNow));
		Assert.Null((await db.SyncAccounts.FindAsync(account.Id))!.EndedAtUtc);

		var fresh = (await users.VerifySmsCode(Verification(phone, "second"))).Data.SecretLoginCode;
		Assert.NotEqual(code, fresh);
		Assert.False((await users.Login(new(phone, "second", code))).IsSuccess);
		var renewed = (await users.Login(new(phone, "second", fresh))).Data;
		var current = BootstrapCredential.From(new(new ClaimsIdentity(new JsonWebToken(renewed.Tokens!.AccessToken).Claims, "test")));
		var next = await ctx.Accounts.StartNewAccountContextAsync(db, current, "new", DateTime.UtcNow);
		var pending = await enrollment.RequestEnrollmentChallengeAsync(db, login.UserId, TestData.NewId("dev"), "key", spki, TestData.NewId("inst"));
		Assert.Equal(next.Id, pending.AccountContextId);
		var pendingInstance = await db.SyncDeviceChallenges.Where(c => c.Id == pending.ChallengeId).Select(c => c.LocalInstanceId).SingleAsync();
		await Assert.ThrowsAsync<SmsVerificationRequiredException>(() => enrollment.RegisterDeviceAsync(db, credential, pendingInstance!,
			RecoveryTestContext.Sign("chat-device-proof-v1", pending, key), null));
	}
}
