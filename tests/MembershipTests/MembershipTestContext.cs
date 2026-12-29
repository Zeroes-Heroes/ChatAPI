using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Database.Context;
using Database.Entities;
using Database.Entities.Sync;
using Database.Enums;
using Database.Enums.Sync;
using Microsoft.AspNetCore.SignalR;
using Services.History.Interface;
using Services.History.Service;
using Services.Hubs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.Authorship.Interface;
using Services.Authorship.Service;
using Services.Contacts.Interface;
using Services.Contacts.Service;
using Services.Crypto.Service;
using Services.Delivery;
using Services.Delivery.Interface;
using Services.Delivery.Service;
using Services.Friendship.Interface;
using Services.Friendship.Service;
using Services.Health;
using Services.Health.Interface;
using Services.Health.Service;
using Services.Keys.Interface;
using Services.Keys.Service;
using Services.Membership.Interface;
using Services.Membership.Service;
using Services.Messaging.Interface;
using Services.Messaging.Service;
using Services.DeviceNotificationConfig.Interface;
using Services.DeviceNotificationConfig.Service;
using Services.NotificationDispatch.Interface;
using Services.NotificationDispatch.Service;
using Services.Presence.Interface;
using Services.Push;
using Services.Push.Interface;
using Services.Push.Service;
using Services.Repositories.Friendship.Repository;
using Services.Repositories.User.Repository;
using Services.Sessions;
using Services.Sessions.Service;
using Services.Statuses.Interface;
using Services.Statuses.Service;
using Services.Sync.Interface;
using Services.Sync.Service;

namespace MembershipTests;

/// <summary>
/// Composes the REAL stage-07 services (membership writer, access authority, block directory) over the
/// REAL stage-05 trust checker and account provisioner. Only the SignalR hub context is a recording
/// sink - a live socket is the one thing a test process genuinely cannot have, and what is published is
/// asserted from that recording rather than assumed.
/// </summary>
internal sealed class MembershipTestContext(DatabaseFixture fixture, DateTimeOffset? now = null)
{
	public FakeTimeProvider Clock { get; } = new(now ?? DateTimeOffset.UtcNow);

	public IMasterSecretProvider MasterSecrets { get; set; } = new FixedMasterSecretProvider();

	public RecordingHubContext Hub { get; } = new();

	public AppDbContext CreateContext() => fixture.CreateContext();

	/// <summary>Stage 09's personal-relation reader, over the same real tables the production wiring uses.</summary>
	public static IPersonalRelationDirectory Relations(AppDbContext db) => new PersonalRelationDirectory(db);

	/// <summary>Stage 09's one profile resolver.</summary>
	public static IProfileVisibility Profiles(AppDbContext db) => new ProfileVisibilityService(db, Relations(db));

	public IChatAccessAuthority Authority(AppDbContext db) =>
		new ChatAccessAuthority(db, new AccountContextBoundary(db, new Services.Sessions.Service.SessionConnectionRegistry()), Relations(db));

	public IChatMembershipService Membership(AppDbContext db) =>
		new ChatMembershipService(
			db,
			new SyncAccountProvisioningService(),
			new PersonalBlockDirectory(Relations(db)),
			new SessionTrustChecker(db, Clock),
			new AccountContextBoundary(db, new Services.Sessions.Service.SessionConnectionRegistry()),
			Authority(db),
			Statuses(db),
			Hub,
			Clock);

	/// <summary>Stage 08's history/archive reader, over the same real access check the production wiring uses.</summary>
	public IChatHistoryService History(AppDbContext db) =>
		new ChatHistoryService(db, Authority(db), new MessageAuthorshipAuthority(), Statuses(db), Clock);

