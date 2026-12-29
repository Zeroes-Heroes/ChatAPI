using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Services.Crypto;
using Services.Delivery;
using Services.Delivery.Models;
using Services.Membership.Models;
using Services.Messaging.Models;
using Services.Sessions;
using Services.Statuses.Models;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Services.Sync.Service;
using Services.Utilities;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The v1 receipt surface (docs/sync-receipts.md) against a real PostgreSQL and the real services: a
/// device proves what IT holds of a v1 message, the person's public mark follows from the first such
/// proof, a frozen archive moves private progress only, malformed Seen is refused, and the status changes this
/// produces are delivered by kind - the public one to everyone still entitled to the message, the
/// private one to the exact SQLite copy that reported it and to nothing else, and nothing at all beyond
/// a frozen archive's fixed bound.
///
/// Two of the cases below are about the PUBLIC state being one fact per person: the stored rows are per
/// stint, a rejoin legitimately produces a second one, and every reader answers from the same fold.
///
/// Nothing here is a stand-in except the SignalR sink and the broker, which a test process cannot have.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class SyncReceiptTests(DatabaseFixture fixture)
{
	private static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	// ---------------------------------------------------------------- helpers

	/// <summary>One accepted v1 message: exactly what the hub's v1 send commits.</summary>
	private sealed record Accepted(AcceptedMessage Message, long OutboxId);

	private static async Task<Accepted> SendAsync(
		MembershipTestContext context, AppDbContext db, TestMember sender, int legacyChatId,
		string clientOperationId = "op-1", string text = "hello")
	{
		using TestAuthorKey key = new();
		AuthorKeyReference reference = new(
			sender.Account.Id, legacyChatId.ToString(), $"authkey-{Guid.NewGuid():N}", "1");

		Assert.True((await context.AuthorKeys(db).RegisterAsync(sender.Principal, reference, key.Spki)).IsSuccess);

		string chatId = legacyChatId.ToString();
		SyncMembershipEntity stint = await StintAsync(db, chatId, sender.Account.Id, SyncMembershipState.Active);

		MessageBinding binding = new(
			SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(sender.Account.Id, sender.Device.Id, sender.Instance.Id), clientOperationId),
			chatId, reference, OperationKind.SendText);
		(string signedPackage, byte[] messageKey) = key.Build(binding, text);

		Result<AcceptanceOutcome> result = await context.Acceptance(db).AcceptAsync(
			sender.Principal,
			new SendMessageRequest(
				SyncProtocol.Version,
				new MembershipScope(chatId, stint.Id, stint.RightsVersion.ToString()),
				signedPackage,
				Base64Url.Encode(messageKey)));

		Assert.True(result.IsSuccess);
		AcceptedOperation accepted = Assert.IsType<AcceptedOperation>(result.Data.Result);
		Assert.NotNull(result.Data.OutboxId);

		return new Accepted(accepted.Result, result.Data.OutboxId!.Value);
	}

	internal static Task<SyncMembershipEntity> StintAsync(
		AppDbContext db, string chatId, string accountId, SyncMembershipState state) =>
		db.SyncMemberships.AsNoTracking()
			.SingleAsync(m => m.ChatId == chatId && m.AccountId == accountId && m.State == state);

	/// <summary>A receipt exactly as the device builds it: its own identity, the stint it is reporting under.</summary>
	internal static ReceiptRequest Receipt(
		TestMember device, SyncMembershipEntity stint, string messageId, ReceiptKind kind,
		string clientOperationId = "rcpt-1", long? rightsVersion = null, SeenObservation? observation = null) =>
		new(SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(device.Account.Id, device.Device.Id, device.Instance.Id), clientOperationId),
			new MembershipScope(stint.ChatId, stint.Id, (rightsVersion ?? stint.RightsVersion).ToString()),
			messageId,
			kind,
			observation);

	private static Task<SyncMessageDeviceStateEntity?> DeviceStateAsync(AppDbContext db, string messageId, TestMember device) =>
		db.SyncMessageDeviceStates.AsNoTracking().FirstOrDefaultAsync(
			s => s.MessageId == messageId
				&& s.DeviceRegistrationId == device.Device.Id
				&& s.LocalInstanceId == device.Instance.Id);

	private static Task<List<SyncMessageRecipientStateEntity>> RecipientStatesAsync(
		AppDbContext db, string messageId, TestMember person) =>
		db.SyncMessageRecipientStates.AsNoTracking()
			.Where(s => s.MessageId == messageId && s.AccountId == person.Account.Id)
			.ToListAsync();

	private static Task<List<SyncOutboxEntity>> OutboxAsync(AppDbContext db, string messageId, SyncChangeKind kind) =>
		db.SyncOutbox.AsNoTracking()
			.Where(o => o.MessageId == messageId && o.ChangeKind == kind)
			.OrderBy(o => o.Id)
			.ToListAsync();

	private static DeliveryTask TaskFor(SyncOutboxEntity row) => new(
		SyncProtocol.Version,
		row.Id,
		row.ChatId,
		row.MessageId,
		row.ChangeSequence.ToString(),
		DeliveryEventId.ForChatChange(row.ChatId, row.ChangeSequence));

	private static LiveEvent EventOf(SentEvent sent)
	{
		Assert.Equal("sync-change", sent.Event);
		return JsonSerializer.Deserialize<LiveEvent>(Assert.IsType<string>(sent.Payload), SyncJson)!;
	}

	// ---------------------------------------------------------------- Seen helpers

	/// <summary>
	/// A clock pinned to a whole second. The Seen cases below compare EXACT instants, and the wire form
	/// (<c>RfcTimestamp</c>/<c>ClockTimestamp</c>) carries three fractional digits: an original client
	/// instant that is parsed back out of a string can only equal what was put in when the source instant
	/// is already on a millisecond boundary, which <c>DateTimeOffset.UtcNow</c> is not.
	/// </summary>
	private MembershipTestContext SeenContext() =>
		new(fixture, new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

	/// <summary>
	/// One REAL <c>sync-clock-probe</c> exchange for this device on this physical connection, returned as
	/// the <see cref="ClockSample"/> the device would build from it: the three server-held values exactly
	/// as answered, plus the one field only the client knows - its own receive time, placed 40 ms after the
	/// probe so the conservative offset interval is a few tens of milliseconds wide and well inside the
	/// contract's 60 s bound.
	/// </summary>
	private static async Task<ClockSample> ProbeAsync(
		MembershipTestContext context, AppDbContext db, TestMember device, string connectionId)
	{
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		ClockProbeService probes = new(db, new Services.Sessions.Service.SessionTrustChecker(db, context.Clock), context.Clock);

		SyncResult<ClockProbeResult> probe = await probes.ProbeAsync(
			device.Principal,
			connectionId,
			new ClockProbeRequest(
				SyncProtocol.Version,
				new DeviceContext(device.Account.Id, device.Device.Id, device.Instance.Id),
				Services.Sessions.RfcTimestamp.Format(now.AddMilliseconds(-20))));

		Assert.True(probe.IsSuccess);
		ClockProbeResult answer = probe.Value!;

		return new ClockSample(
			answer.SampleId,
			answer.ServerReceivedAtUtc,
			answer.ServerSentAtUtc,
			answer.ClientSentAtUtc,
			Services.Sessions.RfcTimestamp.Format(now.AddMilliseconds(40)));
	}

	// ---------------------------------------------------------------- accepting a receipt

	[Fact]
	public async Task ReceivedReceipt_RecordsDeviceAndPersonOnce_AndARepeatIsAlreadyApplied()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		SyncResult<ReceiptAcceptance> first = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received));

		Assert.True(first.IsSuccess);
		Assert.Equal(ReceiptDisposition.Applied, first.Value!.Result.Disposition);
		Assert.NotNull(first.Value.Result.StateVersion);
		Assert.True(first.Value.QueuedForDelivery);

		// A readable copy implies the bytes are on disk, so Received back-fills the earlier step.
		SyncMessageDeviceStateEntity? device = await DeviceStateAsync(db, accepted.Message.MessageId, group.Second);
		Assert.NotNull(device);
		Assert.NotNull(device.CiphertextStoredAtUtc);
		Assert.NotNull(device.ReceivedAtUtc);
		Assert.Null(device.ObservedSeenAtUtc);

		SyncMessageRecipientStateEntity person = Assert.Single(
			await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));
		Assert.NotNull(person.ReceivedAtUtc);
		// Received is not an observation: no Seen, no reason, and nothing for unread to recompute.
		Assert.Null(person.SeenAtUtc);
		Assert.Null(person.SeenReason);

		long unreadBefore = (await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id)).Count;

		// The retry after a lost answer: the same disposition's idempotent twin, the same version, and no
		// second row anywhere.
		SyncResult<ReceiptAcceptance> again = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received, clientOperationId: "rcpt-2"));

		Assert.Equal(ReceiptDisposition.AlreadyApplied, again.Value!.Result.Disposition);
		Assert.Equal(first.Value.Result.StateVersion, again.Value.Result.StateVersion);
		Assert.False(again.Value.QueuedForDelivery);
		Assert.Single(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Equal(
			unreadBefore,
			(await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id)).Count);

		// One journal entry and one outbox row per committed change - never one per reported receipt.
		Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));
		Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.DeviceState));
	}

	[Fact]
	public async Task ReceivedReceipt_PreservesTheFull128CharacterInstanceIdInTheOutbox()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		string instanceId = group.Second.Instance.Id.PadRight(128, 'x');
		SyncLocalInstanceEntity instance = new(instanceId, group.Second.Device.Id, context.Clock.GetUtcNow().UtcDateTime);
		db.SyncLocalInstances.Add(instance);
		SyncDeviceSessionEntity session = await db.SyncDeviceSessions.SingleAsync(s => s.Id == group.Second.Session.Id);
		session.LocalInstanceId = instanceId;
		await db.SaveChangesAsync();

		TestMember device = group.Second with { Instance = instance };
		ClaimsIdentity identity = (ClaimsIdentity)device.Principal.Identity!;
		identity.RemoveClaim(identity.FindFirst(SessionClaimTypes.LocalInstanceId)!);
		identity.AddClaim(new Claim(SessionClaimTypes.LocalInstanceId, instanceId));

		SyncMembershipEntity stint = await StintAsync(db, accepted.Message.ChatId, device.Account.Id, SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			device.Principal, Receipt(device, stint, accepted.Message.MessageId, ReceiptKind.Received))).IsSuccess);

		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.DeviceState));
		Assert.Equal(instanceId, row.SecondaryId);
	}

	[Fact]
	public async Task StoredCiphertextReceipt_IsPrivateProgressOnly()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.CiphertextStored));

		Assert.Equal(ReceiptDisposition.Applied, result.Value!.Result.Disposition);

		// "Записването само на ciphertext се отчита отделно": stored bytes are not readiness.
		SyncMessageDeviceStateEntity? device = await DeviceStateAsync(db, accepted.Message.MessageId, group.Second);
		Assert.NotNull(device);
		Assert.NotNull(device.CiphertextStoredAtUtc);
		Assert.Null(device.ReceivedAtUtc);
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Empty(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));
	}

	[Fact]
	public async Task ReceiptForOwnMessage_IsPrivateProgressOnly()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Founder.Account.Id, SyncMembershipState.Active);

		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Founder.Principal, Receipt(group.Founder, stint, accepted.Message.MessageId, ReceiptKind.Received));

		Assert.Equal(ReceiptDisposition.Applied, result.Value!.Result.Disposition);
		Assert.NotNull(await DeviceStateAsync(db, accepted.Message.MessageId, group.Founder));

		// An author is not its own recipient and is excluded from every proportion.
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Founder));
	}

	[Fact]
	public async Task ReceiptUnderAFrozenStint_MovesPrivateProgressOnly()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		SyncMembershipEntity frozen = await StintAsync(
			db, accepted.Message.ChatId, group.Third.Account.Id, SyncMembershipState.Frozen);

		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Third.Principal, Receipt(group.Third, frozen, accepted.Message.MessageId, ReceiptKind.Received));

		// The archive is downloadable and confirmable - that is what the private record is for - but
		// "Публичните отметки и unread в замразения чат остават непроменени".
		Assert.Equal(ReceiptDisposition.Applied, result.Value!.Result.Disposition);
		Assert.NotNull(await DeviceStateAsync(db, accepted.Message.MessageId, group.Third));
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Third));
		Assert.Empty(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));
	}

	[Fact]
	public async Task ReceiptAfterARejoinWhoseSharedPeriodOverlaps_StillPublishesThePersonsReceived()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		// Removed, then the archive is confirmed by that device: private progress exists and no public
		// mark does.
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		SyncMembershipEntity frozen = await StintAsync(
			db, accepted.Message.ChatId, group.Third.Account.Id, SyncMembershipState.Frozen);
		Assert.Equal(
			ReceiptDisposition.Applied,
			(await context.Statuses(db).AcceptSyncReceiptAsync(
				group.Third.Principal, Receipt(group.Third, frozen, accepted.Message.MessageId, ReceiptKind.Received)))
				.Value!.Result.Disposition);
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Third));

		// Re-added with a period that covers the same message again.
		context.Clock.Advance(TimeSpan.FromMinutes(5));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Third.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.LastTenDays, 0))).IsSuccess);

		SyncMembershipEntity rejoined = await StintAsync(
			db, accepted.Message.ChatId, group.Third.Account.Id, SyncMembershipState.Active);

		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Third.Principal,
			Receipt(group.Third, rejoined, accepted.Message.MessageId, ReceiptKind.Received, clientOperationId: "rcpt-rejoin"));

		// The device row is already complete, so the private half changes nothing - and the public mark
		// the newly active stint owes must still be written. Losing it here is exactly the overlap bug:
		// the author would never see this person as having received the message.
		Assert.Equal(ReceiptDisposition.Applied, result.Value!.Result.Disposition);
		SyncMessageRecipientStateEntity person = Assert.Single(
			await RecipientStatesAsync(db, accepted.Message.MessageId, group.Third));
		Assert.Equal(rejoined.Id, person.MembershipId);
		Assert.NotNull(person.ReceivedAtUtc);

		// The private row still names the stint its FIRST receipt was obtained under: the rejoin does not
		// move the old archive's progress.
		SyncMessageDeviceStateEntity? device = await DeviceStateAsync(db, accepted.Message.MessageId, group.Third);
		Assert.NotNull(device);
		Assert.Equal(frozen.Id, device.MembershipId);
	}

	[Fact]
	public async Task ReceiptForAMessageOutsideTheNamedStintsGrants_IsTerminallyNotApplicable()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		// Added afterwards with no previous history: this stint's grants start after the message.
		context.Clock.Advance(TimeSpan.FromMinutes(5));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Outsider.Account.Id, SyncMembershipState.Active);

		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Outsider.Principal, Receipt(group.Outsider, stint, accepted.Message.MessageId, ReceiptKind.Received));

		// Terminal, with no StateVersion: the device's queue drops it instead of retrying forever, and
		// nothing is written about a message this stint may not read.
		Assert.True(result.IsSuccess);
		Assert.Equal(ReceiptDisposition.NotApplicable, result.Value!.Result.Disposition);
		Assert.Null(result.Value.Result.StateVersion);
		Assert.False(result.Value.QueuedForDelivery);
		Assert.Null(await DeviceStateAsync(db, accepted.Message.MessageId, group.Outsider));
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Outsider));
	}

	[Fact]
	public async Task ReceiptOfAnUnknownMessage_IsTerminallyNotApplicable()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, group.Chat.Id.ToString(), group.Second.Account.Id, SyncMembershipState.Active);

		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, Guid.NewGuid().ToString("D"), ReceiptKind.Received));

		Assert.Equal(ReceiptDisposition.NotApplicable, result.Value!.Result.Disposition);
		Assert.Null(result.Value.Result.StateVersion);
	}

	// ---------------------------------------------------------------- rights, identity and shape

	[Fact]
	public async Task ReceiptWithAStaleRightsVersion_IsStillApplied_ButAHigherOneReconciles()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		// An offline receipt carries the rights version of its enqueue moment; the authority for whether
		// it still applies is the stint's grants, not that number.
		SyncResult<ReceiptAcceptance> stale = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.CiphertextStored, rightsVersion: 0));

		Assert.True(stale.IsSuccess);
		Assert.Equal(ReceiptDisposition.Applied, stale.Value!.Result.Disposition);

		// A version the server never issued is a diverged view: reconciled, never dropped.
		SyncResult<ReceiptAcceptance> ahead = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received,
				clientOperationId: "rcpt-ahead", rightsVersion: stint.RightsVersion + 10));

		Assert.False(ahead.IsSuccess);
		Assert.Equal(SyncErrorCode.RightsChanged, ahead.Failure!.Code);
		Assert.Null((await DeviceStateAsync(db, accepted.Message.MessageId, group.Second))!.ReceivedAtUtc);
	}

	[Fact]
	public async Task ReceiptNamingAnotherDevicesIdentity_IsRefusedAndWritesNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		// The whole identity tuple or nothing: this is the caller's own session reporting under somebody
		// else's device. It must not be silently re-attributed to the caller's own instance.
		ReceiptRequest foreign = Receipt(group.Third, stint, accepted.Message.MessageId, ReceiptKind.Received);
		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, foreign);

		Assert.False(result.IsSuccess);
		Assert.Equal(SyncErrorCode.InvalidRequest, result.Failure!.Code);
		Assert.Null(await DeviceStateAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Null(await DeviceStateAsync(db, accepted.Message.MessageId, group.Third));

		// Same request, but only the local instance is somebody else's - still the whole tuple.
		ReceiptRequest wrongInstance = foreign with
		{
			Operation = new OperationIdentity(
				new DeviceContext(group.Second.Account.Id, group.Second.Device.Id, group.Third.Instance.Id), "rcpt-3"),
		};

		Assert.Equal(
			SyncErrorCode.InvalidRequest,
			(await context.Statuses(db).AcceptSyncReceiptAsync(group.Second.Principal, wrongInstance)).Failure!.Code);
	}

	[Fact]
	public async Task ReceiptFromARevokedDevice_IsTransientlyRefused_NotDropped()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		SyncDeviceRegistrationEntity revoked = await db.SyncDeviceRegistrations.SingleAsync(d => d.Id == group.Second.Device.Id);
		revoked.TrustState = DeviceTrustState.Revoked;
		revoked.RevokedAtUtc = context.Clock.GetUtcNow().UtcDateTime;
		revoked.TrustVersion += 1;
		await db.SaveChangesAsync();

		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received));

		// A SyncFailure, never NotApplicable: an authorization failure must not make a device drop a
		// receipt it genuinely owes.
		Assert.False(result.IsSuccess);
		Assert.Equal(SyncErrorCode.SessionExpired, result.Failure!.Code);
		Assert.Null(await DeviceStateAsync(db, accepted.Message.MessageId, group.Second));
	}

	[Fact]
	public async Task MalformedSeenAndNonSeenObservations_AreRefused()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		// Seen now requires its original observation. Missing observation is malformed.
		SyncResult<ReceiptAcceptance> seen = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Seen));

		Assert.False(seen.IsSuccess);
		Assert.Equal(SyncErrorCode.InvalidRequest, seen.Failure!.Code);

		// "Only Seen carries Observation; other receipt kinds require null."
		SyncResult<ReceiptAcceptance> observedReceived = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received,
				observation: new SeenObservation(
					Services.Sessions.RfcTimestamp.Format(context.Clock.GetUtcNow().UtcDateTime), false, null, null)));

		Assert.Equal(SyncErrorCode.InvalidRequest, observedReceived.Failure!.Code);

		// And an unsupported protocol version fails before any mutation at all.
		ReceiptRequest wrongVersion = Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received)
			with { ProtocolVersion = SyncProtocol.Version + 1 };

		Assert.Equal(
			SyncErrorCode.UnsupportedVersion,
			(await context.Statuses(db).AcceptSyncReceiptAsync(group.Second.Principal, wrongVersion)).Failure!.Code);

		Assert.Null(await DeviceStateAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));
	}

	[Fact]
	public async Task AFirstReceipt_QueuesItsStatuses_AndARepeatQueuesNothing()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);
		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);
		ReceiptRequest receipt = Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received);

		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(group.Second.Principal, receipt)).Value!.QueuedForDelivery);
		Assert.False((await context.Statuses(db).AcceptSyncReceiptAsync(group.Second.Principal, receipt)).Value!.QueuedForDelivery);

		Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));
		Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.DeviceState));
	}

	// ---------------------------------------------------------------- delivering a status change

	[Fact]
	public async Task PublicStatusDelivery_ReachesEveryStillEntitledPerson_AndNoFrozenArchive()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received))).IsSuccess);

		// The third member is removed AFTER the status was recorded: its archive is resolved at its own
		// snapshot and must not receive anything produced after the freeze.
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));
		Assert.Equal(group.Second.Account.Id, row.SecondaryId);

		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(TaskFor(row));

		Assert.False(outcome.IsUnprocessable);
		Assert.Equal(2, outcome.DeviceSends);
		Assert.DoesNotContain(context.Hub.Sent, s => s.Audience.Contains($"session:{group.Third.Session.Id}"));

		SentEvent toAuthor = Assert.Single(context.Hub.Sent, s => s.Audience.Single() == $"session:{group.Founder.Session.Id}");
		LiveEvent live = EventOf(toAuthor);

		Assert.Equal(ChangeKind.RecipientState, live.Change.Kind);
		Assert.Equal(group.Founder.Account.Id, live.AccountContextId);
		Assert.Null(live.Change.Message);
		Assert.Null(live.Change.DeviceState);

		MessageRecipientState state = Assert.IsType<MessageRecipientState>(live.Change.RecipientState);
		Assert.Equal(accepted.Message.MessageId, state.MessageId);
		Assert.Equal(group.Second.Account.Id, state.RecipientAccountContextId);
		Assert.NotNull(state.ReceivedAtUtc);
		Assert.Null(state.Seen);

		// The canonical id of this fact, so a live event and a later delta page deduplicate.
		Assert.Equal(
			$"{accepted.Message.ChatId}:recipientState:{accepted.Message.MessageId}:{group.Second.Account.Id}:{state.Version}",
			live.Change.EventId);
	}

	internal sealed class RemoveBeforeReadingRecipientStates(
		MembershipTestContext context, AppDbContext db, SharedHistoryTests.Group group) : DbCommandInterceptor
	{
		private bool _done;

		public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
			DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
		{
			if (!_done && command.CommandText.Contains("FROM \"SyncMessageRecipientStates\""))
			{
				_done = true;
				Assert.True((await context.Membership(db).RemoveMemberAsync(
					group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
				await SendAsync(context, db, group.Second, group.Chat.Id, "own-send-after-removal");
			}

			return result;
		}
	}

	[Fact]
	public async Task PublicStatusDelivery_RemovalDuringDelivery_ExcludesSeenRecordedAfterRemoval()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);
		string messageId = accepted.Message.MessageId;
		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, messageId, ReceiptKind.Received))).IsSuccess);
		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, messageId, SyncChangeKind.RecipientState));

		context.Hub.Sent.Clear();
		await using AppDbContext consumer = fixture.CreateContext(new RemoveBeforeReadingRecipientStates(context, db, group));
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(TaskFor(row));

		Assert.False(outcome.IsUnprocessable);
		Assert.NotNull(Assert.Single(await RecipientStatesAsync(db, messageId, group.Second)).SeenAtUtc);
		SentEvent sent = Assert.Single(context.Hub.Sent, s => s.Event == "sync-change" && s.Audience.Contains($"session:{group.Third.Session.Id}"));
		MessageRecipientState state = Assert.IsType<MessageRecipientState>(EventOf(sent).Change.RecipientState);
		Assert.NotNull(state.ReceivedAtUtc);
		Assert.Null(state.Seen);
	}

	[Fact]
	public async Task PrivateStatusDelivery_ReachesOnlyTheReportingLocalInstance()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember otherCopy = await context.AddDeviceAsync(db, group.Second);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.CiphertextStored))).IsSuccess);

		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.DeviceState));
		Assert.Equal(group.Second.Instance.Id, row.SecondaryId);

		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(TaskFor(row));

		Assert.Equal(1, outcome.DeviceSends);
		SentEvent sent = Assert.Single(context.Hub.Sent);

		// This SQLite copy and nothing else: not the person's other devices, not the author, and not even
		// the same registration's other local instance.
		Assert.Equal($"sync-instance:{group.Second.Instance.Id}", sent.Audience.Single());
		Assert.DoesNotContain(context.Hub.Sent, s => s.Audience.Contains($"sync-instance:{otherCopy.Instance.Id}"));
		Assert.DoesNotContain(context.Hub.Sent, s => s.Audience.Any(a => a.StartsWith("sync-device:", StringComparison.Ordinal)));

		LiveEvent live = EventOf(sent);
		Assert.Equal(ChangeKind.DeviceState, live.Change.Kind);
		Assert.Null(live.Change.Message);
		Assert.Null(live.Change.RecipientState);

		MessageDeviceState state = Assert.IsType<MessageDeviceState>(live.Change.DeviceState);
		Assert.Equal(accepted.Message.MessageId, state.MessageId);
		Assert.Equal(group.Second.Instance.Id, state.Device.LocalInstanceId);
		Assert.Equal(group.Second.Device.Id, state.Device.DeviceRegistrationId);
		Assert.NotNull(state.CiphertextStoredAtUtc);
		Assert.Null(state.ReceivedAtUtc);
	}

	[Fact]
	public async Task StatusDelivery_StillKnowsItsKind_AfterTheChatJournalWasPruned()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received))).IsSuccess);

		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));

		// Retention prunes the journal after 30 days; a task that waited longer than that must still know
		// what it delivers: the kind and the reference come from its own row.
		string chatId = accepted.Message.ChatId;
		await db.SyncChatChanges.Where(c => c.ChatId == chatId).ExecuteDeleteAsync();

		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(TaskFor(row));

		Assert.False(outcome.IsUnprocessable);
		Assert.True(outcome.DeviceSends > 0);
		Assert.All(context.Hub.Sent, s => Assert.Equal(ChangeKind.RecipientState, EventOf(s).Change.Kind));

		// And the message body is NOT re-shipped: a status task never materializes a content key.
		Assert.All(context.Hub.Sent, s => Assert.Null(EventOf(s).Change.Message));
	}

	[Fact]
	public async Task PrivateStatusDeliveryUnderAFrozenStint_SendsNothing_AndLeavesTheArchiveBoundAlone()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		SyncMembershipEntity frozen = await StintAsync(
			db, accepted.Message.ChatId, group.Third.Account.Id, SyncMembershipState.Frozen);

		// The archive's bound: stamped at freeze time and fixed forever. Everything this test does happens
		// after it.
		long bound = (await db.SyncMembershipMetadataSnapshots.AsNoTracking()
			.SingleAsync(s => s.MembershipId == frozen.Id)).CapturedAtChangeSequence;

		// The removed member's device confirms the archive it downloaded - the whole reason the private
		// record exists, and in bulk the common case: one receipt per archived message.
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Third.Principal,
			Receipt(group.Third, frozen, accepted.Message.MessageId, ReceiptKind.Received))).IsSuccess);

		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.DeviceState));

		// The structural reason nothing may be emitted: the change sits ABOVE the frozen bound, so an
		// event carrying it would name a position the archive's own stream can never reach.
		Assert.True(row.ChangeSequence > bound);

		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		DeliveryOutcome outcome = await context.Delivery(consumer).DeliverAsync(TaskFor(row));

		// Consumed as a no-op, not as a failure: the task is finished and never retried, and no device -
		// not even the reporting instance - is addressed.
		Assert.False(outcome.IsUnprocessable);
		Assert.Equal(0, outcome.DeviceSends);
		Assert.Empty(context.Hub.Sent);

		// The archive bound did not move, and the private state, its journal entry and the ACK are all
		// still durable - delivery writes nothing either way.
		Assert.Equal(
			bound,
			(await db.SyncMembershipMetadataSnapshots.AsNoTracking()
				.SingleAsync(s => s.MembershipId == frozen.Id)).CapturedAtChangeSequence);

		SyncMessageDeviceStateEntity? device = await DeviceStateAsync(db, accepted.Message.MessageId, group.Third);
		Assert.NotNull(device);
		Assert.NotNull(device.ReceivedAtUtc);

		string chatId = accepted.Message.ChatId;
		Assert.NotEmpty(await db.SyncChatChanges.AsNoTracking()
			.Where(c => c.ChatId == chatId
				&& c.ReferenceId == accepted.Message.MessageId
				&& c.Kind == SyncChangeKind.DeviceState)
			.ToListAsync());
	}

	// ---------------------------------------------------------------- one person, one public state

	[Fact]
	public async Task TwoStintRowsOfOnePerson_ProjectAsOneCanonicalState_AndTheFrozenCaptureAgrees()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		// The incoming message both of this person's stints will end up holding a public row for.
		Accepted incoming = await SendAsync(context, db, group.Founder, group.Chat.Id, clientOperationId: "op-incoming");
		string chatId = incoming.Message.ChatId;

		// Their own send marks it logically Seen with reason OwnSend - under the stint they are in NOW.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		await SendAsync(context, db, group.Second, group.Chat.Id, clientOperationId: "op-own-1", text: "mine");

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		SyncMembershipEntity archived = await StintAsync(db, chatId, group.Second.Account.Id, SyncMembershipState.Frozen);

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Second.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.LastTenDays, 0))).IsSuccess);

		SyncMembershipEntity rejoined = await StintAsync(db, chatId, group.Second.Account.Id, SyncMembershipState.Active);

		// HistoryShared created the new stint's row during AddMembers and copied the first accepted mark.
		// A subsequent OwnSend must leave that mark unchanged. Public readers still fold the two stint
		// rows into one person's status; no receipt is involved.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		await SendAsync(context, db, group.Second, group.Chat.Id, clientOperationId: "op-own-2", text: "mine again");

		List<SyncMessageRecipientStateEntity> rows = await RecipientStatesAsync(db, incoming.Message.MessageId, group.Second);
		Assert.Equal(2, rows.Count);

		SyncMessageRecipientStateEntity archiveRow = Assert.Single(rows, r => r.MembershipId == archived.Id);
		SyncMessageRecipientStateEntity currentRow = Assert.Single(rows, r => r.MembershipId == rejoined.Id);
		Assert.Equal(archiveRow.SeenAtUtc, currentRow.SeenAtUtc);
		Assert.Equal(archiveRow.SeenAcceptedSequence, currentRow.SeenAcceptedSequence);
		Assert.True(currentRow.SeenScopeSequence > archiveRow.SeenScopeSequence);
		Assert.False(archiveRow.SeenScopeNeverCounted);
		Assert.True(currentRow.SeenScopeNeverCounted);

		long head = (await db.SyncChatSequenceCounters.AsNoTracking().SingleAsync(c => c.ChatId == chatId)).NextChangeSequence - 1;
		SyncScopeContext scope = new(chatId, rejoined.Id, rejoined.RightsVersion, head, false, rejoined.Id);

		MessageRecipientState? state = await context.Projection(db).RecipientStateAsync(
			scope, incoming.Message.MessageId, group.Second.Account.Id, default);

		// ONE state, and it is the EARLIEST proof of each fact - not whichever row the query happened to
		// return first. A person's public status must not jump forward because a newer stint repeated an
		// older mark.
		Assert.NotNull(state);
		// OwnSend is a LOGICAL mark: nobody's device ever confirmed holding this message, so the public
		// Received stays absent on both rows and in the fold. Seen without Received is the honest answer.
		Assert.Null(archiveRow.ReceivedAtUtc);
		Assert.Null(currentRow.ReceivedAtUtc);
		Assert.Null(state.ReceivedAtUtc);
		Assert.NotNull(state.Seen);
		Assert.Equal(SeenReason.OwnSend, state.Seen.Reason);
		Assert.Equal(Services.Sessions.RfcTimestamp.Format(archiveRow.SeenAtUtc!.Value), state.Seen.SeenAtUtc);

		// The sum of the contributing rows: monotone, because every row only increments and none is ever
		// deleted - a maximum would have swallowed the second row's change.
		Assert.Equal((archiveRow.Version + currentRow.Version).ToString(), state.Version);
		Assert.NotNull(state.ScopeSeen);
		Assert.Equal(rejoined.Id, state.ScopeSeen.MembershipId);
		Assert.Equal(currentRow.Version.ToString(), state.ScopeSeen.Version);
		Assert.Equal(currentRow.SeenScopeSequence!.Value.ToString(), state.ScopeSeen.CommittedSequence);
		// The canonical reason is OwnSend, but THIS stint obtained the message through HistoryShared.
		Assert.True(state.ScopeSeen.NeverCounted);

		// And a PAGE describes the person once, not once per stint row.
		SyncCallerIdentity caller = (await SyncCallerIdentity.ResolveAsync(db, group.Founder.Principal, default))!;
		SyncMembershipEntity authorStint = await StintAsync(db, chatId, group.Founder.Account.Id, SyncMembershipState.Active);
		SyncMessageEntity messageRow = await db.SyncMessages.AsNoTracking().SingleAsync(m => m.Id == incoming.Message.MessageId);

		IReadOnlyList<SyncProjection.MessageGroup> described = await context.Projection(db).DescribeMessagesAsync(
			new SyncScopeContext(chatId, authorStint.Id, authorStint.RightsVersion, head, false, authorStint.Id),
			[messageRow], caller, includeStatuses: true, default);

		Assert.Single(
			Assert.Single(described).Changes,
			c => string.Equals(c.RecipientState?.RecipientAccountContextId, group.Second.Account.Id, StringComparison.Ordinal));

		// Freezing the SECOND stint captures the same fold - the archive records the state the chat was
		// actually showing, so an immutable snapshot cannot be born holding the later time.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		SyncMembershipMessageStatusSnapshotEntity snapshot = await db.SyncMembershipMessageStatusSnapshots.AsNoTracking()
			.SingleAsync(s => s.MembershipId == rejoined.Id
				&& s.MessageId == incoming.Message.MessageId
				&& s.RecipientAccountId == group.Second.Account.Id);

		Assert.Null(snapshot.ReceivedAtUtc);
		Assert.Equal(archiveRow.SeenAtUtc, snapshot.SeenAtUtc);
		Assert.Equal(SyncSeenReason.OwnSend, snapshot.SeenReason);

		// The FIRST stint's snapshot is untouched by everything that happened after it was taken.
		SyncMembershipMessageStatusSnapshotEntity first = await db.SyncMembershipMessageStatusSnapshots.AsNoTracking()
			.SingleAsync(s => s.MembershipId == archived.Id
				&& s.MessageId == incoming.Message.MessageId
				&& s.RecipientAccountId == group.Second.Account.Id);

		Assert.Equal(archiveRow.SeenAtUtc, first.SeenAtUtc);
	}

	[Fact]
	public void FoldingOnePersonsRows_KeepsTheEarliestFacts_AndMovesForwardOnALateChange()
	{
		DateTime first = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
		DateTime later = first.AddMinutes(5);

		// An archive row that already carries the person's first proof, and a current-stint row written
		// after a rejoin.
		PublicRecipientState archive = new(1, first, first, SyncSeenReason.OwnSend);
		PublicRecipientState current = new(1, later, later, SyncSeenReason.Observed);

		PublicRecipientState folded = PublicRecipientState.Fold([archive, current]);

		Assert.Equal(first, folded.ReceivedAtUtc);
		Assert.Equal(first, folded.SeenAtUtc);
		// The first accepted transition owns the REASON too, not only the time.
		Assert.Equal(SyncSeenReason.OwnSend, folded.SeenReason);
		Assert.Equal(2, folded.Version);

		// Row order is not an input: the same set folds to the same state.
		Assert.Equal(folded, PublicRecipientState.Fold([current, archive]));

		// A late change on EITHER row moves the aggregate version forward and moves no recorded time. A
		// maximum would have reported 2 for the first case (unchanged, i.e. a lost change); an arbitrary
		// row's own version could report 1 (a regression).
		PublicRecipientState afterCurrentMoved = PublicRecipientState.Fold([archive, current with { Version = 2 }]);
		Assert.Equal(3, afterCurrentMoved.Version);
		Assert.Equal(first, afterCurrentMoved.SeenAtUtc);
		Assert.Equal(SyncSeenReason.OwnSend, afterCurrentMoved.SeenReason);

		// A third row appearing (another rejoin) starts at 0, so it cannot lower the aggregate either.
		Assert.Equal(
			2,
			PublicRecipientState.Fold([archive, current, new PublicRecipientState(0, null, null, null)]).Version);

		// Nothing known at all is the explicit empty state, which is what the single-row readers answered
		// before and what a frozen capture of a person who reported nothing must still record.
		PublicRecipientState nothing = PublicRecipientState.Fold([]);
		Assert.Equal(0, nothing.Version);
		Assert.Null(nothing.ReceivedAtUtc);
		Assert.Null(nothing.SeenAtUtc);
		Assert.Null(nothing.SeenReason);
	}

	[Fact]
	public async Task ReceiptWithAnUppercaseMessageId_IsMalformed_NotTerminallyNotApplicable()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		// A v1 message id is a CANONICAL lowercase UUID. Guid parsing is case-insensitive, so an uppercase
		// one has the right shape and names no row - it must be answered as the malformed request it is,
		// never as the terminal NotApplicable that would make a client casing bug drop every receipt it
		// ever sends.
		SyncResult<ReceiptAcceptance> result = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId.ToUpperInvariant(), ReceiptKind.Received));

		Assert.False(result.IsSuccess);
		Assert.Equal(SyncErrorCode.InvalidRequest, result.Failure!.Code);
		Assert.Null(await DeviceStateAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));

		// The same id in its canonical form is accepted, so the refusal above is the casing and nothing
		// else.
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received, clientOperationId: "rcpt-lower")))
			.IsSuccess);
	}

	[Fact]
	public async Task DeliveryTaskThatDoesNotDescribeItsOwnOutboxRow_IsUnprocessable()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(
			db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Received))).IsSuccess);

		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));

		// The row - not the broker payload - is the authority for what a task delivers, so a task that
		// disagrees with its own row is recorded with its reason instead of being delivered.
		DeliveryTask mismatched = TaskFor(row) with { ChangeSequence = (row.ChangeSequence + 1).ToString() };

		context.Hub.Sent.Clear();
		await using AppDbContext consumer = context.CreateContext();
		Assert.True((await context.Delivery(consumer).DeliverAsync(mismatched)).IsUnprocessable);
		Assert.Empty(context.Hub.Sent);
	}

	[Fact]
	public async Task SeenFallback_PreservesOriginal_AndDecrementsUnreadExactlyOnce()
	{
		MembershipTestContext context = SeenContext();
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "seen-first");
		context.Clock.Advance(TimeSpan.FromSeconds(1));
		Accepted second = await SendAsync(context, db, group.Founder, group.Chat.Id, "seen-second");

		SyncMembershipEntity stint = await StintAsync(db, first.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);
		SyncUnreadStateEntity before = await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id);
		Assert.Equal(2, before.Count);

		// An offline observation citing NO evidence at all: unprovable, so the server's own receipt time is
		// what everyone is shown - and the client's claim is still recorded, separately, so a disputed time
		// can be explained later.
		DateTime original = context.Clock.GetUtcNow().UtcDateTime;
		context.Clock.Advance(TimeSpan.FromMinutes(5));
		DateTime received = context.Clock.GetUtcNow().UtcDateTime;

		ReceiptRequest receipt = Receipt(group.Second, stint, first.Message.MessageId, ReceiptKind.Seen,
			observation: new SeenObservation(Services.Sessions.RfcTimestamp.Format(original), WasOffline: true, null, null));

		SyncResult<ReceiptAcceptance> applied = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, receipt, receiptConnectionId: "conn-seen");

		Assert.True(applied.IsSuccess);
		Assert.Equal(ReceiptDisposition.Applied, applied.Value!.Result.Disposition);

		// An observation is evidence that this copy HOLDS the message, so the two earlier private steps are
		// back-filled rather than left looking like a device that observed something it never stored.
		SyncMessageDeviceStateEntity device = (await DeviceStateAsync(db, first.Message.MessageId, group.Second))!;
		Assert.Equal(received, device.ObservedSeenAtUtc);
		Assert.Equal(original, device.ObservedSeenClientReportedAtUtc);
		Assert.NotNull(device.ReceivedAtUtc);
		Assert.NotNull(device.CiphertextStoredAtUtc);

		SyncMessageRecipientStateEntity person = Assert.Single(await RecipientStatesAsync(db, first.Message.MessageId, group.Second));
		Assert.Equal(received, person.SeenAtUtc);
		Assert.Equal(original, person.SeenClientReportedAtUtc);
		Assert.Equal(SyncSeenReason.Observed, person.SeenReason);
		// A real acceptance position, never the historical zero the migration back-fills onto pre-existing
		// logical marks.
		Assert.True(person.SeenAcceptedSequence > 0);
		// An OBSERVED Seen is physical proof, so this path - unlike the logical ones - does set Received.
		Assert.NotNull(person.ReceivedAtUtc);

		SyncUnreadStateEntity unread = await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id);
		Assert.Equal(1, unread.Count);
		Assert.Equal(second.Message.MessageId, unread.OldestUnreadMessageId);
		Assert.Equal(second.Message.MessageId, unread.LatestUnreadMessageId);

		long version = unread.Version;
		int journalCount = await db.SyncChatChanges.CountAsync(c => c.ChatId == stint.ChatId);

		// The retry after a lost answer, five minutes later: no second decrement, no new journal position
		// and no revision of either recorded instant.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		SyncResult<ReceiptAcceptance> repeat = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal, receipt, receiptConnectionId: "conn-seen");

		Assert.Equal(ReceiptDisposition.AlreadyApplied, repeat.Value!.Result.Disposition);
		Assert.Equal(version, (await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id)).Version);
		Assert.Equal(journalCount, await db.SyncChatChanges.CountAsync(c => c.ChatId == stint.ChatId));
		Assert.Equal(original, (await DeviceStateAsync(db, first.Message.MessageId, group.Second))!.ObservedSeenClientReportedAtUtc);

		// The unread movement owes its own journal position, keyed by the stint whose counter moved.
		Assert.Contains(await db.SyncChatChanges.AsNoTracking().Where(c => c.ChatId == stint.ChatId).ToListAsync(),
			c => c.Kind == SyncChangeKind.Unread && c.ReferenceId == stint.Id);
	}

	[Fact]
	public async Task SeenOnItsOwnConnection_TakesTheClientsTime_AndAnotherConnectionFallsBack()
	{
		MembershipTestContext context = SeenContext();
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted first = await SendAsync(context, db, group.Founder, group.Chat.Id, "online-first");
		Accepted second = await SendAsync(context, db, group.Founder, group.Chat.Id, "online-second");
		SyncMembershipEntity stint = await StintAsync(db, first.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		// A real probe of this exact device, answered on the physical connection "conn-online".
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		DateTime probedAt = context.Clock.GetUtcNow().UtcDateTime;
		ClockSample sample = await ProbeAsync(context, db, group.Second, "conn-online");

		// Inside the message's lifetime, after the probe's own client receive time, and EARLIER than the
		// server's receipt of the receipt below - which is the whole point of trusting the device's clock.
		DateTime observed = probedAt.AddMilliseconds(100);
		context.Clock.Advance(TimeSpan.FromMinutes(5));

		SyncResult<ReceiptAcceptance> online = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, first.Message.MessageId, ReceiptKind.Seen,
				observation: new SeenObservation(Services.Sessions.RfcTimestamp.Format(observed), WasOffline: false, sample, null)),
			receiptConnectionId: "conn-online");

		Assert.Equal(ReceiptDisposition.Applied, online.Value!.Result.Disposition);

		SyncMessageRecipientStateEntity accepted = Assert.Single(await RecipientStatesAsync(db, first.Message.MessageId, group.Second));
		Assert.Equal(observed, accepted.SeenAtUtc);
		Assert.Equal(observed, accepted.SeenClientReportedAtUtc);

		// The SAME observation and the SAME probe, reported over a different physical connection. An online
		// proof belongs to the transport it was taken on, and the connection id comes from the hub rather
		// than from anything the device can set, so this one falls back to the server's receipt time while
		// still keeping the original.
		DateTime fallbackAt = context.Clock.GetUtcNow().UtcDateTime;
		SyncResult<ReceiptAcceptance> elsewhere = await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Second.Principal,
			Receipt(group.Second, stint, second.Message.MessageId, ReceiptKind.Seen, clientOperationId: "rcpt-elsewhere",
				observation: new SeenObservation(Services.Sessions.RfcTimestamp.Format(observed), WasOffline: false, sample, null)),
			receiptConnectionId: "conn-somewhere-else");

		Assert.Equal(ReceiptDisposition.Applied, elsewhere.Value!.Result.Disposition);

		SyncMessageRecipientStateEntity fellBack = Assert.Single(await RecipientStatesAsync(db, second.Message.MessageId, group.Second));
		Assert.Equal(fallbackAt, fellBack.SeenAtUtc);
		Assert.Equal(observed, fellBack.SeenClientReportedAtUtc);

		// Both messages are read now, and each decremented the counter exactly once.
		Assert.Equal(0, (await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id)).Count);
	}

	[Fact]
	public async Task ASecondDevicesLaterSeenWithAnEarlierClock_NeverMovesThePublicMark()
	{
		MembershipTestContext context = SeenContext();
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		TestMember otherCopy = await context.AddDeviceAsync(db, group.Second);

		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);
		SyncMembershipEntity stint = await StintAsync(db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		// The SECOND copy takes its probe first - it was the one looking at the chat, while the first copy
		// was offline - and the observation it will report is that early moment.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		DateTime probedAt = context.Clock.GetUtcNow().UtcDateTime;
		ClockSample sample = await ProbeAsync(context, db, otherCopy, "conn-other-copy");
		DateTime earlyObservation = probedAt.AddMilliseconds(100);

		// But the FIRST copy's unprovable report arrives first, so the server's receipt time is what the
		// author is shown.
		context.Clock.Advance(TimeSpan.FromMinutes(5));
		DateTime publicSeenAt = context.Clock.GetUtcNow().UtcDateTime;
		DateTime firstOriginal = publicSeenAt.AddMinutes(-1);

		Assert.Equal(
			ReceiptDisposition.Applied,
			(await context.Statuses(db).AcceptSyncReceiptAsync(
				group.Second.Principal,
				Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Seen,
					observation: new SeenObservation(Services.Sessions.RfcTimestamp.Format(firstOriginal), WasOffline: true, null, null)),
				receiptConnectionId: "conn-first-copy")).Value!.Result.Disposition);

		SyncMessageRecipientStateEntity fixedMark = Assert.Single(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Equal(publicSeenAt, fixedMark.SeenAtUtc);
		long acceptanceOrder = fixedMark.SeenAcceptedSequence!.Value;
		long unreadVersion = (await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id)).Version;
		int publicChanges = (await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState)).Count;

		// Now the second copy reports its genuinely EARLIER, fully provable observation. This is the case a
		// min(SeenAtUtc) rule would get wrong: the author would watch a time they were already shown jump
		// six minutes backwards, and a rejoin would then inherit the moved value forever.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		SyncResult<ReceiptAcceptance> late = await context.Statuses(db).AcceptSyncReceiptAsync(
			otherCopy.Principal,
			Receipt(otherCopy, stint, accepted.Message.MessageId, ReceiptKind.Seen, clientOperationId: "rcpt-other-copy",
				observation: new SeenObservation(Services.Sessions.RfcTimestamp.Format(earlyObservation), WasOffline: false, sample, null)),
			receiptConnectionId: "conn-other-copy");

		// Applied: this copy's own private progress really did move.
		Assert.Equal(ReceiptDisposition.Applied, late.Value!.Result.Disposition);

		SyncMessageRecipientStateEntity afterwards = Assert.Single(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Equal(publicSeenAt, afterwards.SeenAtUtc);
		Assert.Equal(firstOriginal, afterwards.SeenClientReportedAtUtc);
		Assert.Equal(SyncSeenReason.Observed, afterwards.SeenReason);
		Assert.Equal(acceptanceOrder, afterwards.SeenAcceptedSequence);

		// The second copy's own row keeps its own truth - including the earlier instant it really observed,
		// which is exactly why the private and public records are separate rows.
		SyncMessageDeviceStateEntity secondCopy = (await DeviceStateAsync(db, accepted.Message.MessageId, otherCopy))!;
		Assert.Equal(earlyObservation, secondCopy.ObservedSeenAtUtc);
		Assert.Equal(earlyObservation, secondCopy.ObservedSeenClientReportedAtUtc);
		Assert.NotEqual(secondCopy.LocalInstanceId, (await DeviceStateAsync(db, accepted.Message.MessageId, group.Second))!.LocalInstanceId);

		// And nothing public happened a second time: no further unread movement and no further public
		// status change to deliver.
		Assert.Equal(unreadVersion, (await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == stint.Id)).Version);
		Assert.Equal(publicChanges, (await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState)).Count);
	}

	private sealed class PackageReads : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
	{
		public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
			System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
			Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
		{
			if (command.CommandText.StartsWith("SELECT") && command.CommandText.Contains("FROM \"SyncMessages\""))
				Assert.DoesNotContain("\"SignedPackage\"", command.CommandText);
			return ValueTask.FromResult(result);
		}
	}

	[Fact]
	public async Task LaterDeviceSeen_AndOwnSend_PreserveFirstPublicTimeAndOriginal()
	{
		MembershipTestContext context = SeenContext();
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		SyncMembershipEntity stint = await StintAsync(db, accepted.Message.ChatId, group.Second.Account.Id, SyncMembershipState.Active);

		context.Clock.Advance(TimeSpan.FromMinutes(2));
		DateTime firstOriginal = context.Clock.GetUtcNow().UtcDateTime;
		ReceiptRequest first = Receipt(group.Second, stint, accepted.Message.MessageId, ReceiptKind.Seen,
			observation: new SeenObservation(Services.Sessions.RfcTimestamp.Format(firstOriginal), WasOffline: false, null, null));

		await using var statusDb = fixture.CreateContext(new PackageReads());
		Assert.True((await context.Statuses(statusDb).AcceptSyncReceiptAsync(
			group.Second.Principal, first, receiptConnectionId: "conn-1")).IsSuccess);

		SyncMessageRecipientStateEntity recorded = Assert.Single(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));

		// A changed observation on retry cannot revise either the original or the chosen time: the door is
		// one-way, and the answer is the idempotent twin of the first.
		context.Clock.Advance(TimeSpan.FromMinutes(2));
		ReceiptRequest late = first with { Observation = first.Observation! with {
			ClientObservedAtUtc = Services.Sessions.RfcTimestamp.Format(firstOriginal.AddMinutes(-1)) } };

		Assert.Equal(
			ReceiptDisposition.AlreadyApplied,
			(await context.Statuses(db).AcceptSyncReceiptAsync(
				group.Second.Principal, late, receiptConnectionId: "conn-1")).Value!.Result.Disposition);

		// And the OwnSend pass, which runs for the SAME stint, finds the mark already there and leaves
		// every field of it alone - including the reason, which must stay Observed rather than becoming the
		// weaker OwnSend.
		await SendAsync(context, statusDb, group.Second, group.Chat.Id, "own-after-observed");

		SyncMessageRecipientStateEntity current = Assert.Single(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Second));
		Assert.Equal(recorded.SeenAtUtc, current.SeenAtUtc);
		Assert.Equal(recorded.SeenAcceptedSequence, current.SeenAcceptedSequence);
		Assert.Equal(firstOriginal, current.SeenClientReportedAtUtc);
		Assert.Equal(SyncSeenReason.Observed, current.SeenReason);
	}

	[Fact]
	public async Task FrozenSeen_UpdatesPrivateEvidenceOnly_AndNeverEmitsArchiveStatus()
	{
		MembershipTestContext context = SeenContext();
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);

		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		SyncMembershipEntity frozen = await StintAsync(db, accepted.Message.ChatId, group.Third.Account.Id, SyncMembershipState.Frozen);
		SyncUnreadStateEntity before = await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == frozen.Id);
		long bound = (await db.SyncMembershipMetadataSnapshots.AsNoTracking()
			.SingleAsync(s => s.MembershipId == frozen.Id)).CapturedAtChangeSequence;

		// Reading an archive is legitimate and privately recorded - that is what the archive is FOR - but
		// "Публичните отметки и unread в замразения чат остават непроменени".
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Statuses(db).AcceptSyncReceiptAsync(
			group.Third.Principal,
			Receipt(group.Third, frozen, accepted.Message.MessageId, ReceiptKind.Seen,
				observation: new SeenObservation(
					Services.Sessions.RfcTimestamp.Format(context.Clock.GetUtcNow().UtcDateTime), WasOffline: true, null, null)),
			receiptConnectionId: "conn-archive")).IsSuccess);

		Assert.NotNull((await DeviceStateAsync(db, accepted.Message.MessageId, group.Third))!.ObservedSeenAtUtc);
		Assert.Empty(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Third));

		SyncUnreadStateEntity after = await db.SyncUnreadStates.AsNoTracking().SingleAsync(u => u.MembershipId == frozen.Id);
		Assert.Equal(before.Count, after.Count);
		Assert.Equal(before.Version, after.Version);
		Assert.Equal(
			bound,
			(await db.SyncMembershipMetadataSnapshots.AsNoTracking()
				.SingleAsync(s => s.MembershipId == frozen.Id)).CapturedAtChangeSequence);

		// The private change sits above the archive's fixed bound, so not even the reporting copy is
		// addressed: the task is consumed as a no-op rather than failing.
		context.Hub.Sent.Clear();
		SyncOutboxEntity row = Assert.Single(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.DeviceState));
		Assert.Empty(await OutboxAsync(db, accepted.Message.MessageId, SyncChangeKind.RecipientState));
		Assert.Equal(0, (await context.Delivery(db).DeliverAsync(TaskFor(row))).DeviceSends);
		Assert.Empty(context.Hub.Sent);
	}

	[Fact]
	public async Task V1OnlySharedHistory_IsSeenWithoutUnread_AndKeepsFirstMarkAcrossRejoin()
	{
		MembershipTestContext context = SeenContext();
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		// A chat whose only message is a v1 one: the legacy half of the share has NOTHING to mark, so this
		// case also pins that the sequence-space half runs independently rather than behind it.
		Accepted accepted = await SendAsync(context, db, group.Founder, group.Chat.Id);
		Assert.Empty(await db.Messages.AsNoTracking().Where(m => m.ChatId == group.Chat.Id).ToListAsync());

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.LastTenDays, 0))).IsSuccess);

		SyncMembershipEntity firstStint = await StintAsync(db, accepted.Message.ChatId, group.Outsider.Account.Id, SyncMembershipState.Active);
		SyncMessageRecipientStateEntity first = Assert.Single(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Outsider));

		Assert.Equal(SyncSeenReason.HistoryShared, first.SeenReason);
		Assert.True(first.SeenAcceptedSequence > 0);
		Assert.Null(first.SeenClientReportedAtUtc);

		// Sharing is a RIGHTS decision, not evidence: no device of the added member has confirmed anything,
		// so there is no public Received and no device row at all until a real receipt arrives.
		Assert.Null(first.ReceivedAtUtc);
		Assert.Null(await DeviceStateAsync(db, accepted.Message.MessageId, group.Outsider));

		// "без unread и известия за ново входящо" - the new stint's counter starts at zero and this must
		// not move it in either direction.
		Assert.False(await db.SyncUnreadStates.AnyAsync(u => u.MembershipId == firstStint.Id && u.Count != 0));

		// The member's device then really does download and verify the message. THAT is what sets the
		// public Received - and it leaves the Seen fact it found exactly as it was.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.Equal(
			ReceiptDisposition.Applied,
			(await context.Statuses(db).AcceptSyncReceiptAsync(
				group.Outsider.Principal,
				Receipt(group.Outsider, firstStint, accepted.Message.MessageId, ReceiptKind.Received)))
				.Value!.Result.Disposition);

		SyncMessageRecipientStateEntity confirmed = Assert.Single(await RecipientStatesAsync(db, accepted.Message.MessageId, group.Outsider));
		Assert.NotNull(confirmed.ReceivedAtUtc);
		Assert.Equal(first.SeenAtUtc, confirmed.SeenAtUtc);
		Assert.Equal(first.SeenAcceptedSequence, confirmed.SeenAcceptedSequence);
		Assert.Equal(SyncSeenReason.HistoryShared, confirmed.SeenReason);

		// Removed and re-added over an overlapping period: the second stint gets its own row, and that row
		// carries the CANONICAL first mark rather than today's instant.
		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Outsider.LegacyUserId)).IsSuccess);

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.LastTenDays, 0))).IsSuccess);

		List<SyncMessageRecipientStateEntity> all = await RecipientStatesAsync(db, accepted.Message.MessageId, group.Outsider);
		Assert.Equal(2, all.Count);
		Assert.All(all, row =>
		{
			Assert.Equal(first.SeenAtUtc, row.SeenAtUtc);
			Assert.Equal(first.SeenAcceptedSequence, row.SeenAcceptedSequence);
			Assert.Equal(first.SeenReason, row.SeenReason);
		});

		// The new stint's own row is a Seen the rejoin COPIED, not a possession it inherited: Received is
		// per-stint evidence and the new stint has none of its own yet.
		Assert.Null(Assert.Single(all, row => row.MembershipId != firstStint.Id).ReceivedAtUtc);
	}

	[Fact]
	public void PublicFold_ChoosesFirstCommit_NotEarlierOfflineClock()
	{
		DateTime first = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

		// The accepted mark, and a row whose Seen instant is an hour EARLIER but which was committed later.
		// Ordering by instant would hand the public answer to the straggler.
		PublicRecipientState accepted = new(1, first, first, SyncSeenReason.Observed, 20);
		PublicRecipientState lateOlder = new(1, first, first.AddHours(-1), SyncSeenReason.Observed, 30);

		PublicRecipientState folded = PublicRecipientState.Fold([lateOlder, accepted]);
		Assert.Equal(first, folded.SeenAtUtc);
		Assert.Equal(20, folded.SeenAcceptedSequence);
		// Row order is not an input.
		Assert.Equal(folded, PublicRecipientState.Fold([accepted, lateOlder]));

		// Sequence zero is what the migration back-fills onto marks written before acceptance order
		// existed, and it means "older than anything accepted since", which is exactly what they are.
		PublicRecipientState historical = new(1, first, first.AddHours(-2), SyncSeenReason.OwnSend, 0);
		Assert.Equal(SyncSeenReason.OwnSend, PublicRecipientState.Fold([accepted, historical]).SeenReason);

		// Seen and Received are folded independently: a logical mark carries no Received, and the fold must
		// not invent one from the Seen instant it does carry.
		PublicRecipientState logical = new(1, null, first, SyncSeenReason.HistoryShared, 5);
		PublicRecipientState logicalOnly = PublicRecipientState.Fold([logical]);
		Assert.Equal(first, logicalOnly.SeenAtUtc);
		Assert.Null(logicalOnly.ReceivedAtUtc);
	}
}
