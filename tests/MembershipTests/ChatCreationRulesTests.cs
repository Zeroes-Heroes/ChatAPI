using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Services.Chat.Interface;
using Services.Chat.Models.CreateChat;
using Services.Extensions;
using Services.Hubs;
using Services.NotificationDispatch.Interface;
using Services.Utilities;
using Services.Utilities.Statics;
using Xunit;

namespace MembershipTests;

/// <summary>
/// <c>POST /chat/create-chat</c> as it is actually wired: the REAL <see cref="IChatService"/> resolved
/// from the REAL <see cref="ServiceCollectionExtension.AddServices"/> registrations (so the repositories,
/// the trust checker and the stage-07 membership writer are the production ones, sharing one
/// <see cref="AppDbContext"/> and one transaction), over a real PostgreSQL. Only the two edges a test
/// process cannot have are substituted: the live socket and, where the audience is asserted, the push task writer.
///
/// What these cases pin down is that the participant set is canonicalised ONCE: the contacts rule,
/// the duplicate/blocking guard and the chat kind that is then persisted forever must all be decided
/// over the same set, and everyone in it besides the creator must be the creator's accepted contact.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class ChatCreationRulesTests(DatabaseFixture fixture)
{
	[Fact]
	public async Task LongNames_AreRefusedOnCreationAndProjectedAtAUnicodeBoundaryForOldChats()
	{
		using Harness harness = CreateHarness();
		TestMember owner = await harness.Context.CreateMemberAsync(harness.Db);
		TestMember friend = await harness.Context.CreateMemberAsync(harness.Db);
		await MembershipTestContext.BefriendAsync(harness.Db, owner.LegacyUserId, friend.LegacyUserId);
		string prefix = new string('a', 199) + "🌿";
		CreateChatRequest request = new() { UserIds = [owner.LegacyUserId, friend.LegacyUserId], ChatName = prefix + "x" };
		Result result = await harness.Chats.CreateChat(request, owner.LegacyUserId, owner.Principal);
		Assert.Equal(400, result.StatusCode);
		Assert.Contains("200", result.Error);
		var legacy = await MembershipTestContext.CreateLegacyChatAsync(harness.Db, request.ChatName, owner.LegacyUserId, friend.LegacyUserId);
		await using var tx = await harness.Db.Database.BeginTransactionAsync();
		await harness.Context.Membership(harness.Db).EnsureProjectedAsync(legacy.Id);
		await tx.CommitAsync();
		Assert.Equal(prefix, (await harness.Db.SyncChats.FindAsync(legacy.Id.ToString()))!.Name);
		Assert.Equal(request.ChatName, (await harness.Db.Chats.FindAsync(legacy.Id))!.Name);
	}

	[Fact]
	public async Task CreateChat_RechecksFriendshipAfterAConcurrentRemoval()
	{
		using Harness harness = CreateHarness();
		var creator = await harness.Context.CreateMemberAsync(harness.Db);
		var friend = await harness.Context.CreateMemberAsync(harness.Db);
		await MembershipTestContext.BefriendAsync(harness.Db, creator.LegacyUserId, friend.LegacyUserId);
		await using var other = fixture.CreateContext();
		await using var tx = await other.Database.BeginTransactionAsync();
		await other.Database.ExecuteSqlInterpolatedAsync(
			$"""SELECT 1 FROM "SyncDeviceRegistrations" WHERE "Id" = {creator.Device.Id} FOR UPDATE""");
		CreateChatRequest request = new() { UserIds = [creator.LegacyUserId, friend.LegacyUserId], ChatName = "" };
		var creation = harness.Chats.CreateChat(request, creator.LegacyUserId, creator.Principal);
		await AccountLockOrderTests.WaitUntilBlockedByAsync(other);
		await other.Friendships.Where(f => f.SenderUserId == creator.LegacyUserId || f.TargetUserId == creator.LegacyUserId)
			.ExecuteUpdateAsync(u => u.SetProperty(f => f.Status, Database.Enums.FriendshipStatus.Rejected));
		await tx.CommitAsync();

		Assert.Equal(400, (await creation).StatusCode);
		Assert.False(await other.Chats.AnyAsync(c => c.Users.Any(u => u.Id == creator.LegacyUserId)));
	}

	[Fact]
	public async Task CreateChat_WithARepeatedParticipantId_IsStillHeldToTheTwoFriendsRule()
	{
		using Harness harness = CreateHarness();
		TestMember creator = await harness.Context.CreateMemberAsync(harness.Db);
		TestMember stranger = await harness.Context.CreateMemberAsync(harness.Db);

		// Repeating an id used to make this a "three participant" request, which skipped the friendship
		// check entirely - and then persisted a Direct chat for the two real people in it, permanently
		// unmanageable because a personal chat refuses every composition change.
		CreateChatRequest request = new()
		{
			UserIds = [creator.LegacyUserId, stranger.LegacyUserId, stranger.LegacyUserId],
			ChatName = "",
		};

		Result result = await harness.Chats.CreateChat(request, creator.LegacyUserId, creator.Principal);

		Assert.False(result.IsSuccess);
		Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
		Assert.Equal(0, await harness.Db.Chats.CountAsync(c => c.Users.Any(u => u.Id == creator.LegacyUserId)));
		Assert.Empty(harness.Context.Hub.Sent);
	}

	[Fact]
	public async Task CreateChat_BetweenTwoFriends_WithARepeatedId_IsOnePersonalChatOfTwo()
	{
		using Harness harness = CreateHarness();
		TestMember creator = await harness.Context.CreateMemberAsync(harness.Db);
		TestMember friend = await harness.Context.CreateMemberAsync(harness.Db);
		await MembershipTestContext.BefriendAsync(harness.Db, creator.LegacyUserId, friend.LegacyUserId);

		CreateChatRequest request = new()
		{
			UserIds = [creator.LegacyUserId, friend.LegacyUserId, friend.LegacyUserId],
			ChatName = "",
		};

		Result result = await harness.Chats.CreateChat(request, creator.LegacyUserId, creator.Principal);

		Assert.True(result.IsSuccess);
		ChatEntity chat = await harness.Db.Chats.AsNoTracking().Include(c => c.Users)
			.SingleAsync(c => c.Users.Any(u => u.Id == creator.LegacyUserId));
		Assert.Equal(2, chat.Users.Count);

		// One participant, listed twice, is one participant everywhere: the kind, the stints and the
		// push audience all follow the canonical set.
		SyncChatEntity projected = await harness.Db.SyncChats.AsNoTracking().SingleAsync(c => c.Id == chat.Id.ToString());
		Assert.Equal(SyncChatKind.Direct, projected.Kind);
		Assert.Equal(2, await harness.Db.SyncMemberships.CountAsync(m => m.ChatId == projected.Id));
		Assert.Equal(
			new[] { creator.LegacyUserId, friend.LegacyUserId }.Order().ToArray(),
			harness.Push.NewChats.Single().ParticipantIds.Order().ToArray());
	}

	[Fact]
	public async Task CreateChat_ForAGroupWithAStranger_IsRefusedExactlyAsWithAnIdNobodyHas_AndWritesNothing()
	{
		using Harness harness = CreateHarness();
		TestMember creator = await harness.Context.CreateMemberAsync(harness.Db);
		TestMember friend = await harness.Context.CreateMemberAsync(harness.Db);
		await MembershipTestContext.BefriendAsync(harness.Db, creator.LegacyUserId, friend.LegacyUserId);
		// The friend's contact is no contact of the creator.
		TestMember stranger = await harness.Context.CreateMemberAsync(harness.Db);
		await MembershipTestContext.BefriendAsync(harness.Db, friend.LegacyUserId, stranger.LegacyUserId);
		int unknown = await harness.Db.Users.MaxAsync(u => u.Id) + 1000;

		Task<Result> CreateWithAsync(int third) => harness.Chats.CreateChat(
			new CreateChatRequest { UserIds = [creator.LegacyUserId, friend.LegacyUserId, third], ChatName = "Trip" },
			creator.LegacyUserId, creator.Principal);

		Result forStranger = await CreateWithAsync(stranger.LegacyUserId);
		Result forUnknown = await CreateWithAsync(unknown);

		Assert.False(forStranger.IsSuccess);
		Assert.Equal(StatusCodes.Status400BadRequest, forStranger.StatusCode);
		Assert.Equal((forStranger.StatusCode, forStranger.Error), (forUnknown.StatusCode, forUnknown.Error));
		Assert.Equal(0, await harness.Db.Chats.CountAsync(c => c.Users.Any(u => u.Id == creator.LegacyUserId)));
		Assert.False(await harness.Db.SyncAccounts.AnyAsync(a => a.LegacyUserId == unknown));
		Assert.Empty(harness.Context.Hub.Sent);
	}

	[Fact]
	public async Task CreateChat_ForTwoContactsOfTheCreator_IsAGroup_WhereTheyMayBeStrangersToEachOther()
	{
		using Harness harness = CreateHarness();
		TestMember creator = await harness.Context.CreateMemberAsync(harness.Db);
		TestMember second = await harness.Context.CreateMemberAsync(harness.Db);
		TestMember third = await harness.Context.CreateMemberAsync(harness.Db);
		await MembershipTestContext.BefriendAsync(harness.Db, creator.LegacyUserId, second.LegacyUserId);
		await MembershipTestContext.BefriendAsync(harness.Db, third.LegacyUserId, creator.LegacyUserId);

		CreateChatRequest request = new()
		{
			UserIds = [creator.LegacyUserId, second.LegacyUserId, third.LegacyUserId],
			ChatName = "Trip",
		};

		Result result = await harness.Chats.CreateChat(request, creator.LegacyUserId, creator.Principal);

		Assert.True(result.IsSuccess);
		ChatEntity chat = await harness.Db.Chats.AsNoTracking().Include(c => c.Users)
			.SingleAsync(c => c.Users.Any(u => u.Id == creator.LegacyUserId));
		SyncChatEntity projected = await harness.Db.SyncChats.AsNoTracking().SingleAsync(c => c.Id == chat.Id.ToString());
		Assert.Equal(SyncChatKind.Group, projected.Kind);
		Assert.Equal(3, await harness.Db.SyncMemberships.CountAsync(m => m.ChatId == projected.Id));
	}

	[Fact]
	public async Task CreateChat_AwaitsTheChatCreatedBroadcast_BeforeItCompletes()
	{
		using Harness harness = CreateHarness();
		TestMember creator = await harness.Context.CreateMemberAsync(harness.Db);
		TestMember friend = await harness.Context.CreateMemberAsync(harness.Db);
		await MembershipTestContext.BefriendAsync(harness.Db, creator.LegacyUserId, friend.LegacyUserId);
		harness.Context.Hub.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		CreateChatRequest request = new() { UserIds = [creator.LegacyUserId, friend.LegacyUserId], ChatName = "" };
		Task<Result> creation = harness.Chats.CreateChat(request, creator.LegacyUserId, creator.Principal);

		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
		while (!harness.Context.Hub.Sent.ToArray().Any(e => e.Event == LiveEvents.ChatCreated))
		{
			Assert.False(creation.IsCompleted, "CreateChat completed without sending ChatCreated.");
			await Task.Delay(10, timeout.Token);
		}

		Assert.False(creation.IsCompleted);
		Assert.Single(harness.Push.NewChats);

		harness.Context.Hub.SendGate.SetResult();
		Result result = await creation;

		Assert.True(result.IsSuccess);
		Assert.Single(harness.Push.NewChats);
	}

	[Fact]
	public async Task CreateChat_CommitsItsPushTaskWithTheChat_SoACrashRightAfterTheCommitLosesNoPush()
	{
		using Harness harness = CreateHarness(realPush: true, new ThrowAfterCommitInterceptor());
		await using AppDbContext setup = fixture.CreateContext();
		TestMember creator = await harness.Context.CreateMemberAsync(setup);
		TestMember second = await harness.Context.CreateMemberAsync(setup);
		TestMember third = await harness.Context.CreateMemberAsync(setup);
		await MembershipTestContext.BefriendAsync(setup, creator.LegacyUserId, second.LegacyUserId);
		await MembershipTestContext.BefriendAsync(setup, creator.LegacyUserId, third.LegacyUserId);

		CreateChatRequest request = new() { UserIds = [creator.LegacyUserId, second.LegacyUserId, third.LegacyUserId], ChatName = "Trip" };
		await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Chats.CreateChat(request, creator.LegacyUserId, creator.Principal));

		await using AppDbContext read = fixture.CreateContext();
		ChatEntity chat = await read.Chats.AsNoTracking().SingleAsync(c => c.Users.Any(u => u.Id == creator.LegacyUserId));
		SyncPushTaskEntity task = await read.SyncPushTasks.AsNoTracking().Include(t => t.Recipients)
			.SingleAsync(t => t.Kind == SyncPushKind.NewChat && t.SubjectUserId == creator.LegacyUserId);
		Assert.Equal(chat.Id, task.LegacyChatId);
		Assert.Equal(
			new[] { second.LegacyUserId, third.LegacyUserId }.Order().ToArray(),
			task.Recipients.Select(r => r.RecipientUserId).Order().ToArray());
	}

	private Harness CreateHarness(bool realPush = false, IInterceptor? interceptor = null)
	{
		MembershipTestContext context = new(fixture);
		RecordingDispatch push = new();

		ServiceCollection services = new();
		services.AddLogging();
		// Stage 12 gave AddServices the configuration it needs for the SignalR Redis backplane; an empty
		// one means "no backplane, no broker", which is exactly this in-process harness.
		services.AddServices(new ConfigurationBuilder().Build());
		// ChatService, ChatRepository, the membership writer and the trust checker must share ONE
		// context, because the chat insert, the membership projection and the trust lock are one
		// transaction - which is exactly what the production (scoped) registration gives them.
		services.AddScoped(_ => fixture.CreateContext(interceptor is null ? [] : [interceptor]));
		services.AddSingleton<TimeProvider>(context.Clock);
		services.AddSingleton<IHubContext<BaseHub>>(context.Hub);
		if (!realPush)
		{
			services.AddScoped<INotificationDispatch>(_ => push);
		}

		ServiceProvider provider = services.BuildServiceProvider();
		IServiceScope scope = provider.CreateScope();

		return new Harness(
			provider,
			scope,
			scope.ServiceProvider.GetRequiredService<AppDbContext>(),
			scope.ServiceProvider.GetRequiredService<IChatService>(),
			context,
			push);
	}

	private sealed record Harness(
		ServiceProvider Provider,
		IServiceScope Scope,
		AppDbContext Db,
		IChatService Chats,
		MembershipTestContext Context,
		RecordingDispatch Push) : IDisposable
	{
		public void Dispose()
		{
			Scope.Dispose();
			Provider.Dispose();
		}
	}

	/// <summary>Records the new-chat push audience it is given, which is asserted, instead of writing a task.</summary>
	internal sealed class RecordingDispatch : INotificationDispatch
	{
		public List<NewChatPush> NewChats { get; } = [];

		public void StageNewChat(int[] chatParticipantIds, int chatCreatorId, int chatId) =>
			NewChats.Add(new NewChatPush(chatParticipantIds, chatCreatorId, chatId));

		public void StageNewSyncMessage(int legacyChatId, string messageId, int senderUserId) { }

		public void StageNewLegacyMessage(int legacyChatId, int messageId, int senderUserId) { }

		public void StageFriendRequest(int receiverUserId, int requestSenderId) { }

		public void StageFriendAccepted(int notificationRecipientId, int requestSenderId) { }

		public void StageFriendRejected(int notificationRecipientId, int requestSenderId) { }

		public void StageBlocked(int notificationRecipientId, int blockerUserId) { }
	}

	internal sealed record NewChatPush(int[] ParticipantIds, int CreatorId, int ChatId);
}