	/// <summary>
	/// Stage 10's one owner of recipient/device statuses and unread, over the REAL access authority and
	/// the REAL trust checker - the same objects the hub resolves, so what these tests exercise is the
	/// production decision path, not a stand-in.
	/// </summary>
	public IMessageStatusService Statuses(AppDbContext db) =>
		new MessageStatusService(
			db, Authority(db), new SessionTrustChecker(db, Clock),
			new SeenTimestampSelector(db), Clock);

	/// <summary>Stage 09's relation writer, over the same real trust checker and push task writer every other mutation uses.</summary>
	public IPersonalRelationService PersonalRelations(AppDbContext db) =>
		new PersonalRelationService(
			db,
			Relations(db),
			Profiles(db),
			new SessionTrustChecker(db, Clock),
			Hub,
			PushQueue(db),
			Clock);

	/// <summary>The legacy friendship writer, over the same relation services and trust checker as <see cref="PersonalRelations"/>.</summary>
	public IFriendshipService Friendships(AppDbContext db) =>
		new FriendshipService(
			new UserRepository(db),
			new FriendshipRepository(db),
			Hub,
			PushQueue(db),
			db,
			new SessionTrustChecker(db, Clock),
			Relations(db),
			PersonalRelations(db),
			Profiles(db));

	/// <summary>Stage 11's author-key registry, over the REAL access authority, membership writer and trust checker.</summary>
	public IAuthorKeyRegistry AuthorKeys(AppDbContext db) =>
		new AuthorKeyRegistry(
			db, Authority(db), Membership(db),
			new AccountContextBoundary(db, new Services.Sessions.Service.SessionConnectionRegistry()),
			new SessionTrustChecker(db, Clock), Clock);

	/// <summary>
	/// Stage 11's acceptance, composed exactly as the production wiring composes it: the real JWS
	/// verifier, the real author-key registry, the real access authority and membership writer, the real
	/// key module and the real status service. The only substitution is the master secret, which in
	/// production is a read-only mounted file (<see cref="Services.Keys.Service.FileMasterSecretProvider"/>,
	/// covered by its own tests) and which a test process must not depend on the filesystem for.
	/// </summary>
	public IMessageAcceptanceService Acceptance(AppDbContext db) =>
		new MessageAcceptanceService(
			db,
			new MessagePackageVerifier(),
			AuthorKeys(db),
			Authority(db),
			Membership(db),
			new MessageKeyProvisioningService(new AesGcmMessageKeyProtector(MasterSecrets)),
			new ProtectedMessageKeyStore(),
			Statuses(db),
			new AccountContextBoundary(db, new Services.Sessions.Service.SessionConnectionRegistry()),
			new SessionTrustChecker(db, Clock),
			PushQueue(db),
			Clock);

	/// <summary>Push bounds with a small failure limit so exhausting it is observable.</summary>
	public static PushOptions PushConfiguration() => new()
	{
		DelaySeconds = 5,
		ClaimBatchSize = 100,
		LeaseSeconds = 60,
		PresenceRetrySeconds = 10,
		RetryBaseSeconds = 5,
		RetryMaxSeconds = 300,
		MaxAttempts = 3,
	};

	/// <summary>The real push task writer every event path uses, over this context's clock.</summary>
	public INotificationDispatch PushQueue(AppDbContext db) =>
		new NotificationDispatchService(db, Options.Create(PushConfiguration()), Clock);

	public IPushTaskStore PushTasks(AppDbContext db) =>
		new PushTaskStore(db, Options.Create(PushConfiguration()), Clock);

	/// <summary>The real dispatcher over the real rights, boundary and profile services; presence and the provider are the two fakes.</summary>
	public IPushDispatchService PushDispatch(AppDbContext db, IPresenceService presence, IPushSender sender) =>
		new PushDispatchService(
			db, Authority(db), new AccountContextBoundary(db, new Services.Sessions.Service.SessionConnectionRegistry()),
			presence, Options.Create(new Services.Presence.PresenceOptions()), Profiles(db), sender, PushTasks(db), Clock, NullLogger<PushDispatchService>.Instance);

