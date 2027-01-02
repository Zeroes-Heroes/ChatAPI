using System.Security.Cryptography;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Sessions;
using Services.Sessions.Service;
using Services.Sync.Contracts;
using Xunit;
using WireContracts = Services.Sync.Contracts;

namespace RecoveryTests;

/// <summary>
/// The server-carried approval: a trusted device records a grant, and the requesting device's own
/// registration consumes it. The grant can never authorize anything other than the exact request its
/// approver saw.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class ApprovedRegistrationTests(DatabaseFixture fixture)
{
	private sealed record Scenario(
		SyncAccountEntity Account,
		SyncDeviceRegistrationEntity Approver,
		SyncDeviceSessionEntity ApproverSession,
		ECDsa ApproverKey,
		string PendingDeviceId,
		ECDsa PendingKey,
		string LocalInstanceId,
		WireContracts.DeviceChallenge Challenge);

	private async Task<Scenario> SeedApprovedRequestAsync(AppDbContext db, RecoveryTestContext ctx, bool approve = true)
	{
		SyncAccountEntity account = await TestData.CreateAccountAsync(db);
		var (approverSpki, approverKey) = TestData.NewDeviceKey();
		SyncDeviceRegistrationEntity approver = await TestData.CreateTrustedDeviceAsync(db, account, approverSpki, "key-approver");
		SyncLocalInstanceEntity approverInstance = await TestData.CreateLocalInstanceAsync(db, approver);
		SyncDeviceSessionEntity approverSession = await TestData.CreateSessionAsync(db, account, approver, approverInstance, "raw-token-approver");

		var (pendingSpki, pendingKey) = TestData.NewDeviceKey();
		string pendingDeviceId = TestData.NewId("dev-pending");
		string localInstanceId = TestData.NewId("inst-pending");
		WireContracts.DeviceChallenge challenge = await ctx.Challenges.IssueEnrollmentChallengeAsync(
			db, account.Id, pendingDeviceId, "key-pending", pendingSpki, localInstanceId, Database.Enums.Sync.ChallengePurpose.DeviceApproval);

		if (approve)
		{
			await ctx.Approvals.ApproveAsync(
				db, account.Id, approver.Id, approverSession.Id,
				new ApproveDeviceRequest(challenge.ChallengeId, RecoveryTestContext.Sign("chat-device-approval-v1", challenge, approverKey).Signature, null),
				ctx.Clock.GetUtcNow().UtcDateTime);
		}

		return new Scenario(account, approver, approverSession, approverKey, pendingDeviceId, pendingKey, localInstanceId, challenge);
	}

	[Fact]
	public async Task RecordedApproval_IsConsumedExactlyOnce_AndTrustsTheRequestingDevice()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);
		DeviceEnrollmentCoordinator coordinator = ctx.Enrollment();

		SessionTokens tokens = await coordinator.RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId,
			RecoveryTestContext.Sign("chat-device-proof-v1", scenario.Challenge, scenario.PendingKey), approval: null);

		Assert.Equal(scenario.PendingDeviceId, tokens.Session.Device.DeviceRegistrationId);

		await using AppDbContext verifyDb = fixture.CreateContext();
		SyncDeviceRegistrationEntity device = await verifyDb.SyncDeviceRegistrations.SingleAsync(d => d.Id == scenario.PendingDeviceId);
		Assert.Equal(DeviceTrustState.Trusted, device.TrustState);
		Assert.Equal(scenario.Approver.Id, device.ApprovedByDeviceRegistrationId);
		SyncDeviceApprovalGrantEntity grant = await verifyDb.SyncDeviceApprovalGrants.SingleAsync(g => g.ChallengeId == scenario.Challenge.ChallengeId);
		Assert.NotNull(grant.ConsumedAtUtc);
	}

	[Fact]
	public async Task AnApprovedRequest_CannotBeRegisteredWithADifferentKey()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);

		// The requester tries to register the approved challenge with a key the approver never saw. The
		// challenge row holds the approved key, so the device proof itself fails first.
		using ECDsa replacementKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		await Assert.ThrowsAsync<DeviceProofInvalidException>(async () => await ctx.Enrollment().RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId,
			RecoveryTestContext.Sign("chat-device-proof-v1", scenario.Challenge, replacementKey), approval: null));

		await using AppDbContext verifyDb = fixture.CreateContext();
		Assert.Null((await verifyDb.SyncDeviceApprovalGrants.SingleAsync(g => g.ChallengeId == scenario.Challenge.ChallengeId)).ConsumedAtUtc);
	}

	[Fact]
	public async Task AnApprovedRequest_CannotBeRegisteredForADifferentLocalInstance()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);

		await Assert.ThrowsAsync<ChallengeInvalidException>(async () => await ctx.Enrollment().RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), TestData.NewId("other-inst"),
			RecoveryTestContext.Sign("chat-device-proof-v1", scenario.Challenge, scenario.PendingKey), approval: null));
	}

	[Fact]
	public async Task AnApproverRevokedBeforeTheRegistrationCommits_InvalidatesTheGrant()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);

		await using (AppDbContext revokeDb = fixture.CreateContext())
		{
			await ctx.Trust.RevokeDeviceAsync(
				revokeDb, scenario.Account.Id, scenario.Approver.Id, scenario.Approver.TrustVersion, scenario.Approver.Id,
				ctx.Clock.GetUtcNow().UtcDateTime, scenario.ApproverSession.Id);
		}

		await Assert.ThrowsAsync<DeviceApprovalRequiredException>(async () => await ctx.Enrollment().RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId,
			RecoveryTestContext.Sign("chat-device-proof-v1", scenario.Challenge, scenario.PendingKey), approval: null));
	}

	[Fact]
	public async Task AnApproverWhoseSessionEndedBeforeCommit_InvalidatesTheGrant()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);

		await db.Database.ExecuteSqlInterpolatedAsync(
			$"""UPDATE "SyncDeviceSessions" SET "EndedAtUtc" = {ctx.Clock.GetUtcNow().UtcDateTime}, "CurrentRefreshTokenHash" = NULL, "RefreshTokenExpiresAtUtc" = NULL WHERE "Id" = {scenario.ApproverSession.Id}""");

		await Assert.ThrowsAsync<DeviceApprovalRequiredException>(async () => await ctx.Enrollment().RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId,
			RecoveryTestContext.Sign("chat-device-proof-v1", scenario.Challenge, scenario.PendingKey), approval: null));
	}

	[Fact]
	public async Task WithoutAnyApproval_TheRequestingDeviceStaysPending()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx, approve: false);

		await Assert.ThrowsAsync<DeviceApprovalRequiredException>(async () => await ctx.Enrollment().RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId,
			RecoveryTestContext.Sign("chat-device-proof-v1", scenario.Challenge, scenario.PendingKey), approval: null));

		await using AppDbContext verifyDb = fixture.CreateContext();
		SyncDeviceRegistrationEntity device = await verifyDb.SyncDeviceRegistrations.SingleAsync(d => d.Id == scenario.PendingDeviceId);
		Assert.Equal(DeviceTrustState.Pending, device.TrustState);
	}

	[Fact]
	public async Task ReplayingTheSameRegistration_CannotReuseTheConsumedChallengeOrGrant()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);
		DeviceEnrollmentCoordinator coordinator = ctx.Enrollment();
		WireContracts.DeviceProof proof = RecoveryTestContext.Sign("chat-device-proof-v1", scenario.Challenge, scenario.PendingKey);

		await coordinator.RegisterDeviceAsync(db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId, proof, approval: null);

		await Assert.ThrowsAsync<ChallengeInvalidException>(async () =>
			await coordinator.RegisterDeviceAsync(db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId, proof, approval: null));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RemovingAnApprovedDeviceBeforeItRegisters_EndsTheApproval_AndALaterOneWorks(bool wasRemovedBefore)
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx, approve: false);
		if (wasRemovedBefore)
		{
			var previous = await fixture.BootstrapAsync(scenario.Account.LegacyUserId);
			await RegisterAsync(ctx, scenario, await ApproveNewRequestAsync(ctx, scenario));
			await RemoveAsync(ctx, scenario);
			await new Services.Repositories.User.Repository.UserRepository(db).VerifyDeviceAsync(previous.UserId, previous.DeviceId);
		}

		DeviceTrustState before = await TrustStateAsync(scenario);
		WireContracts.DeviceChallenge withdrawn = await ApproveNewRequestAsync(ctx, scenario);

		Assert.Empty(await RemoveAsync(ctx, scenario));

		await Assert.ThrowsAsync<ChallengeInvalidException>(() => RegisterAsync(ctx, scenario, withdrawn));
		Assert.NotEqual(withdrawn.ChallengeId, (await ctx.Approvals.GetPendingHandoffAsync(db, scenario.Account.Id, scenario.PendingDeviceId))?.ChallengeId);
		Assert.Equal(before, await TrustStateAsync(scenario));
		await Assert.ThrowsAsync<SessionNotTrustedException>(() => RemoveAsync(ctx, scenario));

		WireContracts.DeviceChallenge approvedAgain = await ApproveNewRequestAsync(ctx, scenario);
		await RegisterAsync(ctx, scenario, approvedAgain);

		Assert.Equal(DeviceTrustState.Trusted, await TrustStateAsync(scenario));
		Assert.Equal(approvedAgain.ChallengeId, (await ctx.Approvals.GetPendingHandoffAsync(db, scenario.Account.Id, scenario.PendingDeviceId))!.ChallengeId);
	}

	[Fact]
	public async Task RemovingATrustedDevice_AlsoEndsAnotherApprovalItHasNotUsed()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);
		var previous = await fixture.BootstrapAsync(scenario.Account.LegacyUserId);
		WireContracts.DeviceChallenge unused = await ApproveNewRequestAsync(ctx, scenario);
		await RegisterAsync(ctx, scenario, scenario.Challenge);

		Assert.Single(await RemoveAsync(ctx, scenario));
		await new Services.Repositories.User.Repository.UserRepository(db).VerifyDeviceAsync(previous.UserId, previous.DeviceId);

		await Assert.ThrowsAsync<ChallengeInvalidException>(() => RegisterAsync(ctx, scenario, unused));
		Assert.Equal(DeviceTrustState.Revoked, await TrustStateAsync(scenario));
	}

	[Fact]
	public async Task Removing_AnswersAlike_ForAnUnknownAForeignAndANeverApprovedDevice_AndLeavesTheForeignApproval()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario own = await SeedApprovedRequestAsync(db, ctx, approve: false);
		Scenario foreign = await SeedApprovedRequestAsync(db, ctx);

		foreach (string target in new[] { TestData.NewId("dev-unknown"), foreign.PendingDeviceId, own.PendingDeviceId })
		{
			await Assert.ThrowsAsync<SessionNotTrustedException>(() => RemoveAsync(ctx, own, target));
		}

		await RegisterAsync(ctx, foreign, foreign.Challenge);
		Assert.Equal(DeviceTrustState.Trusted, await TrustStateAsync(foreign));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RemovingRacedAgainstTheApprovedRegistration_NeverLeavesTheDeviceInside(bool removalFirst)
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx);
		DateTime beforeTheRegistration = ctx.Clock.GetUtcNow().UtcDateTime.AddSeconds(-5);
		Func<Task> remove = () => RemoveAsync(ctx, scenario, at: beforeTheRegistration);
		Func<Task> register = () => RegisterAsync(ctx, scenario, scenario.Challenge);

		(Task first, Task second) = await QueueOnTheAccountAsync(
			scenario, removalFirst ? remove : register, removalFirst ? register : remove);

		await first;
		if (removalFirst)
		{
			await Assert.ThrowsAsync<ChallengeInvalidException>(() => second);
		}
		else
		{
			await second;
		}

		Assert.NotEqual(DeviceTrustState.Trusted, await TrustStateAsync(scenario));
		Assert.False(await db.SyncDeviceSessions.AsNoTracking()
			.AnyAsync(s => s.DeviceRegistrationId == scenario.PendingDeviceId && s.EndedAtUtc == null));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RemovingByOneTrustedDevice_RacedAgainstTheApprovalByAnother_EndsOnlyAnApprovalAlreadyGiven(bool approvalFirst)
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx, approve: false);
		var (otherSpki, _) = TestData.NewDeviceKey();
		SyncDeviceRegistrationEntity other = await TestData.CreateTrustedDeviceAsync(db, scenario.Account, otherSpki, "key-other", isFirstDevice: false);
		SyncDeviceSessionEntity otherSession = await TestData.CreateSessionAsync(
			db, scenario.Account, other, await TestData.CreateLocalInstanceAsync(db, other), "raw-token-other");
		DateTime beforeTheApproval = ctx.Clock.GetUtcNow().UtcDateTime.AddSeconds(-5);
		Func<Task> approve = () => ApproveAsync(ctx, scenario, scenario.Challenge);
		Func<Task> remove = async () =>
		{
			await using AppDbContext removeDb = fixture.CreateContext();
			await ctx.Trust.RevokeDeviceAsync(
				removeDb, scenario.Account.Id, other.Id, other.TrustVersion, scenario.PendingDeviceId, beforeTheApproval, otherSession.Id);
		};

		(Task first, Task second) = await QueueOnTheAccountAsync(
			scenario, approvalFirst ? approve : remove, approvalFirst ? remove : approve);

		if (approvalFirst)
		{
			await first;
			await second;
			await Assert.ThrowsAsync<ChallengeInvalidException>(() => RegisterAsync(ctx, scenario, scenario.Challenge));
			await Assert.ThrowsAsync<ApprovalRequestInvalidException>(() => ApproveAsync(ctx, scenario, scenario.Challenge));
		}
		else
		{
			await Assert.ThrowsAsync<SessionNotTrustedException>(() => first);
			await second;
			await RegisterAsync(ctx, scenario, scenario.Challenge);
		}
	}

	[Fact]
	public async Task ARegistrationThatBeganBeforeTheApprovalWasRecorded_StillClaimsIt()
	{
		using RecoveryTestContext ctx = new();
		await using AppDbContext db = fixture.CreateContext();
		Scenario scenario = await SeedApprovedRequestAsync(db, ctx, approve: false);
		DateTime afterTheRegistrationBegan = ctx.Clock.GetUtcNow().UtcDateTime.AddSeconds(1);

		(Task approve, Task register) = await QueueOnTheAccountAsync(
			scenario,
			() => ApproveAsync(ctx, scenario, scenario.Challenge, afterTheRegistrationBegan),
			() => RegisterAsync(ctx, scenario, scenario.Challenge));

		await approve;
		await register;
		Assert.Equal(DeviceTrustState.Trusted, await TrustStateAsync(scenario));
		Assert.NotNull((await db.SyncDeviceApprovalGrants.AsNoTracking().SingleAsync(g => g.ChallengeId == scenario.Challenge.ChallengeId)).ConsumedAtUtc);
	}

	private async Task<WireContracts.DeviceChallenge> ApproveNewRequestAsync(RecoveryTestContext ctx, Scenario scenario)
	{
		ctx.Clock.Advance(TimeSpan.FromSeconds(1));
		await using AppDbContext db = fixture.CreateContext();
		WireContracts.DeviceChallenge challenge = await ctx.Challenges.IssueEnrollmentChallengeAsync(
			db, scenario.Account.Id, scenario.PendingDeviceId, "key-pending", scenario.PendingKey.ExportSubjectPublicKeyInfo(),
			scenario.LocalInstanceId, Database.Enums.Sync.ChallengePurpose.DeviceApproval);
		await ApproveAsync(ctx, scenario, challenge);
		return challenge;
	}

	private async Task ApproveAsync(RecoveryTestContext ctx, Scenario scenario, WireContracts.DeviceChallenge challenge, DateTime? at = null)
	{
		await using AppDbContext db = fixture.CreateContext();
		await ctx.Approvals.ApproveAsync(
			db, scenario.Account.Id, scenario.Approver.Id, scenario.ApproverSession.Id,
			new ApproveDeviceRequest(
				challenge.ChallengeId,
				RecoveryTestContext.Sign("chat-device-approval-v1", challenge, scenario.ApproverKey).Signature,
				DeviceApprovalServiceTests.SomeHandoff()),
			at ?? ctx.Clock.GetUtcNow().UtcDateTime);
	}

	private async Task RegisterAsync(RecoveryTestContext ctx, Scenario scenario, WireContracts.DeviceChallenge challenge)
	{
		await using AppDbContext db = fixture.CreateContext();
		await ctx.Enrollment().RegisterDeviceAsync(
			db, await fixture.BootstrapAsync(scenario.Account.LegacyUserId), scenario.LocalInstanceId,
			RecoveryTestContext.Sign("chat-device-proof-v1", challenge, scenario.PendingKey), approval: null);
	}

	private async Task<IReadOnlyList<string>> RemoveAsync(RecoveryTestContext ctx, Scenario scenario, string? target = null, DateTime? at = null)
	{
		await using AppDbContext db = fixture.CreateContext();
		return await ctx.Trust.RevokeDeviceAsync(
			db, scenario.Account.Id, scenario.Approver.Id, scenario.Approver.TrustVersion, target ?? scenario.PendingDeviceId,
			at ?? ctx.Clock.GetUtcNow().UtcDateTime, scenario.ApproverSession.Id);
	}

	private async Task<DeviceTrustState> TrustStateAsync(Scenario scenario)
	{
		await using AppDbContext db = fixture.CreateContext();
		return await db.SyncDeviceRegistrations.Where(d => d.Id == scenario.PendingDeviceId).Select(d => d.TrustState).SingleAsync();
	}

	/// <summary>Starts both while the account row is held, the second once the first waits, so they take it in this order.</summary>
	private async Task<(Task First, Task Second)> QueueOnTheAccountAsync(Scenario scenario, Func<Task> first, Func<Task> second)
	{
		await using AppDbContext holder = fixture.CreateContext();
		await using var held = await holder.Database.BeginTransactionAsync();
		await holder.SyncAccounts
			.FromSqlInterpolated($"""SELECT * FROM "SyncAccounts" WHERE "Id" = {scenario.Account.Id} FOR UPDATE""")
			.AsNoTracking()
			.SingleAsync();

		Task firstRunning = first();
		await WaitForBlockedAsync(1);
		Task secondRunning = second();
		await WaitForBlockedAsync(2);
		await held.CommitAsync();
		await Task.WhenAny(Task.WhenAll(firstRunning, secondRunning), Task.Delay(TimeSpan.FromSeconds(30)));
		Assert.True(firstRunning.IsCompleted && secondRunning.IsCompleted);
		return (firstRunning, secondRunning);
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
