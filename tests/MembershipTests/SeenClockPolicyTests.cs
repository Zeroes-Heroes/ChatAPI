using Database.Entities.Sync;
using Services.Sessions;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Services.Sync.Service;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The clock policy of stage 17 part 3 (docs/sync-clock.md), as a pure decision over server-held rows -
/// no database and no services, which is the whole point of keeping
/// <see cref="SeenClockPolicy"/> free of both.
///
/// Every case here is one sentence of the contract: the 60 s bound is inclusive at BOTH endpoints of the
/// conservative offset interval, a missing/foreign/tampered/uncertain sample selects server receipt time,
/// an observation outside the message's lifetime is REPLACED rather than clamped, an online observation
/// needs a probe from its own connection, an offline one needs two probes from two different physical
/// connections bracketing it, age is never an input, and a chronologically reversed episode is refused
/// even when each sample passes the skew test on its own.
///
/// Nothing here accepts a Seen - the policy returns a decision, and part 4 is what will act on one.
/// </summary>
public class SeenClockPolicyTests
{
	private static readonly DeviceContext Device = new("acct-1", "dev-1", "inst-1");
	private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

	private const string ConnectionA = "conn-A";
	private const string ConnectionB = "conn-B";

	private static DateTime Ms(double milliseconds) => T0.AddMilliseconds(milliseconds);

	private static SyncClockSampleEntity Row(
		string id, DateTime clientSent, DateTime serverReceived, DateTime serverSent,
		string connectionId = ConnectionA, DeviceContext? owner = null)
	{
		DeviceContext device = owner ?? Device;
		return new SyncClockSampleEntity(
			id, device.AccountContextId, device.DeviceRegistrationId, device.LocalInstanceId,
			connectionId, clientSent, serverReceived, serverSent);
	}

	/// <summary>The probe answer as the device stores it: the three server-held instants echoed back, plus its own receive time.</summary>
	private static ClockSample Echo(SyncClockSampleEntity row, DateTime clientReceived) => new(
		row.Id,
		RfcTimestamp.Format(row.ServerReceivedAtUtc),
		RfcTimestamp.Format(row.ServerSentAtUtc),
		RfcTimestamp.Format(row.ClientSentAtUtc),
		RfcTimestamp.Format(clientReceived));

	private static Dictionary<string, SyncClockSampleEntity> Evidence(params SyncClockSampleEntity[] rows) =>
		rows.ToDictionary(row => row.Id, StringComparer.Ordinal);

	/// <summary>A sample whose offset interval is comfortably inside the bound: 20 ms up, 30 ms down, 60 ms round trip.</summary>
	private static SyncClockSampleEntity GoodRow(string id = "sample-1", string connectionId = ConnectionA) =>
		Row(id, clientSent: T0, serverReceived: Ms(20), serverSent: Ms(30), connectionId);

	private static readonly DateTime GoodClientReceived = Ms(60);

	// ---------------------------------------------------------------- online

	[Fact]
	public void Online_WithProbeFromTheSameConnection_SelectsTheClientTime()
	{
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(row, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.True(decision.UsesClientTime);
		Assert.Null(decision.FallbackReason);
		Assert.Equal(Ms(100), decision.SeenAtUtc);
		Assert.Equal(Ms(100), decision.ClientObservedAtUtc);
	}

	[Fact]
	public void Online_WithProbeFromAnotherConnection_FallsBackToServerReceipt()
	{
		// A probe taken on a connection that has since been replaced proves nothing about the clock of the
		// transport this receipt arrived on.
		SyncClockSampleEntity row = GoodRow(connectionId: ConnectionA);
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(row, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionB, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.WrongConnection, decision.FallbackReason);
		Assert.Equal(Ms(5000), decision.SeenAtUtc);
		// The original is preserved even though it was not selected - part 4 persists it separately.
		Assert.Equal(Ms(100), decision.ClientObservedAtUtc);
	}

	[Fact]
	public void Online_WithoutAConnection_FallsBackToServerReceipt()
	{
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(row, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, null, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.WrongConnection, decision.FallbackReason);
	}

	[Fact]
	public void Online_WithNoSampleAtAll_FallsBackToServerReceipt()
	{
		SeenObservation observation = new(RfcTimestamp.Format(Ms(100)), WasOffline: false, null, null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence());

		Assert.Equal(SeenClockFallbackReason.MissingEvidence, decision.FallbackReason);
		Assert.Equal(Ms(5000), decision.SeenAtUtc);
		Assert.Equal(Ms(100), decision.ClientObservedAtUtc);
	}

	[Fact]
	public void Online_WithASampleTakenAfterTheObservation_FallsBackToServerReceipt()
	{
		// The probe cannot bound a clock reading that happened before it.
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(10)), WasOffline: false, Echo(row, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.InvalidSampleOrder, decision.FallbackReason);
	}