	/// <summary>The real registration service behind <c>/notification</c>.</summary>
	public IDeviceNotificationConfig PushRegistrations(AppDbContext db) =>
		new DeviceNotificationConfigService(db, new SessionTrustChecker(db, Clock), Clock);

	/// <summary>Stage 12's bounds, with a small attempt limit so exhausting it is observable.</summary>
	public static DeliveryOptions DeliveryConfiguration() => new()
	{
		ConnectionUri = "amqp://test-only/",
		ClaimBatchSize = 100,
		LeaseSeconds = 60,
		RetryBaseSeconds = 2,
		RetryMaxSeconds = 300,
		MaxAttempts = 3,
	};

	/// <summary>Stage 12's outbox queue over the REAL table, with this context's controllable clock - which is what lets a lease expiry and a backoff be observed rather than waited for.</summary>
	public IOutboxStore Outbox(AppDbContext db, DeliveryOptions? config = null) =>
		new OutboxStore(db, Options.Create(config ?? DeliveryConfiguration()), Clock);

	/// <summary>
	/// Stage 12's live delivery, composed exactly as the production wiring composes it: the real access
	/// authority (rights and windows), the real author-key registry, the real key module and the real
	/// protected-key store. Only the SignalR hub context is the recording sink every other suite uses.
	/// </summary>
	public ILiveDeliveryService Delivery(AppDbContext db) =>
		new LiveDeliveryService(
			db,
			Authority(db),
			AuthorKeys(db),
			new MessageKeyProvisioningService(new AesGcmMessageKeyProtector(MasterSecrets)),
			new ProtectedMessageKeyStore(),
			// The same projection the HTTP pages answer from: a live status event and a catch-up page have
			// to describe the same row identically, including its EventId.
			Projection(db),
			new MessageAuthorshipAuthority(),
			Hub,
			Clock,
			NullLogger<LiveDeliveryService>.Instance);

	/// <summary>
	/// Stage 13's sync module, composed exactly as the production wiring composes it: the real cursor
	/// store, the real trust checker, the real access authority, the real author-key registry and the
	/// real key module. Nothing here is a stand-in - a page these tests read is the page the controller
	/// and the hub would answer.
	/// </summary>
	public static ISyncCursorStore Cursors(AppDbContext db) => new SyncCursorStore(db);

	public SyncProjection Projection(AppDbContext db) =>
		new(db,
			AuthorKeys(db),
			new MessageKeyProvisioningService(new AesGcmMessageKeyProtector(MasterSecrets)),
			new ProtectedMessageKeyStore(),
			new MasterSecretCheck(MasterSecrets, Clock, NullLogger<MasterSecretCheck>.Instance),
			Authority(db),
			new MessageAuthorshipAuthority(),
			NullLogger<SyncProjection>.Instance);

	public ISyncSessionService SyncSessions(AppDbContext db, IDependencyHealth? health = null, HealthOptions? healthOptions = null) =>
		new SyncSessionService(
			db, new SessionTrustChecker(db, Clock), Cursors(db), health ?? HealthyDependencies(), Options.Create(healthOptions ?? new HealthOptions()), Clock);

	public static DependencyHealth HealthyDependencies()
	{
		DependencyHealth health = new();
		health.Report(postgres: true, redis: true, broker: true);
		return health;
	}

	public ISyncPageService SyncPages(AppDbContext db) =>
		new SyncPageService(db, Authority(db), Cursors(db), Projection(db), Clock, NullLogger<SyncPageService>.Instance);

	public static ISyncProfileService SyncProfiles(AppDbContext db) => new SyncProfileService(db, Profiles(db));

	public ISyncRecipientSetService SyncRecipientSets(AppDbContext db) => new SyncRecipientSetService(db, Authority(db), Projection(db));

	public ISyncRetention SyncRetention(AppDbContext db) =>
		new SyncRetentionService(db, Clock, NullLogger<SyncRetentionService>.Instance);

