using MessagePack;
using Services.Hubs.Resolvers;
using Database.Context;
using Database.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Services.Sync.Contracts;
using Services.Presence.Interface;
using Services.Presence.Models;
using Services.Sessions.Models;
using Xunit;

namespace MembershipTests;

/// <summary>What the legacy hub methods still do for a client that calls them, over a real connection.</summary>
[Collection(DatabaseCollection.Name)]
public class LegacyHubTests(DatabaseFixture fixture)
{
	[Fact]
	public void NullableDateTime_UsesTheLegacyDateStringAndPreservesNull()
	{
		var options = MessagePackSerializerOptions.Standard.WithResolver(CustomResolver.Instance);
		DateTime? instant = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
		byte[] encoded = MessagePackSerializer.Serialize(instant, options);
		Assert.Equal(MessagePackSerializer.Serialize(instant.Value, options), encoded);
		Assert.Equal(instant, MessagePackSerializer.Deserialize<DateTime?>(encoded, options));
		Assert.Null(MessagePackSerializer.Deserialize<DateTime?>(MessagePackSerializer.Serialize<DateTime?>(null, options), options));
	}

	[Fact]
	public void NullableDateTime_ReadsLegacyGmtStringAsUtc()
	{
		var options = MessagePackSerializerOptions.Standard.WithResolver(CustomResolver.Instance);
		byte[] encoded = MessagePackSerializer.Serialize("Thu, 01 Jan 2026 12:00:00 GMT");
		DateTime? instant = MessagePackSerializer.Deserialize<DateTime?>(encoded, options);
		Assert.Equal(DateTimeKind.Utc, instant?.Kind);
		Assert.Equal(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), instant);
	}

	[Fact]
	public async Task SendMessage_IsRefusedWithAnError_AndStoresNoPlaintext()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		string plaintext = $"plaintext {Guid.NewGuid():N}";
		await using WebApplication app = await TestReplica.StartAsync(fixture, context.Clock, group.Founder.Principal);

		string? error = await TestReplica.InvokeAsync(app, "send-message", new { ChatId = group.Chat.Id, Content = plaintext, TempId = 1 });

		Assert.Equal(0, await db.Messages.CountAsync(m => m.Content == plaintext));
		Assert.NotNull(error);
		Assert.Equal(0, await db.SyncPushTasks.CountAsync(t => t.LegacyMessageId != null && t.LegacyChatId == group.Chat.Id));
	}

	[Fact]
	public async Task ChatEntered_RegistersPresence_AndMarksNothingSeen()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		MessageEntity first = await RecipientStatusTests.SendThroughTheChatAsync(context, db, group, group.Founder, "one");
		MessageEntity second = await RecipientStatusTests.SendThroughTheChatAsync(context, db, group, group.Founder, "two");
		ChatEnteredPresence presence = new();
		await using WebApplication app = await TestReplica.StartAsync(fixture, context.Clock, group.Second.Principal, presence);

		Assert.Null(await TestReplica.InvokeAsync(app, "chat-entered", new { ChatId = group.Chat.Id }));

		Assert.Empty(await SeenAsync());
		Assert.Equal(2, await RecipientStatusTests.UnreadOfAsync(context, db, group, group.Second));
		Assert.Equal([(group.Second.LegacyUserId, group.Chat.Id)], presence.Entered);

		// The device's own observation of one message is what marks it, and only it.
		Assert.Null(await TestReplica.InvokeAsync(app, "message-receipt", new
		{
			ChatId = group.Chat.Id,
			Receipts = new[] { new { MessageId = second.Id, Kind = (int)ReceiptKind.Seen, WasOffline = false } },
		}));
		Assert.Equal(second.Id, Assert.Single(await SeenAsync()));
		Assert.Equal(1, await RecipientStatusTests.UnreadOfAsync(context, db, group, group.Second));

		Task<int[]> SeenAsync() => db.SyncLegacyMessageRecipientStates.AsNoTracking()
			.Where(s => s.AccountId == group.Second.Account.Id && s.SeenAtUtc != null
				&& (s.LegacyMessageId == first.Id || s.LegacyMessageId == second.Id))
			.Select(s => s.LegacyMessageId)
			.ToArrayAsync();
	}

	private sealed class ChatEnteredPresence : IPresenceService
	{
		private readonly FakePushPresence _inner = new();

		public List<(int UserId, int ChatId)> Entered { get; } = [];

		public event Action? StoreReconnected { add { } remove { } }

		public Task ConnectionOpenedAsync(LiveSessionConnection connection) => Task.CompletedTask;

		public Task ConnectionClosedAsync(int userId, string deviceRegistrationId, string connectionId) => Task.CompletedTask;

		public Task RenewAsync(IReadOnlyCollection<LiveSessionConnection> connections) => Task.CompletedTask;

		public Task ChatEnteredAsync(int userId, string deviceRegistrationId, string connectionId, int chatId)
		{
			Entered.Add((userId, chatId));
			return Task.CompletedTask;
		}

		public Task ChatExitedAsync(int userId, string deviceRegistrationId, string connectionId, int chatId) => Task.CompletedTask;

		public Task<IReadOnlyDictionary<int, PresenceState>> GetRecipientPresenceAsync(IReadOnlyCollection<int> userIds, int? skipUserId = null) =>
			_inner.GetRecipientPresenceAsync(userIds, skipUserId);

		public Task<PresenceState> GetChatPresenceAsync(int userId, int chatId) => _inner.GetChatPresenceAsync(userId, chatId);
	}
}
