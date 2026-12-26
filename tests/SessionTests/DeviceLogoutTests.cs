using Database.Context;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Services.Sessions;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Sync.Contracts;
using Services.Utilities.Models;
using Xunit;

namespace SessionTests;

/// <summary>Logout of one device (MESSAGE_SYNC_ANALYSIS.md:91-95): sessions and push binding end, trust and the barrier stay.</summary>
[Collection(DatabaseCollection.Name)]
public class DeviceLogoutTests(DatabaseFixture fixture)
{
	private readonly DeviceTrustService _service = new();

	private sealed record Device(SyncDeviceRegistrationEntity Registration, SyncDeviceSessionEntity Session, string RefreshToken);

	private static async Task<Device> AddDeviceAsync(AppDbContext db, SyncAccountEntity account, bool isFirstDevice = true)
	{
		var (spki, _) = TestData.NewDeviceKey();
		SyncDeviceRegistrationEntity registration = await TestData.CreateTrustedDeviceAsync(db, account, spki, TestData.NewId("key"), isFirstDevice);
		SyncLocalInstanceEntity instance = await TestData.CreateLocalInstanceAsync(db, registration);
		string refreshToken = TestData.NewId("raw");
		SyncDeviceSessionEntity session = await TestData.CreateSessionAsync(db, account, registration, instance, refreshToken);
		return new Device(registration, session, refreshToken);
	}

	private static async Task BindAsync(AppDbContext db, SyncDeviceRegistrationEntity registration, bool enabled)
	{
		db.SyncPushRegistrations.Add(new SyncPushRegistrationEntity(registration.Id, OperatingSystemType.ios, TestData.NewId("token"), DateTime.UtcNow.AddMinutes(-1))
		{
			NotificationsEnabled = enabled,
		});
		await db.SaveChangesAsync();
	}

	private static RefreshTokenService RefreshService(TestMasterSecretDirectory dir)
	{
		dir.WriteVersion("v1");
		SessionTokenIssuer issuer = new(Options.Create(new AppSettings { TokenIssuer = "test-issuer", TokenAudience = "test-audience", TokenSigningKey = new string('k', 64) }));
		AesGcmReplayPayloadProtector protector = new(new Services.Keys.Service.FileMasterSecretProvider(dir.OptionsFor("v1")));
		return new RefreshTokenService(new FakeTimeProvider(DateTimeOffset.UtcNow), issuer, protector, new FakeSessionRevocationNotifier());
	}

	[Fact]
	public async Task LogOut_EndsEverySessionAndTheBindingOfThatDeviceOnly_AndKeepsTrust()
	{
		await using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		Device device = await AddDeviceAsync(db, account);
		SyncLocalInstanceEntity secondInstance = await TestData.CreateLocalInstanceAsync(db, device.Registration);
		SyncDeviceSessionEntity secondSession = await TestData.CreateSessionAsync(db, account, device.Registration, secondInstance, TestData.NewId("raw"));
		Device sibling = await AddDeviceAsync(db, account, isFirstDevice: false);
		await BindAsync(db, device.Registration, enabled: false);
		await BindAsync(db, sibling.Registration, enabled: true);

		IReadOnlyList<string> ended = await _service.LogOutDeviceAsync(db, account.Id, device.Registration.Id, device.Session.Id, DateTime.UtcNow);

		Assert.Equal(new[] { device.Session.Id, secondSession.Id }.Order(StringComparer.Ordinal), ended.Order(StringComparer.Ordinal));

		await using AppDbContext verify = fixture.CreateContext();
		foreach (string sessionId in ended)
		{
			SyncDeviceSessionEntity session = await verify.SyncDeviceSessions.SingleAsync(s => s.Id == sessionId);
			Assert.NotNull(session.EndedAtUtc);
			Assert.Null(session.CurrentRefreshTokenHash);
			Assert.Null(session.RefreshTokenExpiresAtUtc);
		}

		SyncPushRegistrationEntity binding = await verify.SyncPushRegistrations.SingleAsync(r => r.DeviceRegistrationId == device.Registration.Id);
		Assert.NotNull(binding.EndedAtUtc);
		Assert.False(binding.NotificationsEnabled);

		SyncDeviceRegistrationEntity registration = await verify.SyncDeviceRegistrations.SingleAsync(d => d.Id == device.Registration.Id);
		Assert.Equal(DeviceTrustState.Trusted, registration.TrustState);
		Assert.Equal(device.Registration.TrustVersion, registration.TrustVersion);
		Assert.Null(registration.RevokedAtUtc);
		Assert.False((await verify.SyncAccounts.SingleAsync(a => a.Id == account.Id)).RevocationBarrierActive);

		Assert.Null((await verify.SyncDeviceSessions.SingleAsync(s => s.Id == sibling.Session.Id)).EndedAtUtc);
		Assert.Null((await verify.SyncPushRegistrations.SingleAsync(r => r.DeviceRegistrationId == sibling.Registration.Id)).EndedAtUtc);
	}