	/// <summary>A legacy message, the only kind that exists today (SyncMessages start in stage 11).</summary>
	public static async Task<MessageEntity> SendLegacyAsync(AppDbContext db, ChatEntity chat, int senderLegacyUserId, string content, DateTime atUtc)
	{
		MessageEntity message = new(content, senderLegacyUserId, chat.Id, atUtc);
		db.Messages.Add(message);
		await db.SaveChangesAsync();
		return message;
	}

	/// <summary>A public status row exactly as the legacy hub writes it (the table is a log: one row per reached status).</summary>
	public static async Task MarkLegacyStatusAsync(AppDbContext db, int messageId, int receiverLegacyUserId, MessageStatus status, DateTime atUtc)
	{
		db.MessagesStatus.Add(new MessageStatusEntity(messageId, receiverLegacyUserId, status, atUtc));
		await db.SaveChangesAsync();
	}

	/// <summary>Unique by construction: the suite keeps every row it ever wrote, and a phone belongs to one user.</summary>
	public static string NewPhone() => $"+1555{new System.Numerics.BigInteger(Guid.NewGuid().ToByteArray(), isUnsigned: true)}";

	/// <summary>A legacy user plus its current account context and one trusted device/session, i.e. a caller that passes the real trust check.</summary>
	public async Task<TestMember> CreateMemberAsync(AppDbContext db)
	{
		UserEntity user = new($"Test {Guid.NewGuid():N}", NewPhone());
		db.Users.Add(user);
		await db.SaveChangesAsync();

		SyncAccountEntity account = new($"acct-{Guid.NewGuid():N}", user.Id, Clock.GetUtcNow().UtcDateTime);
		db.SyncAccounts.Add(account);
		db.SyncAccountCatalogCounters.Add(new SyncAccountCatalogCounterEntity(account.Id));
		await db.SaveChangesAsync();

		using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		SyncDeviceRegistrationEntity device = new(
			$"dev-{Guid.NewGuid():N}", account.Id, Clock.GetUtcNow().UtcDateTime, "k1",
			key.ExportSubjectPublicKeyInfo(), isFirstDevice: true, approvedByDeviceRegistrationId: null)
		{
			TrustState = DeviceTrustState.Trusted,
		};
		db.SyncDeviceRegistrations.Add(device);
		await db.SaveChangesAsync();

		SyncLocalInstanceEntity instance = new($"inst-{Guid.NewGuid():N}", device.Id, Clock.GetUtcNow().UtcDateTime);
		db.SyncLocalInstances.Add(instance);
		await db.SaveChangesAsync();

		SyncDeviceSessionEntity session = new(
			$"sess-{Guid.NewGuid():N}", account.Id, device.Id, instance.Id, Clock.GetUtcNow().UtcDateTime, device.TrustVersion,
			SHA256.HashData(Encoding.ASCII.GetBytes($"refresh-{Guid.NewGuid():N}")), Clock.GetUtcNow().UtcDateTime.AddDays(30));
		db.SyncDeviceSessions.Add(session);
		await db.SaveChangesAsync();

		return new TestMember(user.Id, account, device, instance, session, Principal(user.Id, account.Id, session.Id, device.Id, instance.Id, device.TrustVersion));
	}

