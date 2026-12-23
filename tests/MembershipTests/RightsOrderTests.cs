using System.Data.Common;
using System.Text.Json;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Services.Crypto;
using Services.Delivery;
using Services.Delivery.Models;
using Services.Membership.Models;
using Services.Messaging.Models;
using Services.Sync.Contracts;
using Services.Sync.Models;
using Services.Utilities;
using Xunit;
using static MembershipTests.SyncHistoryApiTests;

namespace MembershipTests;

/// <summary>
/// The order of a v1 message against a removal, an addition and a rejoin is the order the chat lock gave
/// them, whatever the clocks that stamped them say. A second <see cref="MembershipTestContext"/> with its
/// own clock stands in for a replica whose clock is off.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class RightsOrderTests(DatabaseFixture fixture)
{
	private static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	private MembershipTestContext ReplicaOf(MembershipTestContext context, TimeSpan offset) =>
		new(fixture, context.Clock.GetUtcNow() + offset);

	private static async Task<SyncMembershipEntity> StintAsync(AppDbContext db, int legacyChatId, TestMember member, SyncMembershipState state)
	{
		string chatId = legacyChatId.ToString();
		return await db.SyncMemberships.AsNoTracking()
			.SingleAsync(m => m.ChatId == chatId && m.AccountId == member.Account.Id && m.State == state);
	}

	/// <summary>Delivers one accepted message live and returns each addressed device's copy of the message.</summary>
	private static async Task<Dictionary<string, LiveEvent>> DeliverAsync(MembershipTestContext context, Accepted sent)
	{
		await using AppDbContext db = context.CreateContext();
		SyncOutboxEntity row = await db.SyncOutbox.AsNoTracking()
			.SingleAsync(o => o.MessageId == sent.Message.MessageId && o.ChangeKind == SyncChangeKind.Message);

		context.Hub.Sent.Clear();
		DeliveryOutcome outcome = await context.Delivery(db).DeliverAsync(new DeliveryTask(
			SyncProtocol.Version, row.Id, sent.Message.ChatId, sent.Message.MessageId, sent.Message.ChangeSequence,
			DeliveryEventId.ForChatChange(sent.Message.ChatId, long.Parse(sent.Message.ChangeSequence))));
		Assert.False(outcome.IsUnprocessable);

		return context.Hub.Sent
			.Select(s => (Device: s.Audience.Single(), Event: JsonSerializer.Deserialize<LiveEvent>(Assert.IsType<string>(s.Payload), SyncJson)!))
			.Where(s => s.Event.Change.Kind == ChangeKind.Message)
			.ToDictionary(s => s.Device, s => s.Event);
	}

	private static string DeviceOf(TestMember member) => $"sync-device:{member.Device.Id}";

	private static async Task<IReadOnlyList<string>> RecipientSetAsync(
		MembershipTestContext context, AppDbContext db, TestMember author, Accepted sent)
	{
		SyncMembershipEntity stint = await StintAsync(db, int.Parse(sent.Message.ChatId), author, SyncMembershipState.Active);
		SyncResult<MessageRecipientSet> set = await context.SyncRecipientSets(db).ReadAsync(author.Principal,
			new RecipientSetQuery(SyncProtocol.Version,
				new MembershipScope(stint.ChatId, stint.Id, stint.RightsVersion.ToString()), sent.Message.MessageId));
		Assert.Null(set.Failure);
		return set.Value!.RecipientAccountContextIds;
	}

	private static long SequenceOf(Accepted sent) => long.Parse(sent.Message.MessageSequence);

	private static async Task<bool> IsGrantedAsync(AppDbContext db, SyncMembershipEntity stint, long sequence) =>
		await db.SyncMembershipHistoryGrants.AsNoTracking().AnyAsync(g => g.MembershipId == stint.Id
			&& g.FromMessageSequence <= sequence && (g.ThroughMessageSequence == null || g.ThroughMessageSequence >= sequence));

	[Theory]
	[InlineData(0)]
	[InlineData(-60)]
	public async Task AMessageAcceptedAfterARemoval_NeverReachesTheRemovedMember_WhenItsTimeIsNotLater(int acceptingClockOffsetSeconds)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
		MembershipTestContext accepting = ReplicaOf(context, TimeSpan.FromSeconds(acceptingClockOffsetSeconds));

		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);
		Accepted sent = await SendAsync(accepting, db, group.Founder, group.Chat.Id, "after the removal");

		SyncMembershipEntity removed = await StintAsync(db, group.Chat.Id, group.Third, SyncMembershipState.Frozen);
		DateTime createdAt = await db.SyncMessages.Where(m => m.Id == sent.Message.MessageId).Select(m => m.CreatedAtUtc).SingleAsync();
		Assert.True(createdAt <= removed.EndedAtUtc);

		Dictionary<string, LiveEvent> live = await DeliverAsync(context, sent);
		Assert.Contains(DeviceOf(group.Second), live.Keys);
		Assert.DoesNotContain(DeviceOf(group.Third), live.Keys);
		Assert.Equal([group.Second.Account.Id], await RecipientSetAsync(context, db, group.Founder, sent));
	}

	[Fact]
	public async Task AMessageAcceptedBeforeARemoval_StaysInTheRemovedMembersArchive_WhenItsTimeIsLater()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted sent = await SendAsync(
			ReplicaOf(context, TimeSpan.FromMinutes(1)), db, group.Founder, group.Chat.Id, "before the removal");
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId)).IsSuccess);

		SyncMembershipEntity archive = await StintAsync(db, group.Chat.Id, group.Third, SyncMembershipState.Frozen);
		Dictionary<string, LiveEvent> live = await DeliverAsync(context, sent);
		Assert.Contains(DeviceOf(group.Third), live.Keys);
		Assert.Equal(archive.Id, live[DeviceOf(group.Third)].Change.Message!.Scope.MembershipId);
		Assert.Contains(group.Third.Account.Id, await RecipientSetAsync(context, db, group.Founder, sent));
	}

	[Fact]
	public async Task AMessageAcceptedAfterAnAddition_ReachesTheNewMember_AndIsUnread_WhenItsTimeIsEarlier()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Outsider.LegacyUserId])).IsSuccess);
		Accepted sent = await SendAsync(
			ReplicaOf(context, TimeSpan.FromMinutes(-1)), db, group.Founder, group.Chat.Id, "after the addition");

		Assert.Contains(DeviceOf(group.Outsider), (await DeliverAsync(context, sent)).Keys);

		SyncMembershipEntity stint = await StintAsync(db, group.Chat.Id, group.Outsider, SyncMembershipState.Active);
		Assert.Equal(1, await db.SyncUnreadStates.Where(u => u.MembershipId == stint.Id).Select(u => u.Count).SingleAsync());
	}

	[Theory]
	[InlineData(-60)]
	[InlineData(60)]
	public async Task AMessageAcceptedWhileAMemberWasAway_StaysOutsideItsRejoin_AndOutsideWhatItShares(int acceptingClockOffsetSeconds)
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		Accepted before = await SendAsync(context, db, group.Founder, group.Chat.Id, "before");
		context.Clock.Advance(TimeSpan.FromMinutes(5));
		Assert.True((await context.Membership(db).RemoveMemberAsync(
			group.Founder.Principal, group.Chat.Id, group.Second.LegacyUserId)).IsSuccess);

		Accepted away = await SendAsync(
			ReplicaOf(context, TimeSpan.FromSeconds(acceptingClockOffsetSeconds)), db, group.Founder, group.Chat.Id, "while away");

		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Founder.Principal, group.Chat.Id, [group.Second.LegacyUserId])).IsSuccess);
		context.Clock.Advance(TimeSpan.FromMinutes(5));
		Accepted back = await SendAsync(context, db, group.Founder, group.Chat.Id, "after the rejoin");

		SyncMembershipEntity rejoined = await StintAsync(db, group.Chat.Id, group.Second, SyncMembershipState.Active);
		Assert.DoesNotContain(DeviceOf(group.Second), (await DeliverAsync(context, away)).Keys);
		Dictionary<string, LiveEvent> live = await DeliverAsync(context, back);
		Assert.Equal(rejoined.Id, live[DeviceOf(group.Second)].Change.Message!.Scope.MembershipId);
		Assert.Equal(1, await db.SyncUnreadStates.Where(u => u.MembershipId == rejoined.Id).Select(u => u.Count).SingleAsync());

		await MembershipTestContext.BefriendAsync(db, group.Second.LegacyUserId, group.Outsider.LegacyUserId);
		context.Clock.Advance(TimeSpan.FromMinutes(5));
		Assert.True((await context.Membership(db).AddMembersAsync(
			group.Second.Principal, group.Chat.Id, [group.Outsider.LegacyUserId],
			new SharedHistorySelection(SyncSharedHistoryPeriod.Last24Hours, 0))).IsSuccess);

		SyncMembershipEntity added = await StintAsync(db, group.Chat.Id, group.Outsider, SyncMembershipState.Active);
		Assert.True(await IsGrantedAsync(db, added, SequenceOf(before)));
		Assert.False(await IsGrantedAsync(db, added, SequenceOf(away)));
		Assert.True(await IsGrantedAsync(db, added, SequenceOf(back)));
		Assert.Equal(
			new[] { before.Message.MessageId, back.Message.MessageId }.Order(StringComparer.Ordinal),
			(await db.SyncMessageRecipientStates.AsNoTracking()
				.Where(s => s.MembershipId == added.Id && s.SeenReason == SyncSeenReason.HistoryShared)
				.Select(s => s.MessageId).ToListAsync()).Order(StringComparer.Ordinal));
	}

	[Fact]
	public async Task SendsRacingARemoval_ReachTheRemovedMember_ExactlyUpToThePositionItWasRemovedAt()
	{
		for (int round = 0; round < 5; round++)
		{
			MembershipTestContext context = new(fixture);
			await using AppDbContext db = context.CreateContext();
			SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);
			List<Accepted> sent = [await SendAsync(context, db, group.Founder, group.Chat.Id, "before the race")];

			TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
			int removeAfter = round + 1;

			async Task SendManyAsync()
			{
				await using AppDbContext sending = context.CreateContext();
				try
				{
					for (int i = 1; i <= 8; i++)
					{
						if (i == removeAfter)
						{
							started.SetResult();
						}

						sent.Add(await SendAsync(context, sending, group.Founder, group.Chat.Id, $"racing {i}"));
					}
				}
				finally
				{
					started.TrySetResult();
				}
			}

			async Task RemoveAsync()
			{
				await using AppDbContext removing = context.CreateContext();
				await started.Task;
				// Not the sender: two mutations of one device wait for each other before they reach the chat.
				Result<ChatMembershipChange> removed = await context.Membership(removing).RemoveMemberAsync(
					group.Second.Principal, group.Chat.Id, group.Third.LegacyUserId);
				Assert.True(removed.IsSuccess);
			}

			await Task.WhenAll(SendManyAsync(), RemoveAsync());
			sent.Add(await SendAsync(context, db, group.Founder, group.Chat.Id, "after the race"));

			SyncMembershipEntity frozen = await StintAsync(db, group.Chat.Id, group.Third, SyncMembershipState.Frozen);
			long through = (await db.SyncMembershipHistoryGrants.AsNoTracking().SingleAsync(g => g.MembershipId == frozen.Id))
				.ThroughMessageSequence!.Value;
			Assert.InRange(through, 1, sent.Count - 1);

			foreach (Accepted message in sent)
			{
				bool permitted = SequenceOf(message) <= through;
				Assert.Equal(permitted, (await DeliverAsync(context, message)).ContainsKey(DeviceOf(group.Third)));
				Assert.Equal(permitted, (await RecipientSetAsync(context, db, group.Founder, message)).Contains(group.Third.Account.Id));
			}
		}
	}

	[Fact]
	public async Task AcceptanceAndRemoval_TakeTheirTime_OnlyOnceTheChatIsTheirs()
	{
		MembershipTestContext context = new(fixture);
		await using AppDbContext db = context.CreateContext();
		SharedHistoryTests.Group group = await SharedHistoryTests.Group.CreateAsync(context, db);

		SendMessageRequest request = await PrepareAsync(context, db, group.Founder, group.Chat.Id);
		Result<AcceptanceOutcome> accepted = await WhileTheChatIsHeldAsync(
			context, group.Chat.Id, waiting => context.Acceptance(waiting).AcceptAsync(group.Founder.Principal, request));
		string messageId = Assert.IsType<AcceptedOperation>(accepted.Data.Result).Result.MessageId;
		DateTime released = context.Clock.GetUtcNow().UtcDateTime;
		DateTime createdAt = await db.SyncMessages.Where(m => m.Id == messageId).Select(m => m.CreatedAtUtc).SingleAsync();
		Assert.Equal(released, createdAt, TimeSpan.FromSeconds(1));

		Result<ChatMembershipChange> removed = await WhileTheChatIsHeldAsync(
			context, group.Chat.Id, waiting => context.Membership(waiting).RemoveMemberAsync(
				group.Founder.Principal, group.Chat.Id, group.Third.LegacyUserId));
		Assert.True(removed.IsSuccess);
		released = context.Clock.GetUtcNow().UtcDateTime;
		SyncMembershipEntity frozen = await StintAsync(db, group.Chat.Id, group.Third, SyncMembershipState.Frozen);
		Assert.Equal(released, frozen.EndedAtUtc!.Value, TimeSpan.FromSeconds(1));
	}

	/// <summary>Everything a send needs up to the acceptance itself, so that the acceptance is what waits.</summary>
	private static async Task<SendMessageRequest> PrepareAsync(
		MembershipTestContext context, AppDbContext db, TestMember author, int legacyChatId)
	{
		using TestAuthorKey key = new();
		string chatId = legacyChatId.ToString();
		AuthorKeyReference reference = new(author.Account.Id, chatId, $"authkey-{Guid.NewGuid():N}", "1");
		Assert.True((await context.AuthorKeys(db).RegisterAsync(author.Principal, reference, key.Spki)).IsSuccess);

		MessageBinding binding = new(
			SyncProtocol.Version,
			new OperationIdentity(new DeviceContext(author.Account.Id, author.Device.Id, author.Instance.Id), $"op-{Guid.NewGuid():N}"),
			chatId, reference, OperationKind.SendText);
		(string signedPackage, byte[] messageKey) = key.Build(binding, "waited");

		SyncMembershipEntity stint = await StintAsync(db, legacyChatId, author, SyncMembershipState.Active);
		return new SendMessageRequest(
			SyncProtocol.Version, new MembershipScope(chatId, stint.Id, stint.RightsVersion.ToString()),
			signedPackage, Base64Url.Encode(messageKey));
	}

	/// <summary>Runs the action while another transaction holds the chat, and moves the clock a minute on before letting it go.</summary>
	private static async Task<T> WhileTheChatIsHeldAsync<T>(
		MembershipTestContext context, int legacyChatId, Func<AppDbContext, Task<T>> action)
	{
		string chatId = legacyChatId.ToString();
		await using AppDbContext holder = context.CreateContext();
		await using AppDbContext waiting = context.CreateContext();
		await using AppDbContext observer = context.CreateContext();

		await using IDbContextTransaction held = await holder.Database.BeginTransactionAsync();
		await holder.SyncChatSequenceCounters
			.FromSqlInterpolated($"""SELECT * FROM "SyncChatSequenceCounters" WHERE "ChatId" = {chatId} FOR UPDATE""")
			.AsNoTracking().ToListAsync();

		int pid = await BackendPidAsync(waiting);
		Task<T> pending = action(waiting);
		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
		while (!await IsWaitingOnALockAsync(observer, pid))
		{
			Assert.False(pending.IsCompleted, "The action did not wait for the chat.");
			await Task.Delay(10, timeout.Token);
		}

		context.Clock.Advance(TimeSpan.FromMinutes(1));
		await held.CommitAsync();
		return await pending;
	}

	private static async Task<int> BackendPidAsync(AppDbContext db)
	{
		await db.Database.OpenConnectionAsync();
		await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
		command.CommandText = "SELECT pg_backend_pid()";
		return Convert.ToInt32(await command.ExecuteScalarAsync());
	}

	private static async Task<bool> IsWaitingOnALockAsync(AppDbContext observer, int pid)
	{
		await observer.Database.OpenConnectionAsync();
		await using DbCommand command = observer.Database.GetDbConnection().CreateCommand();
		command.CommandText = $"SELECT wait_event_type FROM pg_stat_activity WHERE pid = {pid}";
		return await command.ExecuteScalarAsync() as string == "Lock";
	}
}