	[Fact]
	public void Online_IgnoresAnAfterReconnectSampleItDoesNotNeed()
	{
		// wasOffline is false, so there is no reconnect to bracket; a supplied second sample is unused
		// rather than treated as a second opinion about the clock.
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(row, GoodClientReceived),
			new ClockSample("sample-unknown", "nonsense", "nonsense", "nonsense", "nonsense"));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.True(decision.UsesClientTime);
		Assert.Equal(Ms(100), decision.SeenAtUtc);
	}

	// ---------------------------------------------------------------- the 60 s bound

	[Fact]
	public void SkewOfExactly60000Ms_IsReliable_Inclusive()
	{
		// upper = serverReceived - clientSent = +60000 exactly.
		SyncClockSampleEntity row = Row("sample-1", clientSent: T0, serverReceived: Ms(60000), serverSent: Ms(60010));
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(row, Ms(60)), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(70000), observation, Evidence(row));

		Assert.True(decision.UsesClientTime);
	}

	[Fact]
	public void SkewOf60001Ms_IsUnreliable()
	{
		SyncClockSampleEntity row = Row("sample-1", clientSent: T0, serverReceived: Ms(60001), serverSent: Ms(60011));
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(row, Ms(60)), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(70000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.UnreliableSample, decision.FallbackReason);
	}

	[Fact]
	public void NegativeSkewOfExactly60000Ms_IsReliable_Inclusive()
	{
		// lower = serverSent - clientReceived = -60000 exactly: the OTHER endpoint of the same interval.
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(70000)), WasOffline: false, Echo(row, Ms(60030)), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(80000), observation, Evidence(row));

		Assert.True(decision.UsesClientTime);
	}

	[Fact]
	public void NegativeSkewOf60001Ms_IsUnreliable()
	{
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(70000)), WasOffline: false, Echo(row, Ms(60031)), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(80000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.UnreliableSample, decision.FallbackReason);
	}

	[Fact]
	public void NegativeClientElapsed_IsUnreliable()
	{
		// The device claims it received the answer before it sent the request.
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(row, Ms(-10)), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.UnreliableSample, decision.FallbackReason);
	}

	[Fact]
	public void ServerProcessingLongerThanTheClientRoundTrip_IsUnreliable()
	{
		// The round trip cannot be shorter than the server's own share of it; such a pair describes no
		// physically possible exchange.
		SyncClockSampleEntity row = Row("sample-1", clientSent: T0, serverReceived: Ms(10), serverSent: Ms(110));
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(200)), WasOffline: false, Echo(row, Ms(50)), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.UnreliableSample, decision.FallbackReason);
	}

	// ---------------------------------------------------------------- what counts as evidence

	[Fact]
	public void TamperedEchoOfAServerInstant_IsUntrusted()
	{
		// Moving serverReceivedAtUtc 5 s earlier would widen the apparent skew budget; the row is the
		// authority, so the mismatch is detected rather than silently overridden.
		SyncClockSampleEntity row = GoodRow();
		ClockSample tampered = Echo(row, GoodClientReceived) with
		{
			ServerReceivedAtUtc = RfcTimestamp.Format(Ms(-5000)),
		};
		SeenObservation observation = new(RfcTimestamp.Format(Ms(100)), WasOffline: false, tampered, null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.UntrustedEvidence, decision.FallbackReason);
	}

	[Fact]
	public void SampleOfAnotherDevice_IsUntrusted()
	{
		// Same account, another registration/copy: one device's good clock may never launder another's.
		DeviceContext foreignDevice = new("acct-1", "dev-2", "inst-2");
		SyncClockSampleEntity foreignRow = Row(
			"sample-1", T0, Ms(20), Ms(30), ConnectionA, foreignDevice);
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)), WasOffline: false, Echo(foreignRow, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(foreignRow));

		Assert.Equal(SeenClockFallbackReason.UntrustedEvidence, decision.FallbackReason);
	}

	[Fact]
	public void SampleIdThatNamesNoStoredRow_IsUntrusted()
	{
		SyncClockSampleEntity row = GoodRow();
		ClockSample invented = Echo(row, GoodClientReceived) with { SampleId = "sample-invented" };
		SeenObservation observation = new(RfcTimestamp.Format(Ms(100)), WasOffline: false, invented, null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.UntrustedEvidence, decision.FallbackReason);
	}

	[Fact]
	public void NonCanonicalTimestampInASample_IsUntrusted()
	{
		// The wire form is fixed at exactly three fractional digits; "same instant, other spelling" is not
		// accepted, because then two spellings would name one row.
		SyncClockSampleEntity row = GoodRow();
		ClockSample sloppy = Echo(row, GoodClientReceived) with { ClientSentAtUtc = "2026-11-29T12:00:00Z" };
		SeenObservation observation = new(RfcTimestamp.Format(Ms(100)), WasOffline: false, sloppy, null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.UntrustedEvidence, decision.FallbackReason);
	}

	// ---------------------------------------------------------------- the observation itself

	[Fact]
	public void NoObservation_SelectsServerReceipt_AndHasNoOriginal()
	{
		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), null, Evidence());

		Assert.Equal(SeenClockFallbackReason.InvalidObservation, decision.FallbackReason);
		Assert.Equal(Ms(5000), decision.SeenAtUtc);
		Assert.Null(decision.ClientObservedAtUtc);
	}

	[Fact]
	public void UnparsableObservation_SelectsServerReceipt_AndHasNoOriginal()
	{
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			"not-a-timestamp", WasOffline: false, Echo(row, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.InvalidObservation, decision.FallbackReason);
		Assert.Null(decision.ClientObservedAtUtc);
	}

	[Fact]
	public void ObservationBeforeTheMessageExisted_IsReplaced_NotClamped()
	{
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(-9000)), WasOffline: false, Echo(row, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.OutsideMessageLifetime, decision.FallbackReason);
		// Not the message's creation time: the selected time is the server's receipt of the receipt.
		Assert.Equal(Ms(5000), decision.SeenAtUtc);
		Assert.Equal(Ms(-9000), decision.ClientObservedAtUtc);
	}

	[Fact]
	public void ObservationAfterTheServerReceivedTheReceipt_IsReplaced()
	{
		SyncClockSampleEntity row = GoodRow();
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(9000)), WasOffline: false, Echo(row, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, ConnectionA, Ms(-5000), Ms(5000), observation, Evidence(row));

		Assert.Equal(SeenClockFallbackReason.OutsideMessageLifetime, decision.FallbackReason);
		Assert.Equal(Ms(5000), decision.SeenAtUtc);
	}

	// ---------------------------------------------------------------- offline

	/// <summary>The probe taken after a real reconnect: one hour later, on a different physical transport.</summary>
	private static SyncClockSampleEntity AfterRow(string connectionId = ConnectionB) =>
		Row("sample-2", clientSent: Ms(3_600_000), serverReceived: Ms(3_600_020), serverSent: Ms(3_600_030), connectionId);

	private static SeenObservation OfflineObservation(
		SyncClockSampleEntity before, SyncClockSampleEntity after, DateTime observed) => new(
			RfcTimestamp.Format(observed),
			WasOffline: true,
			Echo(before, GoodClientReceived),
			Echo(after, after.ServerSentAtUtc.AddMilliseconds(30)));

	[Fact]
	public void Offline_WithTwoProbesFromDifferentConnections_SelectsTheClientTime()
	{
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SyncClockSampleEntity after = AfterRow();
		SeenObservation observation = OfflineObservation(before, after, Ms(1_800_000));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", T0, Ms(7_200_000), observation, Evidence(before, after));

		Assert.True(decision.UsesClientTime);
		Assert.Equal(Ms(1_800_000), decision.SeenAtUtc);
	}

	[Fact]
	public void Offline_DoesNotRequireTheAfterProbeToBeOnTodaysConnection()
	{
		// The receipt is being delivered from a third connection, several reconnects later. That is the
		// normal case for a queued offline observation and must not change the decision.
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SyncClockSampleEntity after = AfterRow();
		SeenObservation observation = OfflineObservation(before, after, Ms(1_800_000));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-much-later", T0, Ms(99_000_000), observation, Evidence(before, after));

		Assert.True(decision.UsesClientTime);
	}

	[Fact]
	public void Offline_AcceptsOldEvidence_BecauseAgeIsNeverAnInput()
	{
		// 45 days between the bracket and the delivery of the receipt. "Age alone does not invalidate
		// offline Seen" - there is no TTL on a sample and none on an observation.
		DateTime now = Ms(45.0 * 24 * 60 * 60 * 1000);
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SyncClockSampleEntity after = AfterRow();
		SeenObservation observation = OfflineObservation(before, after, Ms(1_800_000));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", T0, now, observation, Evidence(before, after));

		Assert.True(decision.UsesClientTime);
		Assert.Equal(Ms(1_800_000), decision.SeenAtUtc);
	}

	[Fact]
	public void Offline_WithBothProbesOnOneConnection_FallsBackToServerReceipt()
	{
		// A rights refresh on an unbroken transport is not an offline episode, and two probes taken on the
		// same physical connection cannot bracket one.
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SyncClockSampleEntity after = AfterRow(connectionId: ConnectionA);
		SeenObservation observation = OfflineObservation(before, after, Ms(1_800_000));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", T0, Ms(7_200_000), observation, Evidence(before, after));

		Assert.Equal(SeenClockFallbackReason.WrongConnection, decision.FallbackReason);
		Assert.Equal(Ms(7_200_000), decision.SeenAtUtc);
	}

	[Fact]
	public void Offline_WithTheSameSampleCitedTwice_FallsBackToServerReceipt()
	{
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(100)),
			WasOffline: true,
			Echo(before, GoodClientReceived),
			Echo(before, GoodClientReceived));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", Ms(-5000), Ms(7_200_000), observation, Evidence(before));

		Assert.Equal(SeenClockFallbackReason.WrongConnection, decision.FallbackReason);
	}

	[Fact]
	public void Offline_WithoutTheAfterProbe_FallsBackToServerReceipt()
	{
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(1_800_000)), WasOffline: true, Echo(before, GoodClientReceived), null);

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", T0, Ms(7_200_000), observation, Evidence(before));

		Assert.Equal(SeenClockFallbackReason.MissingEvidence, decision.FallbackReason);
		Assert.Equal(Ms(1_800_000), decision.ClientObservedAtUtc);
	}

	[Fact]
	public void Offline_WithTheObservationOutsideTheBracket_FallsBackToServerReceipt()
	{
		// Observed after the device had already reconnected and sent its next probe: nothing brackets it.
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SyncClockSampleEntity after = AfterRow();
		SeenObservation observation = OfflineObservation(before, after, Ms(3_600_001));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", T0, Ms(7_200_000), observation, Evidence(before, after));

		Assert.Equal(SeenClockFallbackReason.InvalidSampleOrder, decision.FallbackReason);
	}

	[Fact]
	public void Offline_WithAReversedServerTimeline_FallsBackEvenThoughBothSamplesPassTheSkewTest()
	{
		// The documented, deliberately conservative case: the device's wall clock jumped 30 s forward
		// between two probes taken 20 ms apart on the SERVER. Each sample's own offset interval is well
		// inside 60 s, the two connections differ, and the observation sits between the two client
		// timestamps - yet the second probe reached the server BEFORE the first one left it, so the
		// episode describes no real interval and the server's own receipt time is selected.
		SyncClockSampleEntity before = Row(
			"sample-1", clientSent: T0, serverReceived: Ms(10), serverSent: Ms(20), ConnectionA);
		SyncClockSampleEntity after = Row(
			"sample-2", clientSent: Ms(30_000), serverReceived: Ms(5), serverSent: Ms(8), ConnectionB);

		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(15_000)),
			WasOffline: true,
			Echo(before, Ms(60)),
			Echo(after, Ms(30_060)));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", Ms(-1000), Ms(60_000), observation, Evidence(before, after));

		Assert.Equal(SeenClockFallbackReason.InvalidSampleOrder, decision.FallbackReason);
		Assert.Equal(Ms(60_000), decision.SeenAtUtc);
		Assert.Equal(Ms(15_000), decision.ClientObservedAtUtc);
	}

	[Fact]
	public void Offline_WithAProbeAnsweredAfterTheReceipt_FallsBackToServerReceipt()
	{
		// A sample whose server instants are later than the server's receipt of this very receipt cannot
		// have bracketed anything it describes.
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SyncClockSampleEntity after = AfterRow();
		SeenObservation observation = OfflineObservation(before, after, Ms(1_800_000));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", T0, Ms(1_900_000), observation, Evidence(before, after));

		Assert.Equal(SeenClockFallbackReason.InvalidSampleOrder, decision.FallbackReason);
	}

	[Fact]
	public void Offline_WithAnUnreliableAfterProbe_FallsBackToServerReceipt()
	{
		// The "after" side is 61 s off; a good "before" side cannot rescue the episode.
		SyncClockSampleEntity before = GoodRow(connectionId: ConnectionA);
		SyncClockSampleEntity after = Row(
			"sample-2", clientSent: Ms(3_600_000), serverReceived: Ms(3_661_001), serverSent: Ms(3_661_011), ConnectionB);
		SeenObservation observation = new(
			RfcTimestamp.Format(Ms(1_800_000)),
			WasOffline: true,
			Echo(before, GoodClientReceived),
			Echo(after, Ms(3_600_060)));

		SeenTimestampDecision decision = SeenClockPolicy.Select(
			Device, "conn-today", T0, Ms(7_200_000), observation, Evidence(before, after));

		Assert.Equal(SeenClockFallbackReason.UnreliableSample, decision.FallbackReason);
	}
}
