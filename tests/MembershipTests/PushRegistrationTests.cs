using System.Net;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Services.DeviceNotificationConfig.Interface;
using Services.DeviceNotificationConfig.Models;
using Services.Extensions;
using Services.Utilities;
using Turbo.Controllers.DeviceNotificationConfig.Controller;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The per account–device push binding behind <c>/notification</c>, against the real trust checker and a
/// real PostgreSQL: registration never touches the explicit setting, a token lives on one registration,
/// and logout ends the binding without forgetting the setting.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class PushRegistrationTests(DatabaseFixture fixture)
{
	private static string NewToken() => $"token-{Guid.NewGuid():N}";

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

		await registrations.SubscribeDeviceForNotification(caller.Principal, new DeviceNotificationDTO(NewToken(), "ios"));
		await registrations.UnsubscribeDeviceFromNotification(caller.Principal);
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

		await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(NewToken(), "ios"));
		await registrations.UnsubscribeDeviceFromNotification(member.Principal);

		Assert.Equal(HttpStatusCode.NotFound,
			(HttpStatusCode)(await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false))).StatusCode);
		Assert.True((await BindingAsync(context, member)).NotificationsEnabled);
	}

	[Fact]
	public async Task Unsubscribe_EndsTheBinding_AndAReRegistrationKeepsTheSetting()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		IDeviceNotificationConfig registrations = context.PushRegistrations(db);
		string token = NewToken();

		await registrations.SubscribeDeviceForNotification(member.Principal, new DeviceNotificationDTO(token, "ios"));
		await registrations.ChangeDeviceNotificationStatus(member.Principal, new ChangeStatusRequest(false));

		Assert.True((await registrations.UnsubscribeDeviceFromNotification(member.Principal)).IsSuccess);
		Assert.True((await registrations.UnsubscribeDeviceFromNotification(member.Principal)).IsSuccess);
		Assert.NotNull((await BindingAsync(context, member)).EndedAtUtc);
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

		NotificationController controller = new(context.PushRegistrations(db))
		{
			ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = member.Principal } },
		};

		Assert.IsType<OkResult>(await controller.SubscribeForNotification(new DeviceNotificationDTO(NewToken(), "ios"), default));
		Assert.IsType<OkResult>(await controller.ChangeNotificationStatus(new ChangeStatusRequest(false), default));
		OkObjectResult state = Assert.IsType<OkObjectResult>(await controller.GetPushNotificationDeviceData(default));
		Assert.False(Assert.IsType<DeviceNotificationResponseDeviceData>(state.Value).IsNotificationEnabled);
		Assert.IsType<NoContentResult>(await controller.UnsubscribeFromNotification(default));
		Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(await controller.GetPushNotificationDeviceData(default)).StatusCode);
	}
}
