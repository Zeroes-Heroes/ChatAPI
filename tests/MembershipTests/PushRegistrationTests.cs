using System.Net;
using System.Net.Http.Json;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Services.DeviceNotificationConfig.Interface;
using Services.DeviceNotificationConfig.Models;
using Services.Extensions;
using Services.Sessions.Authorization;
using Services.Sessions.Interface;
using Services.Sessions.Service;
using Services.Utilities;
using Turbo.Controllers.DeviceSession.Controller;
using WireContracts = Services.Sync.Contracts;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The per account–device push binding behind <c>/notification</c>, against the real trust checker and a
/// real PostgreSQL: registration never touches the explicit setting, a token lives on one registration,
/// and logout (<c>POST /device-session/logout</c>) ends the binding and the device's sessions without
/// forgetting the setting.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class PushRegistrationTests(DatabaseFixture fixture)
{
	private static string NewToken() => $"token-{Guid.NewGuid():N}";

	/// <summary>Binds <paramref name="member"/> and ends that binding by moving its token to another account, the way a binding ends while the session stays live.</summary>
	/// <remarks>Each call runs on its own context, as each request does, so the caller's context holds no stale binding.</remarks>
	private static async Task<string> EndBindingAsync(MembershipTestContext context, TestMember member, bool enabled = true)
	{
		string token = NewToken();
		await using (AppDbContext memberDb = context.CreateContext())
		{
			IDeviceNotificationConfig registrations = context.PushRegistrations(memberDb);
			await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(token, "ios"));
			if (!enabled)
			{
				await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false));
			}
		}

		await using AppDbContext otherDb = context.CreateContext();
		TestMember other = await context.CreateMemberAsync(otherDb);
		await context.PushRegistrations(otherDb).SubscribeDeviceForNotification(other.Principal, new DeviceNotificationDTO(token, "ios"));
		Assert.NotNull((await BindingAsync(context, member)).EndedAtUtc);
		return token;
	}

	private static async Task<SyncPushRegistrationEntity> BindingAsync(MembershipTestContext context, TestMember member)
	{
		await using AppDbContext read = context.CreateContext();
		return await read.SyncPushRegistrations.AsNoTracking().SingleAsync(r => r.DeviceRegistrationId == member.Device.Id);
	}

	[Fact]
	public async Task FirstRegistration_StartsEnabled()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);

		Assert.True((await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "IOS"))).IsSuccess);

		Result<DeviceNotificationResponseDeviceData> state = await registrations.GetDeviceDataForNotification(member.Principal);
		Assert.True(state.IsSuccess);
		Assert.True(state.Data.IsNotificationEnabled);
		Assert.Equal(OperatingSystemType.ios, (await BindingAsync(context, member)).Platform);
	}

	[Fact]
	public async Task TokenRotation_KeepsAnExplicitOff()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);

		await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "android"));
		Assert.True((await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false))).IsSuccess);

		string rotated = NewToken();
		Assert.True((await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(rotated, "android"))).IsSuccess);

		SyncPushRegistrationEntity binding = await BindingAsync(context, member);
		Assert.Equal(rotated, binding.Token);
		Assert.False(binding.NotificationsEnabled);
		Assert.Null(binding.EndedAtUtc);
	}

	[Fact]
	public async Task SameTokenUnderAnotherAccount_EndsTheOldBinding()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember first = await context.CreateMemberAsync(db);
		TestMember second = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);
		string token = NewToken();

		await registrations.SubscribeDeviceForNotification(first.Principal, new DeviceNotificationDTO(token, "ios"));
		Assert.True((await registrations.SubscribeDeviceForNotification(second.Principal, new DeviceNotificationDTO(token, "ios"))).IsSuccess);

		Assert.NotNull((await BindingAsync(context, first)).EndedAtUtc);
		Assert.Null((await BindingAsync(context, second)).EndedAtUtc);
		Assert.Equal(HttpStatusCode.NotFound, (HttpStatusCode)(await registrations.GetDeviceDataForNotification(first.Principal)).StatusCode);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task AnExistingBindingMovingToATokenHeldByAnotherAccount_EndsThatBinding_InEitherKeyOrder(bool callerKeySortsFirst)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember a = await context.CreateMemberAsync(db);
		TestMember b = await context.CreateMemberAsync(db);
		(TestMember caller, TestMember holder) = (string.CompareOrdinal(a.Device.Id, b.Device.Id) < 0) == callerKeySortsFirst ? (a, b) : (b, a);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);
		string token = NewToken();

		await EndBindingAsync(context, caller);
		await registrations.SubscribeDeviceForNotification(holder.Principal, new DeviceNotificationDTO(token, "ios"));

		Assert.True((await registrations.SubscribeDeviceForNotification(caller.Principal, new DeviceNotificationDTO(token, "ios"))).IsSuccess);

		SyncPushRegistrationEntity moved = await BindingAsync(context, caller);
		Assert.Equal(token, moved.Token);
		Assert.Null(moved.EndedAtUtc);
		Assert.NotNull((await BindingAsync(context, holder)).EndedAtUtc);
		Assert.Equal(HttpStatusCode.NotFound, (HttpStatusCode)(await registrations.GetDeviceDataForNotification(holder.Principal)).StatusCode);
	}

	[Fact]
	public async Task ChangeStatus_OnAnEndedBinding_IsNotFound_AndKeepsTheSetting()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);

		await EndBindingAsync(context, member);

		Assert.Equal(HttpStatusCode.NotFound,
			(HttpStatusCode)(await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false))).StatusCode);
		Assert.True((await BindingAsync(context, member)).NotificationsEnabled);
	}

	[Fact]
	public async Task AnEndedBinding_ReRegistered_KeepsTheSetting()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);

		string token = await EndBindingAsync(context, member, enabled: false);
		Assert.Equal(HttpStatusCode.NotFound, (HttpStatusCode)(await registrations.GetDeviceDataForNotification(member.Principal)).StatusCode);

		await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(token, "ios"));

		SyncPushRegistrationEntity binding = await BindingAsync(context, member);
		Assert.Null(binding.EndedAtUtc);
		Assert.False(binding.NotificationsEnabled);
	}

	[Fact]
	public async Task ChangeStatus_IsIdempotent_AndNeedsABinding()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);

		Assert.Equal(HttpStatusCode.NotFound,
			(HttpStatusCode)(await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false))).StatusCode);

		await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "ios"));
		Assert.True((await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false))).IsSuccess);
		Assert.True((await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false))).IsSuccess);
		Assert.False((await BindingAsync(context, member)).NotificationsEnabled);
	}

	[Theory]
	[InlineData("", "ios")]
	[InlineData("token", "windows")]
	public async Task Subscribe_RefusesAMissingTokenOrAnUnknownPlatform(string token, string os)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		Result result = await context.PushRegistrations(db).SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(token, os));

		Assert.Equal(HttpStatusCode.BadRequest, (HttpStatusCode)result.StatusCode);
		Assert.False(await db.SyncPushRegistrations.AnyAsync(r => r.DeviceRegistrationId == member.Device.Id));
	}

	[Fact]
	public async Task Subscribe_FromARevokedDevice_IsRefused()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		await db.SyncDeviceRegistrations.Where(d => d.Id == member.Device.Id).ExecuteUpdateAsync(u => u
			.SetProperty(d => d.TrustState, DeviceTrustState.Revoked)
			.SetProperty(d => d.RevokedAtUtc, context.Clock.GetUtcNow().UtcDateTime)
			.SetProperty(d => d.TrustVersion, d => d.TrustVersion + 1));

		Result result = await context.PushRegistrations(db).SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "ios"));

		Assert.Equal(HttpStatusCode.Unauthorized, (HttpStatusCode)result.StatusCode);
		Assert.False(await db.SyncPushRegistrations.AnyAsync(r => r.DeviceRegistrationId == member.Device.Id));
	}

	[Fact]
	public async Task Endpoints_WorkWithAnAppSessionToken_ThatHasNoLegacyDeviceClaim()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		Assert.Null(member.Principal.FindFirst(CustomClaimTypes.DeviceId));

		await using var app = await TestReplica.StartAsync(fixture, context.Clock, member.Principal);
		using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };
		using HttpResponseMessage subscribe = await client.PostAsJsonAsync("/notification", new DeviceNotificationDTO(NewToken(), "ios"));
		Assert.Equal(HttpStatusCode.OK, subscribe.StatusCode);
		using HttpResponseMessage change = await client.PutAsJsonAsync("/notification", new ChangeStatusRequest(false));
		Assert.Equal(HttpStatusCode.OK, change.StatusCode);
		using HttpResponseMessage state = await client.GetAsync("/notification");
		Assert.Equal(HttpStatusCode.OK, state.StatusCode);
		Assert.False((await state.Content.ReadFromJsonAsync<DeviceNotificationResponseDeviceData>())!.IsNotificationEnabled);
	}

	[Fact]
	public async Task Logout_NotifiesTheEndedSession_AndForbidsTheOldToken()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);
		await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "ios"));
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		RecordingRevocationNotifier notifier = new();

		await using var app = await TestReplica.StartAsync(fixture, context.Clock, member.Principal, notifier: notifier);
		using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };
		using HttpResponseMessage logout = await client.PostAsync("/device-session/logout", null);
		Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

		Assert.Equal([(member.Session.Id, WireContracts.SessionControlReason.Expired)], notifier.Calls);
		Assert.Equal(HttpStatusCode.Unauthorized,
			(HttpStatusCode)(await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "ios"))).StatusCode);
		Assert.NotNull((await BindingAsync(context, member)).EndedAtUtc);
		using HttpResponseMessage repeat = await client.PostAsync("/device-session/logout", null);
		using HttpResponseMessage subscribe = await client.PostAsJsonAsync("/notification", new DeviceNotificationDTO(NewToken(), "ios"));
		foreach (HttpResponseMessage response in new[] { repeat, subscribe })
		{
			Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
			Assert.Equal(SessionTrustRejectionHeader.Value, Assert.Single(response.Headers.GetValues(SessionTrustRejectionHeader.Name)));
		}
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Logout_RacingAnInFlightRegistration_NeverLeavesAnActiveBindingBehind(bool registrationFirst)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		MembershipTestContext logoutStarted = new(fixture, context.Clock.GetUtcNow());
		context.Clock.Advance(TimeSpan.FromSeconds(1));

		await using AppDbContext holderDb = context.CreateContext();
		await using AppDbContext registerDb = context.CreateContext();
		await using AppDbContext logoutDb = context.CreateContext();
		int registerPid = await BackendPidAsync(registerDb);
		int logoutPid = await BackendPidAsync(logoutDb);

		Task<Result> register;
		Task<ActionResult> logout;
		await using (IDbContextTransaction hold = await holderDb.Database.BeginTransactionAsync())
		{
			await holderDb.Database.ExecuteSqlInterpolatedAsync(
				$"""SELECT 1 FROM "SyncDeviceRegistrations" WHERE "Id" = {member.Device.Id} FOR UPDATE""");

			Task<Result> StartRegister() => context.PushRegistrations(registerDb)
				.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "ios"));
			Task<ActionResult> StartLogout() => LogoutController(logoutStarted, logoutDb, new RecordingRevocationNotifier(), member.Principal).Logout(default);

			if (registrationFirst)
			{
				register = StartRegister();
				await WaitUntilWaitingOnALockAsync(db, registerPid);
				logout = StartLogout();
				await WaitUntilWaitingOnALockAsync(db, logoutPid);
			}
			else
			{
				logout = StartLogout();
				await WaitUntilWaitingOnALockAsync(db, logoutPid);
				register = StartRegister();
				await WaitUntilWaitingOnALockAsync(db, registerPid);
			}

			await hold.CommitAsync();
		}

		Result registered = await register;
		Assert.IsType<NoContentResult>(await logout);

		await using AppDbContext verify = context.CreateContext();
		Assert.NotNull((await verify.SyncDeviceSessions.AsNoTracking().SingleAsync(s => s.Id == member.Session.Id)).EndedAtUtc);
		SyncPushRegistrationEntity? binding = await verify.SyncPushRegistrations.AsNoTracking().SingleOrDefaultAsync(r => r.DeviceRegistrationId == member.Device.Id);
		if (registrationFirst)
		{
			Assert.True(registered.IsSuccess);
			Assert.NotNull(binding?.EndedAtUtc);
		}
		else
		{
			Assert.Equal(HttpStatusCode.Unauthorized, (HttpStatusCode)registered.StatusCode);
			Assert.Null(binding);
		}
	}

	[Fact]
	public async Task ARegistrationThatWaitedWhileAnotherDeviceBoundTheSameToken_StillTakesTheTokenOver()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember waiting = await context.CreateMemberAsync(db);
		TestMember holder = await context.CreateMemberAsync(db);
		string token = NewToken();

		await using AppDbContext ownerDb = context.CreateContext();
		await using AppDbContext waitingDb = context.CreateContext();
		int waitingPid = await BackendPidAsync(waitingDb);
		Task<Result> register;
		await using (IDbContextTransaction owner = await ownerDb.Database.BeginTransactionAsync())
		{
			await ownerDb.Database.ExecuteSqlInterpolatedAsync(
				$"""SELECT 1 FROM "SyncAccounts" WHERE "Id" = {waiting.Account.Id} FOR UPDATE""");
			register = context.PushRegistrations(waitingDb)
				.SubscribeDeviceForNotification(waiting.Principal, new DeviceNotificationDTO(token, "ios"));
			await WaitUntilWaitingOnALockAsync(db, waitingPid);

			context.Clock.Advance(TimeSpan.FromSeconds(1));
			await using AppDbContext holderDb = context.CreateContext();
			Assert.True((await context.PushRegistrations(holderDb)
				.SubscribeDeviceForNotification(holder.Principal, new DeviceNotificationDTO(token, "ios"))).IsSuccess);
			await owner.CommitAsync();
		}

		Assert.True((await register).IsSuccess);
		Assert.NotNull((await BindingAsync(context, holder)).EndedAtUtc);
		Assert.Null((await BindingAsync(context, waiting)).EndedAtUtc);
	}

	private static DeviceSessionController LogoutController(
		MembershipTestContext context, AppDbContext db, ISessionRevocationNotifier notifier, System.Security.Claims.ClaimsPrincipal principal) =>
		new(db, null!, null!, new DeviceTrustService(), notifier, context.Clock, NullLogger<DeviceSessionController>.Instance)
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } },
		};

	private static async Task<int> BackendPidAsync(AppDbContext db)
	{
		await db.Database.OpenConnectionAsync();
		await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
		command.CommandText = "SELECT pg_backend_pid()";
		return Convert.ToInt32(await command.ExecuteScalarAsync());
	}

	private static async Task WaitUntilWaitingOnALockAsync(AppDbContext observer, int pid)
	{
		await observer.Database.OpenConnectionAsync();
		DateTime deadline = DateTime.UtcNow.AddSeconds(10);
		while (true)
		{
			await using System.Data.Common.DbCommand command = observer.Database.GetDbConnection().CreateCommand();
			command.CommandText = $"SELECT wait_event_type FROM pg_stat_activity WHERE pid = {pid}";
			if (await command.ExecuteScalarAsync() as string == "Lock")
			{
				return;
			}

			Assert.True(DateTime.UtcNow < deadline, $"Backend {pid} never waited on a lock.");
			await Task.Delay(20);
		}
	}

	private sealed class RecordingRevocationNotifier : ISessionRevocationNotifier
	{
		public List<(string SessionId, WireContracts.SessionControlReason Reason)> Calls { get; } = [];

		public Task NotifySessionRevokedAsync(string sessionId, WireContracts.SessionControlReason reason, CancellationToken ct = default)
		{
			Calls.Add((sessionId, reason));
			return Task.CompletedTask;
		}

		public Task NotifyAllSessionsRevokedAsync(IReadOnlyList<string> sessionIds, WireContracts.SessionControlReason reason, CancellationToken ct = default)
		{
			Calls.AddRange(sessionIds.Select(id => (id, reason)));
			return Task.CompletedTask;
		}
	}
}