	/// <summary>
	/// A SECOND authorized device of an existing account: its own registration, its own SQLite copy
	/// (LocalInstanceId) and its own session. Stage 08 needs it because restoring an archive is scoped to
	/// one local instance, not to the person - the public marks already say the person received it.
	/// </summary>
	public async Task<TestMember> AddDeviceAsync(AppDbContext db, TestMember owner)
	{
		using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		SyncDeviceRegistrationEntity device = new(
			$"dev-{Guid.NewGuid():N}", owner.Account.Id, Clock.GetUtcNow().UtcDateTime, "k1",
			key.ExportSubjectPublicKeyInfo(), isFirstDevice: false, approvedByDeviceRegistrationId: owner.Device.Id)
		{
			TrustState = DeviceTrustState.Trusted,
		};
		db.SyncDeviceRegistrations.Add(device);
		await db.SaveChangesAsync();

		SyncLocalInstanceEntity instance = new($"inst-{Guid.NewGuid():N}", device.Id, Clock.GetUtcNow().UtcDateTime);
		db.SyncLocalInstances.Add(instance);
		await db.SaveChangesAsync();

		SyncDeviceSessionEntity session = new(
			$"sess-{Guid.NewGuid():N}", owner.Account.Id, device.Id, instance.Id, Clock.GetUtcNow().UtcDateTime, device.TrustVersion,
			SHA256.HashData(Encoding.ASCII.GetBytes($"refresh-{Guid.NewGuid():N}")), Clock.GetUtcNow().UtcDateTime.AddDays(30));
		db.SyncDeviceSessions.Add(session);
		await db.SaveChangesAsync();

		return new TestMember(
			owner.LegacyUserId, owner.Account, device, instance, session,
			Principal(owner.LegacyUserId, owner.Account.Id, session.Id, device.Id, instance.Id, device.TrustVersion));
	}

	/// <summary>The claims an app-session token carries, exactly as <see cref="SessionTrustChecker"/> reads them.</summary>
	private ClaimsPrincipal Principal(int legacyUserId, string accountId, string sessionId, string deviceId, string localInstanceId, long trustVersion) =>
		new(new ClaimsIdentity(
		[
			new Claim(ClaimTypes.NameIdentifier, legacyUserId.ToString()),
			new Claim(SessionClaimTypes.TokenPurpose, SessionClaimTypes.AppPurpose),
			new Claim(SessionClaimTypes.AccountContextId, accountId),
			new Claim(SessionClaimTypes.SessionId, sessionId),
			new Claim(SessionClaimTypes.DeviceRegistrationId, deviceId),
			new Claim(SessionClaimTypes.LocalInstanceId, localInstanceId),
			new Claim(SessionClaimTypes.TrustVersion, trustVersion.ToString()),
			new Claim("exp", Clock.GetUtcNow().AddDays(365).ToUnixTimeSeconds().ToString()),
		], "test"));

	public static async Task<ChatEntity> CreateLegacyChatAsync(AppDbContext db, string? name, params int[] legacyUserIds)
	{
		List<UserEntity> users = [];
		foreach (int id in legacyUserIds)
		{
			users.Add(await db.Users.FirstAsync(u => u.Id == id));
		}

		ChatEntity chat = new(name, users);
		db.Chats.Add(chat);
		await db.SaveChangesAsync();
		return chat;
	}

	/// <summary>A Blocked relation as the legacy API can only produce it: the request's TARGET is the blocker.</summary>
	public static async Task BlockAsync(AppDbContext db, int blockerLegacyUserId, int blockedLegacyUserId)
	{
		FriendshipEntity friendship = new(blockedLegacyUserId, blockerLegacyUserId) { Status = FriendshipStatus.Blocked };
		db.Friendships.Add(friendship);
		await db.SaveChangesAsync();
	}

	public static async Task BefriendAsync(AppDbContext db, int senderLegacyUserId, int targetLegacyUserId)
	{
		FriendshipEntity friendship = new(senderLegacyUserId, targetLegacyUserId) { Status = FriendshipStatus.Accepted };
		db.Friendships.Add(friendship);
		await db.SaveChangesAsync();
	}

