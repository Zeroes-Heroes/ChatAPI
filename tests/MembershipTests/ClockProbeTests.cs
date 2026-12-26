using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Services.Crypto;
using Services.Sessions;
using Services.Sessions.Service;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Services.Sync.Service;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The `sync-clock-probe` exchange of stage 17 part 3 (docs/sync-clock.md) against a real PostgreSQL and
/// the real services: the answer is evidence because the row behind it is committed first, bound to the
/// authenticated device tuple and to the PHYSICAL connection the hub answered on, with the client's
/// claimed send time stored as claimed and the server's own instants truncated to the canonical
/// millisecond the wire carries.
///
/// The two selector cases at the end are the seam part 4 will call: a probe this device really took is
/// usable evidence for an observation on that same connection, and another device's probe is not
/// evidence at all - the read is scoped to the caller's own (account, registration, local instance).
///
/// Nothing here accepts a Seen; `sync-receipt` still refuses it.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class ClockProbeTests(DatabaseFixture fixture)
{
	/// <summary>A clock deliberately NOT on a millisecond boundary: the writer owes the wire a canonical instant.</summary>
	private static MembershipTestContext ContextWithSubMillisecondClock(DatabaseFixture fixture) =>
		new(fixture, new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero).AddTicks(4567));

	private static ClockProbeService Probes(MembershipTestContext context, AppDbContext db) =>
		new(db, new SessionTrustChecker(db, context.Clock), context.Clock);

	private static DeviceContext DeviceOf(TestMember member) =>
		new(member.Account.Id, member.Device.Id, member.Instance.Id);

	private static ClockProbeRequest Request(DeviceContext device, DateTime clientSent, int version = SyncProtocol.Version) =>
		new(version, device, RfcTimestamp.Format(clientSent));

	private static DateTime ServerNow(MembershipTestContext context) =>
		ClockTimestamp.Milliseconds(context.Clock.GetUtcNow().UtcDateTime);

	private static Task<int> SampleCountAsync(AppDbContext db, TestMember member) =>
		db.SyncClockSamples.AsNoTracking().CountAsync(s =>
			s.AccountId == member.Account.Id
			&& s.DeviceRegistrationId == member.Device.Id
			&& s.LocalInstanceId == member.Instance.Id);

	// ---------------------------------------------------------------- issuing a probe

	[Fact]
	public async Task Probe_PersistsTheSampleBoundToTheCallerAndItsConnection()
	{
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		DateTime serverNow = ServerNow(context);
		DateTime clientSent = serverNow.AddMilliseconds(-20);

		SyncResult<ClockProbeResult> result = await Probes(context, db)
			.ProbeAsync(member.Principal, "conn-1", Request(DeviceOf(member), clientSent));

		Assert.True(result.IsSuccess);
		ClockProbeResult answer = result.Value!;
		Assert.Equal(DeviceOf(member), answer.Device);

		SyncClockSampleEntity row = await db.SyncClockSamples.AsNoTracking()
			.SingleAsync(s => s.Id == answer.SampleId);

		// The tuple is the SERVER's, taken from the authenticated session, and the connection id is the
		// hub's own argument - never a request field.
		Assert.Equal(member.Account.Id, row.AccountId);
		Assert.Equal(member.Device.Id, row.DeviceRegistrationId);
		Assert.Equal(member.Instance.Id, row.LocalInstanceId);
		Assert.Equal("conn-1", row.ConnectionId);

		// The claimed client time is stored as claimed; the two server instants are the server's own.
		Assert.Equal(clientSent, row.ClientSentAtUtc);
		Assert.Equal(serverNow, row.ServerReceivedAtUtc);
		Assert.Equal(serverNow, row.ServerSentAtUtc);

		// What the device gets back is exactly what was stored, in the canonical wire form.
		Assert.Equal(RfcTimestamp.Format(row.ClientSentAtUtc), answer.ClientSentAtUtc);
		Assert.Equal(RfcTimestamp.Format(row.ServerReceivedAtUtc), answer.ServerReceivedAtUtc);
		Assert.Equal(RfcTimestamp.Format(row.ServerSentAtUtc), answer.ServerSentAtUtc);
	}

	[Fact]
	public async Task Probe_TruncatesServerInstantsToTheCanonicalMillisecond()
	{
		// The clock of this context carries 4567 sub-millisecond ticks. Persisting them would make every
		// later echo of the SAME instant compare unequal to the row, i.e. read as tampered with.
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		Assert.NotEqual(0, context.Clock.GetUtcNow().UtcDateTime.Ticks % TimeSpan.TicksPerMillisecond);

		SyncResult<ClockProbeResult> result = await Probes(context, db).ProbeAsync(
			member.Principal, "conn-1", Request(DeviceOf(member), ServerNow(context).AddMilliseconds(-20)));

		ClockProbeResult answer = result.Value!;
		SyncClockSampleEntity row = await db.SyncClockSamples.AsNoTracking()
			.SingleAsync(s => s.Id == answer.SampleId);

		Assert.Equal(0, row.ServerReceivedAtUtc.Ticks % TimeSpan.TicksPerMillisecond);
		Assert.Equal(0, row.ServerSentAtUtc.Ticks % TimeSpan.TicksPerMillisecond);
		Assert.True(ClockTimestamp.TryParse(answer.ServerSentAtUtc, out DateTime echoed));
		Assert.Equal(row.ServerSentAtUtc, echoed);
	}

	[Fact]
	public async Task Probe_MintsAFreshServerTokenEveryTime()
	{
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		DateTime clientSent = ServerNow(context).AddMilliseconds(-20);

		SyncResult<ClockProbeResult> first = await Probes(context, db)
			.ProbeAsync(member.Principal, "conn-1", Request(DeviceOf(member), clientSent));
		SyncResult<ClockProbeResult> second = await Probes(context, db)
			.ProbeAsync(member.Principal, "conn-2", Request(DeviceOf(member), clientSent));

		ClockProbeResult firstAnswer = first.Value!;
		ClockProbeResult secondAnswer = second.Value!;

		Assert.NotEqual(firstAnswer.SampleId, secondAnswer.SampleId);
		// A canonical 256-bit base64url token, well inside the contract's 128-character id bound.
		Assert.Equal(43, firstAnswer.SampleId.Length);
		Assert.True(Base64Url.TryDecode(firstAnswer.SampleId, out byte[] bytes));
		Assert.Equal(32, bytes.Length);
		Assert.Equal(2, await SampleCountAsync(db, member));
	}

	// ---------------------------------------------------------------- refusals write nothing

	[Fact]
	public async Task Probe_WithAnotherProtocolVersion_IsRefusedBeforeAnyWrite()
	{
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		SyncResult<ClockProbeResult> result = await Probes(context, db).ProbeAsync(
			member.Principal, "conn-1",
			Request(DeviceOf(member), ServerNow(context).AddMilliseconds(-20), version: SyncProtocol.Version + 1));

		Assert.Equal(SyncErrorCode.UnsupportedVersion, result.Failure!.Code);
		Assert.Equal(0, await SampleCountAsync(db, member));
	}

	[Fact]
	public async Task Probe_WithANonCanonicalClientTimestamp_IsRefused()
	{
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		SyncResult<ClockProbeResult> result = await Probes(context, db).ProbeAsync(
			member.Principal, "conn-1",
			new ClockProbeRequest(SyncProtocol.Version, DeviceOf(member), "2026-11-29T12:00:00Z"));

		Assert.Equal(SyncErrorCode.InvalidRequest, result.Failure!.Code);
		Assert.Equal(0, await SampleCountAsync(db, member));
	}

	[Fact]
	public async Task Probe_NamingAnotherDeviceOfTheSameAccount_IsRefused()
	{
		// The supplied context is only ever CHECKED against the authenticated one, never used to widen it.
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		TestMember second = await context.AddDeviceAsync(db, member);

		SyncResult<ClockProbeResult> result = await Probes(context, db).ProbeAsync(
			member.Principal, "conn-1", Request(DeviceOf(second), ServerNow(context).AddMilliseconds(-20)));

		Assert.Equal(SyncErrorCode.InvalidRequest, result.Failure!.Code);
		Assert.Equal(0, await SampleCountAsync(db, member));
		Assert.Equal(0, await SampleCountAsync(db, second));
	}

	[Fact]
	public async Task Probe_FromARevokedDevice_IsRefusedAndWritesNothing()
	{
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		SyncDeviceRegistrationEntity device = await db.SyncDeviceRegistrations.SingleAsync(d => d.Id == member.Device.Id);
		device.TrustState = DeviceTrustState.Revoked;
		device.RevokedAtUtc = context.Clock.GetUtcNow().UtcDateTime;
		await db.SaveChangesAsync();

		SyncResult<ClockProbeResult> result = await Probes(context, db).ProbeAsync(
			member.Principal, "conn-1", Request(DeviceOf(member), ServerNow(context).AddMilliseconds(-20)));

		// Same treatment as every other mutating v1 surface: the caller is no longer trusted, and the
		// transaction that would have written the row rolled back.
		Assert.Equal(SyncErrorCode.SessionExpired, result.Failure!.Code);
		Assert.Equal(0, await SampleCountAsync(db, member));
	}

	// ---------------------------------------------------------------- the part-4 seam

	[Fact]
	public async Task Selector_AcceptsAnObservationBackedByThisDevicesOwnProbe()
	{
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);

		DateTime serverNow = ServerNow(context);
		ClockProbeResult probe = (await Probes(context, db).ProbeAsync(
			member.Principal, "conn-1", Request(DeviceOf(member), serverNow.AddMilliseconds(-20)))).Value!;

		// The device adds its own receive time locally - the one field the server never saw.
		ClockSample sample = new(
			probe.SampleId, probe.ServerReceivedAtUtc, probe.ServerSentAtUtc, probe.ClientSentAtUtc,
			RfcTimestamp.Format(serverNow.AddMilliseconds(40)));
		SeenObservation observation = new(
			RfcTimestamp.Format(serverNow.AddMilliseconds(100)), WasOffline: false, sample, null);

		SeenTimestampDecision decision = await new SeenTimestampSelector(db).SelectAsync(
			DeviceOf(member), "conn-1", serverNow.AddMilliseconds(-5000), serverNow.AddMilliseconds(5000), observation);

		Assert.True(decision.UsesClientTime);
		Assert.Equal(serverNow.AddMilliseconds(100), decision.SeenAtUtc);
		Assert.Equal(serverNow.AddMilliseconds(100), decision.ClientObservedAtUtc);
	}

	[Fact]
	public async Task Selector_RefusesAProbeTakenByAnotherDeviceOfTheSameAccount()
	{
		MembershipTestContext context = ContextWithSubMillisecondClock(fixture);
		using AppDbContext db = context.CreateContext();
		TestMember member = await context.CreateMemberAsync(db);
		TestMember second = await context.AddDeviceAsync(db, member);

		DateTime serverNow = ServerNow(context);
		ClockProbeResult foreignProbe = (await Probes(context, db).ProbeAsync(
			second.Principal, "conn-2", Request(DeviceOf(second), serverNow.AddMilliseconds(-20)))).Value!;

		ClockSample sample = new(
			foreignProbe.SampleId, foreignProbe.ServerReceivedAtUtc, foreignProbe.ServerSentAtUtc,
			foreignProbe.ClientSentAtUtc, RfcTimestamp.Format(serverNow.AddMilliseconds(40)));
		SeenObservation observation = new(
			RfcTimestamp.Format(serverNow.AddMilliseconds(100)), WasOffline: false, sample, null);

		// The first device cites the second copy's probe: the read is scoped to the caller's own tuple, so
		// the row is not visible at all and the server's receipt time is selected.
		SeenTimestampDecision decision = await new SeenTimestampSelector(db).SelectAsync(
			DeviceOf(member), "conn-2", serverNow.AddMilliseconds(-5000), serverNow.AddMilliseconds(5000), observation);

		Assert.Equal(SeenClockFallbackReason.UntrustedEvidence, decision.FallbackReason);
		Assert.Equal(serverNow.AddMilliseconds(5000), decision.SeenAtUtc);
		Assert.Equal(serverNow.AddMilliseconds(100), decision.ClientObservedAtUtc);
	}
}
