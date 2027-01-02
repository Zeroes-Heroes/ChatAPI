using System.Security.Claims;
using System.Text.Json;
using Database.Context;
using Database.Entities;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Services.Extensions;
using Services.Hubs;
using Services.Hubs.Models;
using Services.Keys.Interface;
using Services.Membership.Models;
using Services.Sync.Contracts;
using Xunit;

namespace MembershipTests;

/// <summary>
/// The hub's <c>message-status-update-received</c> and <c>sync-cancel-operation</c>, called on the real
/// <see cref="BaseHub"/> over the production registrations and a real PostgreSQL.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class HubStatusConfirmationTests(DatabaseFixture fixture)
{
	[Fact]
	public async Task AuthorKeyRegistration_DistinguishesUnavailableRightsFromInvalidBindings()
	{
		MembershipTestContext context = new(fixture);
		await using var db = context.CreateContext();
		var group = await SharedHistoryTests.Group.CreateAsync(context, db);
		using TestAuthorKey key = new();
		var json = SyncProtocol.CreateJsonOptions();
		string id = group.Chat.Id.ToString();
		AuthorKeyReference reference = new(group.Founder.Account.Id, id, "key", "1");
		async Task<SyncErrorCode> Refusal(AuthorKeyReference requested)
		{
			string? answer = null;
			var payload = new AuthorKeyRegistrationRequest(SyncProtocol.Version, requested, Services.Crypto.Base64Url.Encode(key.Spki));
			await OnHubAsync(context, group.Founder, async hub => answer = await hub.RegisterAuthorKey(JsonSerializer.Serialize(payload, json)));
			return JsonSerializer.Deserialize<SyncFailure>(answer!, json)!.Code;
		}

		Assert.Equal(SyncErrorCode.InvalidRequest, await Refusal(reference with { ChatId = "00" + id }));
		Assert.Equal(SyncErrorCode.RightsChanged, await Refusal(reference with { ChatId = int.MaxValue.ToString() }));
		Assert.True((await context.Membership(db).LeaveAsync(group.Founder.Principal, group.Chat.Id)).IsSuccess);
		Assert.Equal(SyncErrorCode.RightsChanged, await Refusal(reference));
		Assert.False(await db.SyncAuthorKeys.AnyAsync(k => k.AccountId == group.Founder.Account.Id));
	}

	[Fact]
	public async Task Receipt_PublishesStatusOnlyToActiveAuthors()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		MessageEntity active = await MembershipTestContext.SendLegacyAsync(db, group.Chat, group.Founder.LegacyUserId, "a", now);
		MessageEntity removed = await MembershipTestContext.SendLegacyAsync(db, group.Chat, group.Second.LegacyUserId, "b", now);
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		await OnHubAsync(context, group.Third, async hub =>
		{
			hub.Clients = (IHubCallerClients)context.Hub.Clients;
			await hub.ReportMessageReceipts(new MessageReceiptBatch
			{
				ChatId = group.Chat.Id,
				Receipts =
				[
					new() { MessageId = active.Id, Kind = (int)ReceiptKind.Received },
					new() { MessageId = removed.Id, Kind = (int)ReceiptKind.Received },
				],
			});
		});

		Assert.True(await db.MessagesStatus.AnyAsync(s => s.MessageId == removed.Id
			&& s.ReceiverId == group.Third.LegacyUserId && s.Status == MessageStatus.Received));
		SentEvent status = Assert.Single(context.Hub.Sent, e => e.Event == "message-status-update");
		Assert.Equal(group.Founder.LegacyUserId.ToString(), Assert.Single(status.Audience));
		Assert.Equal(active.Id, Assert.Single(Assert.IsType<MessageStatusUpdateEvent>(status.Payload).MessageIds));
	}

	[Fact]
	public async Task SharedHistory_PublishesSeenOnlyToActiveAuthors()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		MessageEntity active = await MembershipTestContext.SendLegacyAsync(db, group.Chat, group.Founder.LegacyUserId, "a", now);
		MessageEntity removed = await MembershipTestContext.SendLegacyAsync(db, group.Chat, group.Second.LegacyUserId, "b", now);
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		context.Clock.Advance(TimeSpan.FromHours(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.Last24Hours, 0))).IsSuccess);

		Assert.True(await db.MessagesStatus.AnyAsync(s => s.MessageId == removed.Id
			&& s.ReceiverId == group.Outsider.LegacyUserId && s.Status == MessageStatus.Seen));
		SentEvent status = Assert.Single(context.Hub.Sent, e => e.Event == "message-status-update");
		Assert.Equal(group.Founder.LegacyUserId.ToString(), Assert.Single(status.Audience));
		Assert.Equal(active.Id, Assert.Single(Assert.IsType<MessageStatusUpdateEvent>(status.Payload).MessageIds));
	}

	[Theory]
	[InlineData(MessageStatus.Received)]
	[InlineData(MessageStatus.Seen)]
	public async Task RejoinWithoutHistory_PublishesOnlyStatusesOfNewMessages(MessageStatus status)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		MessageEntity archived = await MembershipTestContext.SendLegacyAsync(
			db, group.Chat, group.Second.LegacyUserId, "before", context.Clock.GetUtcNow().UtcDateTime);
		context.Clock.Advance(TimeSpan.FromHours(1));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);
		context.Clock.Advance(TimeSpan.FromHours(1));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Second.LegacyUserId])).IsSuccess);
		MessageEntity current = await MembershipTestContext.SendLegacyAsync(
			db, group.Chat, group.Second.LegacyUserId, "after", context.Clock.GetUtcNow().UtcDateTime);

		context.Clock.Advance(TimeSpan.FromHours(1));
		if (status == MessageStatus.Received)
		{
			await OnHubAsync(context, group.Third, async hub =>
			{
				hub.Clients = (IHubCallerClients)context.Hub.Clients;
				await hub.ReportMessageReceipts(new MessageReceiptBatch
				{
					ChatId = group.Chat.Id,
					Receipts =
					[
						new() { MessageId = archived.Id, Kind = (int)ReceiptKind.Received },
						new() { MessageId = current.Id, Kind = (int)ReceiptKind.Received },
					],
				});
			});
		}
		else
		{
			Assert.True((await context.Membership(db).AddMembersAsync(
				group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
				new SharedHistorySelection(SyncSharedHistoryPeriod.Last24Hours, 0))).IsSuccess);
		}

		int recipient = status == MessageStatus.Received ? group.Third.LegacyUserId : group.Outsider.LegacyUserId;
		Assert.True(await db.MessagesStatus.AnyAsync(s => s.MessageId == archived.Id
			&& s.ReceiverId == recipient && s.Status == status));
		SentEvent sent = Assert.Single(context.Hub.Sent, e => e.Event == "message-status-update");
		Assert.Equal(group.Second.LegacyUserId.ToString(), Assert.Single(sent.Audience));
		Assert.Equal(current.Id, Assert.Single(Assert.IsType<MessageStatusUpdateEvent>(sent.Payload).MessageIds));
	}

	[Fact]
	public async Task OnlyTheAuthor_ConfirmsTheStatusUpdatesOfItsOwnMessages()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		MessageEntity byFounder = await MembershipTestContext.SendLegacyAsync(db, group.Chat, group.Founder.LegacyUserId, "a", now);
		MessageEntity bySecond = await MembershipTestContext.SendLegacyAsync(db, group.Chat, group.Second.LegacyUserId, "b", now);
		await MembershipTestContext.MarkLegacyStatusAsync(db, byFounder.Id, group.Third.LegacyUserId, MessageStatus.Seen, now);
		await MembershipTestContext.MarkLegacyStatusAsync(db, byFounder.Id, group.Third.LegacyUserId, MessageStatus.Received, now);
		await MembershipTestContext.MarkLegacyStatusAsync(db, bySecond.Id, group.Third.LegacyUserId, MessageStatus.Seen, now);

		// Not a participant at all, then a participant who wrote none of the messages.
		await ConfirmSeenAsync(context, group.Outsider, group.Chat.Id);
		await ConfirmSeenAsync(context, group.Third, group.Chat.Id);
		Assert.Empty(await ConfirmedAsync(context, group.Chat.Id));

		await ConfirmSeenAsync(context, group.Founder, group.Chat.Id);
		Assert.Equal([(byFounder.Id, MessageStatus.Seen)], await ConfirmedAsync(context, group.Chat.Id));
	}

	[Fact]
	public async Task ARemovedAuthor_ConfirmsNothingInTheChatAnyMore()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		DateTime now = context.Clock.GetUtcNow().UtcDateTime;
		MessageEntity message = await MembershipTestContext.SendLegacyAsync(db, group.Chat, group.Second.LegacyUserId, "a", now);
		await MembershipTestContext.MarkLegacyStatusAsync(db, message.Id, group.Third.LegacyUserId, MessageStatus.Seen, now);
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		await ConfirmSeenAsync(context, group.Second, group.Chat.Id);

		Assert.Empty(await ConfirmedAsync(context, group.Chat.Id));
	}

	private static async Task<(int MessageId, MessageStatus Status)[]> ConfirmedAsync(MembershipTestContext context, int legacyChatId)
	{
		await using AppDbContext read = context.CreateContext();
		var rows = await read.MessagesStatus.AsNoTracking()
			.Where(s => s.Message.ChatId == legacyChatId && s.StatusUpdateDeliveryConfirmed)
			.Select(s => new { s.MessageId, s.Status })
			.ToListAsync();
		return [.. rows.Select(r => (r.MessageId, r.Status))];
	}

	[Fact]
	public async Task CancelOperation_AnswersTheOperationResult_AndRefusesAMalformedRequest()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		TestMember caller = await context.CreateMemberAsync(db);
		JsonSerializerOptions json = SyncProtocol.CreateJsonOptions();
		OperationIdentity operation = new(new DeviceContext(caller.Account.Id, caller.Device.Id, caller.Instance.Id), "op-cancelled");

		string? answer = null;
		await OnHubAsync(context, caller, async hub =>
			answer = await hub.SyncCancelOperation(JsonSerializer.Serialize(new OperationQuery(SyncProtocol.Version, operation), json)));
		Assert.Equal(
			new RejectedOperation(operation, OperationErrorCode.OperationConflict),
			JsonSerializer.Deserialize<OperationResult>(answer!, json));

		await OnHubAsync(context, caller, async hub => answer = await hub.SyncCancelOperation("{}"));
		Assert.Equal(SyncErrorCode.InvalidRequest, JsonSerializer.Deserialize<SyncFailure>(answer!, json)!.Code);
	}

	private Task ConfirmSeenAsync(MembershipTestContext context, TestMember caller, int legacyChatId) =>
		OnHubAsync(context, caller, hub => hub.MessageStatusUpdateReceived(
			new MessageStatusUpdateConfirmation { ChatId = legacyChatId, Status = MessageStatus.Seen }));

	private async Task OnHubAsync(MembershipTestContext context, TestMember caller, Func<BaseHub, Task> call)
	{
		ServiceCollection services = new();
		services.AddLogging();
		services.AddServices(new ConfigurationBuilder().Build());
		services.AddScoped(_ => fixture.CreateContext());
		services.AddSingleton<TimeProvider>(context.Clock);
		services.AddSingleton<IHubContext<BaseHub>>(context.Hub);
		services.AddSingleton<IMasterSecretProvider>(new FixedMasterSecretProvider());
		await using ServiceProvider provider = services.BuildServiceProvider();

		using BaseHub hub = new(provider.GetRequiredService<IServiceScopeFactory>());
		hub.Context = new CallerContext(caller.Principal);
		await call(hub);
	}

	private sealed class CallerContext(ClaimsPrincipal user) : HubCallerContext
	{
		public override string ConnectionId { get; } = $"conn-{Guid.NewGuid():N}";
		public override string? UserIdentifier => user.FindFirstValue(ClaimTypes.NameIdentifier);
		public override ClaimsPrincipal? User => user;
		public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
		public override IFeatureCollection Features { get; } = new FeatureCollection();
		public override CancellationToken ConnectionAborted => CancellationToken.None;
		public override void Abort() => throw new Xunit.Sdk.XunitException("The connection of a trusted caller was aborted.");
	}
}