	/// <summary>Two accepted contacts and the projected personal chat between them.</summary>
	public async Task<(TestMember A, TestMember B, ChatEntity Chat)> PersonalChatAsync(AppDbContext db)
	{
		TestMember a = await CreateMemberAsync(db);
		TestMember b = await CreateMemberAsync(db);
		await BefriendAsync(db, a.LegacyUserId, b.LegacyUserId);

		ChatEntity chat = await CreateLegacyChatAsync(db, null, a.LegacyUserId, b.LegacyUserId);
		await using (IDbContextTransaction tx = await db.Database.BeginTransactionAsync())
		{
			await Membership(db).ProjectCreatedChatAsync(chat.Id, chat.Name, [a.LegacyUserId, b.LegacyUserId]);
			await tx.CommitAsync();
		}

		return (a, b, chat);
	}
}

internal sealed record TestMember(
	int LegacyUserId,
	SyncAccountEntity Account,
	SyncDeviceRegistrationEntity Device,
	SyncLocalInstanceEntity Instance,
	SyncDeviceSessionEntity Session,
	ClaimsPrincipal Principal);

/// <summary>One recorded live publication: the event name, its payload and the audience it was addressed to.</summary>
internal sealed record SentEvent(string Event, object? Payload, IReadOnlyList<string> Audience);

/// <summary>Records what the membership service publishes, per event name and audience.</summary>
internal sealed class RecordingHubContext : IHubContext<BaseHub>
{
	public List<SentEvent> Sent { get; } = [];

	/// <summary>When set, every send stays pending until this completes, so a test can tell whether the caller awaited it.</summary>
	public TaskCompletionSource? SendGate { get; set; }

	/// <summary>Which sends <see cref="SendGate"/> holds; the others complete at once.</summary>
	public Func<SentEvent, bool> Gated { get; set; } = _ => true;

	public IHubClients Clients => new RecordingClients(this);

	public IGroupManager Groups => throw new NotSupportedException();

	private sealed class RecordingClients(RecordingHubContext hub) : IHubClients, IHubCallerClients
	{
		public IClientProxy Caller => throw new NotSupportedException();
		public IClientProxy Others => throw new NotSupportedException();
		public IClientProxy OthersInGroup(string groupName) => throw new NotSupportedException();
		public IClientProxy All => new RecordingProxy(hub, []);
		public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new RecordingProxy(hub, []);
		public IClientProxy Client(string connectionId) => new RecordingProxy(hub, [connectionId]);
		public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new RecordingProxy(hub, connectionIds);
		public IClientProxy Group(string groupName) => new RecordingProxy(hub, [groupName]);
		public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new RecordingProxy(hub, []);
		public IClientProxy Groups(IReadOnlyList<string> groupNames) => new RecordingProxy(hub, groupNames);
		public IClientProxy User(string userId) => new RecordingProxy(hub, [userId]);
		public IClientProxy Users(IReadOnlyList<string> userIds) => new RecordingProxy(hub, userIds);
	}

	private sealed class RecordingProxy(RecordingHubContext hub, IReadOnlyList<string> audience) : IClientProxy
	{
		public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
		{
			SentEvent sent = new(method, args.Length > 0 ? args[0] : null, audience);
			hub.Sent.Add(sent);
			return hub.SendGate is not null && hub.Gated(sent) ? hub.SendGate.Task : Task.CompletedTask;
		}
	}
}

/// <summary>
/// The one genuinely unavailable seam for the key module in a test process: in production the master
/// secret is a read-only mounted FILE (<see cref="Services.Keys.Service.FileMasterSecretProvider"/>,
/// which has its own tests), never a constant. The protection algorithm, its AAD binding and the
/// storage format exercised through this provider are the real ones.
/// </summary>
internal sealed class FixedMasterSecretProvider : IMasterSecretProvider
{
	private static readonly byte[] Key = [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 3))];

	public string CurrentVersion => "v1";

	// A fresh array each call, exactly as the interface requires - the caller may zero what it gets.
	public byte[] GetKey(string version) => version == CurrentVersion
		? [.. Key]
		: throw new Services.Keys.MasterSecretUnavailableException($"No master secret for version '{version}'.");
}