	[Fact]
	public async Task LogOut_WithAnEndedSessionOrOneOfAnotherDevice_IsRefused_AndChangesNothing()
	{
		await using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		Device device = await AddDeviceAsync(db, account);
		Device sibling = await AddDeviceAsync(db, account, isFirstDevice: false);
		await BindAsync(db, device.Registration, enabled: true);

		await Assert.ThrowsAsync<SessionNotTrustedException>(() =>
			_service.LogOutDeviceAsync(db, account.Id, device.Registration.Id, sibling.Session.Id, DateTime.UtcNow));

		await _service.LogOutDeviceAsync(db, account.Id, sibling.Registration.Id, sibling.Session.Id, DateTime.UtcNow);
		await Assert.ThrowsAsync<SessionNotTrustedException>(() =>
			_service.LogOutDeviceAsync(db, account.Id, sibling.Registration.Id, sibling.Session.Id, DateTime.UtcNow));

		await using AppDbContext verify = fixture.CreateContext();
		Assert.Null((await verify.SyncDeviceSessions.SingleAsync(s => s.Id == device.Session.Id)).EndedAtUtc);
		Assert.Null((await verify.SyncPushRegistrations.SingleAsync(r => r.DeviceRegistrationId == device.Registration.Id)).EndedAtUtc);
	}

	[Fact]
	public async Task AfterTheOnlyDeviceLogsOut_ANewRegistrationNeedsApprovalOrRecovery_AndIsNeverBlocked()
	{
		await using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		Device device = await AddDeviceAsync(db, account);

		await _service.LogOutDeviceAsync(db, account.Id, device.Registration.Id, device.Session.Id, DateTime.UtcNow);

		await using AppDbContext check = fixture.CreateContext();
		string newRegistrationId = TestData.NewId("dev");
		EnrollmentRequirement requirement = await _service.DetermineEnrollmentRequirementAsync(check, account.Id, newRegistrationId);
		Assert.Equal(EnrollmentRequirementKind.ApprovalRequired, requirement.Kind);
		Assert.True(await _service.IsRecoverySufficientAsync(check, account.Id, newRegistrationId));
	}

	[Fact]
	public async Task AfterLogOut_RefreshIsRefused()
	{
		using TestMasterSecretDirectory dir = new();
		RefreshTokenService refresh = RefreshService(dir);
		await using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		Device device = await AddDeviceAsync(db, account);

		await _service.LogOutDeviceAsync(db, account.Id, device.Registration.Id, device.Session.Id, DateTime.UtcNow);

		RefreshSessionResult result = await refresh.RotateAsync(db, account.Id, device.Session.Id, TestData.NewId("op"), device.RefreshToken);
		Assert.Equal(RefreshOutcome.ReauthenticationRequired, result.Outcome);
		Assert.Null(result.Tokens);
	}

