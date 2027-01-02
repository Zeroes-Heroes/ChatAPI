using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.Contacts.Service;
using Services.Membership.Service;
using Services.NotificationDispatch.Service;
using Services.Presence.Models;
using Services.Push;
using Services.Push.Interface;
using Services.Push.Models;
using Services.Push.Service;
using Services.Sessions.Service;
using Xunit;

namespace SessionTests;

/// <summary>
/// Presence decides a due push task per person: at least one online device suppresses it for every
/// device, offline sends, and an unreadable presence defers the task instead of dropping it.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class NotificationDispatchPresenceTests(DatabaseFixture fixture)
{
	private sealed class RecordingSender : IPushSender
	{
		public readonly List<string> Tokens = [];

		public Task<PushSendResult> SendAsync(OperatingSystemType platform, string token, PushMessage message, CancellationToken ct = default)
		{
			Tokens.Add(token);
			return Task.FromResult(PushSendResult.Sent);
		}
	}

	// PostgreSQL keeps microseconds, so the clock starts on one for stored instants to compare equal.
	private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch.AddMicroseconds((DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks / 10));
	private readonly FakePresenceService _presence = new();
	private readonly RecordingSender _sender = new();
	private readonly IOptions<PushOptions> _options = Options.Create(new PushOptions { DelaySeconds = 5, PresenceRetrySeconds = 10 });

	private PushDispatchService Dispatcher(AppDbContext db)
	{
		PersonalRelationDirectory relations = new(db);
		AccountContextBoundary boundary = new(db, new SessionConnectionRegistry());
		return new PushDispatchService(
			db, new ChatAccessAuthority(db, boundary, relations), boundary, _presence, Options.Create(new Services.Presence.PresenceOptions()),
			new ProfileVisibilityService(db, relations), _sender, new PushTaskStore(db, _options, _clock), _clock,
			NullLogger<PushDispatchService>.Instance);
	}

	private async Task<PushTaskClaim?> ClaimOwnAsync(long taskId)
	{
		await using AppDbContext db = fixture.CreateContext();
		PushTaskStore store = new(db, _options, _clock);
		string owner = $"test-{Guid.NewGuid():N}";
		while (true)
		{
			IReadOnlyList<PushTaskClaim> claims = await store.ClaimAsync(owner, 100);
			if (claims.FirstOrDefault(c => c.Id == taskId) is PushTaskClaim own)
			{
				return own;
			}

			if (claims.Count == 0)
			{
				return null;
			}
		}
	}

	private static async Task<string> RegisteredRecipientAsync(AppDbContext db, SyncAccountEntity account)
	{
		var (spki, _) = TestData.NewDeviceKey();
		SyncDeviceRegistrationEntity device = await TestData.CreateTrustedDeviceAsync(db, account, spki, "key-1");
		SyncLocalInstanceEntity instance = await TestData.CreateLocalInstanceAsync(db, device);
		await TestData.CreateSessionAsync(db, account, device, instance, $"refresh-{Guid.NewGuid():N}");

		string token = $"token-{Guid.NewGuid():N}";
		db.SyncPushRegistrations.Add(new SyncPushRegistrationEntity(device.Id, OperatingSystemType.ios, token, DateTime.UtcNow.AddMinutes(-1)));
		await db.SaveChangesAsync();
		return token;
	}

	[Theory]
	[InlineData(PresenceState.Online, false, SyncPushTaskStatus.Pending)]
	[InlineData(PresenceState.Offline, true, SyncPushTaskStatus.Completed)]
	[InlineData(PresenceState.Unavailable, false, SyncPushTaskStatus.Pending)]
	public async Task ADueFriendRequestPush_IsSentOnlyWhenTheRecipientIsOffline_AndWaitsWhenPresenceIsUnreadable(
		PresenceState state, bool sent, SyncPushTaskStatus status)
	{
		await using AppDbContext db = fixture.CreateContext();
		SyncAccountEntity requester = await TestData.CreateAccountAsync(db);
		SyncAccountEntity recipient = await TestData.CreateAccountAsync(db);
		string token = await RegisteredRecipientAsync(db, recipient);
		_presence.States[recipient.LegacyUserId] = state;

		db.Friendships.Add(new FriendshipEntity(requester.LegacyUserId, recipient.LegacyUserId));
		new NotificationDispatchService(db, _options, _clock).StageFriendRequest(recipient.LegacyUserId, requester.LegacyUserId);
		await db.SaveChangesAsync();
		SyncPushTaskEntity task = await db.SyncPushTasks.AsNoTracking()
			.SingleAsync(t => t.SubjectUserId == requester.LegacyUserId && t.Kind == SyncPushKind.FriendRequest);
		Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddSeconds(5), task.DueAtUtc);

		_clock.Advance(TimeSpan.FromSeconds(5));
		PushTaskClaim claim = (await ClaimOwnAsync(task.Id))!;
		await using (AppDbContext dispatchDb = fixture.CreateContext())
		{
			await Dispatcher(dispatchDb).DispatchAsync(claim);
		}

		Assert.Equal(sent ? [token] : [], _sender.Tokens);
		await using AppDbContext read = fixture.CreateContext();
		SyncPushTaskEntity after = await read.SyncPushTasks.AsNoTracking().Include(t => t.Recipients).SingleAsync(t => t.Id == task.Id);
		Assert.Equal(status, after.Status);
		SyncPushOutcome? expected = state switch
		{
			PresenceState.Offline => SyncPushOutcome.Sent,
			_ => null,
		};
		Assert.Equal(expected, Assert.Single(after.Recipients).Outcome);

		if (state is PresenceState.Unavailable or PresenceState.Online)
		{
			_presence.States[recipient.LegacyUserId] = PresenceState.Offline;
			_clock.Advance(TimeSpan.FromSeconds(10));
			await using AppDbContext retryDb = fixture.CreateContext();
			Assert.Equal(PushDispatchOutcome.Completed, await Dispatcher(retryDb).DispatchAsync((await ClaimOwnAsync(task.Id))!));
			Assert.Equal([token], _sender.Tokens);
		}
	}
}