	[Fact]
	public async Task LogOut_RacingARefreshRotation_LeavesTheSessionEndedWithoutRefreshCapability()
	{
		using TestMasterSecretDirectory dir = new();
		RefreshTokenService refresh = RefreshService(dir);
		await using AppDbContext seed = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(seed);
		Device device = await AddDeviceAsync(seed, account);

		await using AppDbContext refreshDb = fixture.CreateContext();
		await using AppDbContext logoutDb = fixture.CreateContext();
		Task<RefreshSessionResult> refreshTask = refresh.RotateAsync(refreshDb, account.Id, device.Session.Id, TestData.NewId("op"), device.RefreshToken);
		Task<IReadOnlyList<string>> logoutTask = new DeviceTrustService().LogOutDeviceAsync(
			logoutDb, account.Id, device.Registration.Id, device.Session.Id, DateTime.UtcNow);
		await Task.WhenAll(refreshTask, logoutTask);

		Assert.Contains((await refreshTask).Outcome, new[] { RefreshOutcome.Rotated, RefreshOutcome.ReauthenticationRequired });

		await using AppDbContext verify = fixture.CreateContext();
		SyncDeviceSessionEntity session = await verify.SyncDeviceSessions.SingleAsync(s => s.Id == device.Session.Id);
		Assert.NotNull(session.EndedAtUtc);
		Assert.Null(session.CurrentRefreshTokenHash);
	}

	[Fact]
	public async Task LogOut_ThatWaitedWhileTheSameDeviceSignedInAgain_EndsTheNewSessionToo()
	{
		using TestMasterSecretDirectory dir = new();
		FakeTimeProvider clock = new(DateTimeOffset.UtcNow);
		DeviceEnrollmentCoordinator enrollment = DeviceEnrollmentCoordinatorTests.MakeCoordinator(dir, clock);
		await using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		var (spki, key) = TestData.NewDeviceKey();
		string deviceId = TestData.NewId("dev");
		string localInstanceId = TestData.NewId("inst");
		DeviceChallenge first = await enrollment.RequestEnrollmentChallengeAsync(db, account.LegacyUserId, deviceId, "key-1", spki, localInstanceId);
		SessionTokens tokens = await enrollment.RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(account.LegacyUserId), localInstanceId, DeviceEnrollmentCoordinatorTests.SignProof(first, key), approval: null);
		DeviceChallenge again = await enrollment.RequestEnrollmentChallengeAsync(db, account.LegacyUserId, deviceId, "key-1", spki, localInstanceId);
		DateTime logoutStarted = clock.GetUtcNow().UtcDateTime;
		clock.Advance(TimeSpan.FromSeconds(1));

		await using AppDbContext signInDb = fixture.CreateContext();
		await using AppDbContext logoutDb = fixture.CreateContext();
		Task<SessionTokens> signIn;
		Task<IReadOnlyList<string>> logout;
		await using (AppDbContext holder = fixture.CreateContext())
		await using (var held = await holder.Database.BeginTransactionAsync())
		{
			await holder.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "SyncAccounts" WHERE "Id" = {account.Id} FOR UPDATE""");
			signIn = enrollment.RegisterDeviceAsync(
				signInDb, await fixture.BootstrapAsync(account.LegacyUserId), localInstanceId, DeviceEnrollmentCoordinatorTests.SignProof(again, key), approval: null);
			await WaitForBlockedAsync(1);
			logout = _service.LogOutDeviceAsync(logoutDb, account.Id, deviceId, tokens.Session.SessionId, logoutStarted);
			await WaitForBlockedAsync(2);
			await held.CommitAsync();
		}

		string newSessionId = (await signIn).Session.SessionId;
		Assert.Equal(new[] { tokens.Session.SessionId, newSessionId }.Order(StringComparer.Ordinal), (await logout).Order(StringComparer.Ordinal));

		await using AppDbContext verify = fixture.CreateContext();
		Assert.False(await verify.SyncDeviceSessions.AnyAsync(s => s.DeviceRegistrationId == deviceId && s.EndedAtUtc == null));
	}

	private async Task WaitForBlockedAsync(int expected)
	{
		await using AppDbContext db = fixture.CreateContext();
		for (int attempt = 0; attempt < 200; attempt++)
		{
			int blocked = await db.Database.SqlQuery<int>(
				$"""
				SELECT count(*)::int AS "Value" FROM pg_stat_activity
				WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0
				""").SingleAsync();
			if (blocked >= expected)
			{
				return;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(50));
		}

		Assert.Fail($"{expected} operation(s) never waited for the held account row.");
	}
}
