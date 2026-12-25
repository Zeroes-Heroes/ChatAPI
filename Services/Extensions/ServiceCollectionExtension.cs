using Database.Context;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Services.Authorship.Interface;
using Services.Authorship.Service;
using Services.Chat.Interface;
using Services.Chat.Service;
using Services.Contacts.Interface;
using Services.Contacts.Service;
using Services.Delivery;
using Services.Delivery.Interface;
using Services.Delivery.Service;
using Services.Health;
using Services.Health.Interface;
using Services.Health.Service;
using Services.Presence;
using Services.Crypto.Interface;
using Services.Crypto.Service;
using Services.DeviceNotificationConfig.Interface;
using Services.DeviceNotificationConfig.Service;
using Services.Friendship.Interface;
using Services.Friendship.Service;
using Services.Hubs.Resolvers;
using Services.NotificationDispatch.Interface;
using Services.NotificationDispatch.Service;
using Services.Presence.Interface;
using Services.Presence.Service;
using Services.Keys;
using Services.Keys.Interface;
using Services.Keys.Service;
using Services.History.Interface;
using Services.History.Service;
using Services.Membership.Interface;
using Services.Membership.Service;
using Services.Messaging.Interface;
using Services.Messaging.Service;
using Services.Recovery.Interface;
using Services.Recovery.Service;
using Services.Sessions.Authorization;
using Services.Statuses.Interface;
using Services.Statuses.Service;
using Services.Sessions.Interface;
using Services.Sessions.Service;
using Services.Sync.Interface;
using Services.Sync.Service;
using Services.Hubs.Filters;
using Services.Repositories.Chat.Interface;
using Services.Repositories.Chat.Repository;
using Services.Push;
using Services.Push.Interface;
using Services.Push.Service;
using Services.Repositories.Friendship.Interface;
using Services.Repositories.Friendship.Repository;
using Services.Repositories.Resources.Interface;
using Services.Repositories.Resources.Repository;
using Services.Repositories.User.Interface;
using Services.Repositories.User.Repository;
using Services.Resources.Interfaces;
using Services.Resources.Service;
using Services.Rollout;
using Services.Rollout.Interface;
using Services.Rollout.Service;
using Services.Token.Interface;
using Services.Token.Service;
using Services.User.Interface;
using Services.User.Service;
using Services.Utilities;
using Services.Utilities.Models;
using StackExchange.Redis;
using System.Security.Claims;
using System.Text;
using Twilio;

namespace Services.Extensions;

public static class ServiceCollectionExtension
{
	public static IServiceCollection ConfigureAppSettings(this IServiceCollection services, IConfiguration config)
		=> services
			.Configure<AppSettings>(config)
			.Configure<NotificationSettings>(config)
			// Stage 05: read-only mounted master-secret directory for the key-protection module
			// (Services/Keys, stage 04) and its session-replay-cache sibling (Services/Sessions). Per
			// docs/sync-contract-v1.md: "Master secret is mounted read-only outside PostgreSQL" - only
			// the directory path and current-version name are configuration, never the key bytes
			// themselves. Bound from a nested "MasterSecret" section (env vars
			// MasterSecret__DirectoryPath / MasterSecret__CurrentVersion) rather than flat top-level
			// keys like AppSettings, to avoid colliding with other top-level configuration names.
			.Configure<MasterSecretOptions>(config.GetSection("MasterSecret"))
			// Stage 12 (plan/12-outbox-delivery.md): broker connection and the publisher/consumer bounds,
			// from a nested "Delivery" section (env vars Delivery__ConnectionUri, Delivery__Exchange, ...)
			// for the same no-collision reason as MasterSecret above. An absent ConnectionUri means this
			// deployment has no broker, which the two delivery workers report once and then stay idle for.
			.Configure<DeliveryOptions>(config.GetSection("Delivery"))
			.Configure<PresenceOptions>(config.GetSection("Presence"))
			.Configure<PushOptions>(config.GetSection("Push"))
			.Configure<HealthOptions>(config.GetSection("Health"))
			.Configure<RolloutOptions>(config.GetSection("Rollout"))
			.Configure<OperationsOptions>(config.GetSection("Operations"));

	/// <summary>
	/// Adds and configures the swagger.
	/// </summary>
	/// <param name="services">IServiceCollection</param>
	/// <returns>IServiceCollection in order to to be able to chain the services.</returns>
	public static IServiceCollection AddSwagger(this IServiceCollection services)
	{
		services.AddSwaggerGen(options =>
		{
			options.SwaggerDoc("v1", new OpenApiInfo { Title = "Swagger", Version = "v1" });
			options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
			{
				Description = "JWT Authorization header using the Bearer scheme.",
				Type = SecuritySchemeType.Http,
				Scheme = "bearer"
			});
			options.AddSecurityRequirement(new OpenApiSecurityRequirement
			{
				{
					new OpenApiSecurityScheme
					{
						Reference = new OpenApiReference
						{
							Type = ReferenceType.SecurityScheme,
							Id = "Bearer"
						}
					},
					new List<string>()
				}
			});
		});

		return services;
	}

	/// <summary>
	/// Configures and adds the database connection.
	/// </summary>
	/// <param name="services">IServiceCollection</param>
	/// <param name="configuration">IConfiguration</param>
	/// <returns>A reference to IServiceCollection</returns>
	public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration configuration) =>
		services.AddDbContextPool<AppDbContext>(options =>
		{
			string host = configuration["Host"];
			string port = configuration["Port"];
			string username = configuration["Username"];
			string password = configuration["Password"];
			string database = configuration["Database"];
			string includeErrorDetails = configuration["IncludeErrorDetails"];
			string connectionString = $"Host={host};Port={port};Username={username};Password={password};Database={database};Include Error Detail={includeErrorDetails}";

			options
			.UseNpgsql(connectionString)
			.ConfigureWarnings(w => w.Throw(RelationalEventId.MultipleCollectionIncludeWarning));
		});

	public static IServiceCollection AddCaching(this IServiceCollection services, IConfiguration configuration)
	{
		string? redisConnectionString = configuration["RedisConnection"];
		if (!string.IsNullOrWhiteSpace(redisConnectionString))
		{
			// Presence needs atomic sorted-set operations that IDistributedCache does not offer. FailFast:
			// while Redis is down a presence call fails at once and reports Unavailable instead of
			// queueing until the command timeout inside a hub connect or a push check.
			services.AddSingleton<IConnectionMultiplexer>(_ =>
			{
				ConfigurationOptions redisOptions = ConfigurationOptions.Parse(redisConnectionString);
				redisOptions.AbortOnConnectFail = false;
				redisOptions.BacklogPolicy = BacklogPolicy.FailFast;
				return ConnectionMultiplexer.Connect(redisOptions);
			});
		}

		return services.AddStackExchangeRedisCache(options =>
		{
			options.Configuration = redisConnectionString;
		});
	}

	/// <summary>
	/// Adds and configures the authentication, JwtBearer and authorization services.
	/// </summary>
	/// <param name="services">IServiceCollection</param>
	/// <param name="configuration">IConfiguration</param>
	/// <returns>IServiceCollection</returns>
	public static IServiceCollection AddAuthenticationConfigured(this IServiceCollection services, IConfiguration configuration)
	{
		services.AddAuthentication(options =>
		{
			options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
			options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
			options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
		})
		.AddJwtBearer(o =>
		{
			o.TokenValidationParameters = new TokenValidationParameters
			{
				ValidIssuer = configuration["TokenIssuer"],
				ValidAudience = configuration["TokenAudience"],
				IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["TokenSigningKey"]!)),
				ValidateIssuer = true,
				ValidateAudience = true,
				ValidateLifetime = true,
				ValidateIssuerSigningKey = true
			};
		});

		services.AddSingleton<IAuthorizationHandler, BootstrapAuthorizationHandler>();
		services.AddScoped<IAuthorizationHandler, AppSessionAuthorizationHandler>();

		return services.AddAuthorization(options =>
		{
			// Stage 05: every plain [Authorize] (no named Policy) - every existing controller and
			// BaseHub - now also requires AppSessionRequirement, i.e. an "app"-purpose token whose
			// session/device/account are currently trusted right now (Services/Sessions/Interface/ISessionTrustChecker.cs),
			// not merely a validly-signed, unexpired JWT. This is what stops the legacy bootstrap
			// token (phone+SMS+PIN only, no device proof) from remaining an unrestricted-access bypass:
			// it never carries an "app" token_purpose claim, so it fails this requirement's very first
			// check. The two device-enrollment endpoints use the separate, narrower "Bootstrap" policy
			// instead (AuthorizationController's SMS endpoints stay [AllowAnonymous], unaffected).
			options.DefaultPolicy = new AuthorizationPolicyBuilder()
				.RequireAuthenticatedUser()
				.RequireClaim(ClaimTypes.NameIdentifier)
				.AddRequirements(AppSessionRequirement.Instance)
				.Build();

			options.AddPolicy("Bootstrap", policy => policy
				.RequireAuthenticatedUser()
				.RequireClaim(ClaimTypes.NameIdentifier)
				.AddRequirements(BootstrapRequirement.Instance));
		});
	}

	/// <summary>
	/// Adds the services that the appliaction uses.
	/// </summary>
	/// <param name="services">IServiceCollection</param>
	/// <param name="configuration">IConfiguration</param>
	/// <returns>IServiceCollection</returns>
	public static IServiceCollection AddServices(this IServiceCollection services, IConfiguration configuration)
	{
		services
			.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
				options.JsonSerializerOptions.Converters.Add(new StorableStringConverter()))
			.AddTransient<ITokenService, TokenService>()
			.AddScoped<IAppleService, AppleService>()
			.AddKeyedSingleton(AppleService.HttpClientKey, (_, _) => new HttpClient(new SocketsHttpHandler { EnableMultipleHttp2Connections = true }))
			.AddScoped<IAppleTokenService, AppleTokenService>()
			.AddScoped<IUserRepository, UserRepository>()
			.AddScoped<IFriendshipRepository, FriendshipRepository>()
			.AddScoped<IUserService, UserService>()
			.AddScoped<IFriendshipService, FriendshipService>()
			.AddScoped<IResourceService, ResourcesService>()
			.AddScoped<IResourceRepository, ResourceRepository>()
			.AddScoped<IChatService, ChatService>()
			.AddScoped<IChatRepository, ChatRepository>()
			.AddScoped<IDeviceNotificationConfig, DeviceNotificationConfigService>()
			.AddScoped<INotificationDispatch, NotificationDispatchService>()
			// Private push: events write durable tasks through INotificationDispatch; the hosted dispatcher
			// claims due tasks, re-checks everything right before sending and is the only caller of the sender.
			.AddScoped<IPushTaskStore, PushTaskStore>()
			.AddScoped<IPushDispatchService, PushDispatchService>()
			.AddScoped<IPushSender, PushSender>()
			.AddHostedService<PushDispatchHostedService>()
			.AddSingleton<IPresenceService, PresenceService>()
			// Stage 05 device/session module (Services/Sessions). Every registration below is
			// stateless with respect to AppDbContext - every method that needs one takes it as an
			// explicit parameter from the caller's own scope (matching Services/Keys's "caller owns
			// the transaction" convention) - except ISessionTrustChecker, which is the sole piece that
			// injects AppDbContext directly (it has no per-call caller to supply one: it is invoked
			// from the authorization handler/hub filter) and so must be Scoped, not Singleton.
			.AddSingleton<TimeProvider>(TimeProvider.System)
			.AddSingleton<FileMasterSecretProvider>()
			.AddSingleton<VerifiedMasterSecretProvider>()
			.AddSingleton<IMasterSecretProvider>(services => services.GetRequiredService<VerifiedMasterSecretProvider>())
			.AddSingleton<IMasterSecretCheck, MasterSecretCheck>()
			.AddHostedService<MasterSecretCheckHostedService>()
			.AddSingleton<IReplayPayloadProtector, AesGcmReplayPayloadProtector>()
			.AddSingleton<IDeviceProofVerifier, DeviceProofVerifier>()
			.AddSingleton<IDeviceChallengeService, DeviceChallengeService>()
			.AddSingleton<ISessionTokenIssuer, SessionTokenIssuer>()
			.AddSingleton<IRefreshTokenService, RefreshTokenService>()
			.AddSingleton<IDeviceTrustService, DeviceTrustService>()
			.AddSingleton<ISyncAccountProvisioningService, SyncAccountProvisioningService>()
			.AddSingleton<IDeviceEnrollmentCoordinator, DeviceEnrollmentCoordinator>()
			// Stage 06 (plan/06-recovery.md). The stage-04 key-protection module gets its first
			// production caller here (the recovery envelope), so it is registered now. The envelope
			// service injects the Scoped ISessionTrustChecker for its commit-time authority check and is
			// therefore Scoped itself; the approval service and recovery coordinator stay stateless
			// Singletons like their stage-05 siblings.
			.AddSingleton<IMessageKeyProtector, AesGcmMessageKeyProtector>()
			.AddScoped<IRecoveryEnvelopeService, RecoveryEnvelopeService>()
			.AddScoped<IRecoveryEnrollmentCoordinator, RecoveryEnrollmentCoordinator>()
			.AddSingleton<IDeviceApprovalService, DeviceApprovalService>()
			.AddScoped<IAccountContextBoundary, AccountContextBoundary>()
			.AddSingleton<ISessionRefreshCoordinator, SessionRefreshCoordinator>()
			.AddSingleton<IReplayPayloadCleanupService, ReplayPayloadCleanupService>()
			// Singleton: one in-memory, per-replica registry of currently-open hub connections for the
			// whole lifetime of the process - see ISessionConnectionRegistry's own doc comment.
			.AddSingleton<ISessionConnectionRegistry, SessionConnectionRegistry>()
			.AddSingleton<ISessionRevocationNotifier, SessionRevocationNotifier>()
			.AddScoped<ISessionTrustChecker, SessionTrustChecker>()
			// Stage 07 chat/membership module (Services/Membership). All three are Scoped: each one reads
			// and writes through the CALLER's own AppDbContext/transaction (the chat lock and the membership
			// write must share it), exactly like IAccountContextBoundary above.
			.AddScoped<IPersonalBlockDirectory, PersonalBlockDirectory>()
			.AddScoped<IChatAccessAuthority, ChatAccessAuthority>()
			.AddScoped<IChatMembershipService, ChatMembershipService>()
			// Stage 08 shared history / frozen archives (Services/History). Scoped for the same reason:
			// it reads through the caller's own AppDbContext and writes only the private per-device
			// archive record.
			.AddScoped<IChatHistoryService, ChatHistoryService>()
			// Stage 09 personal contacts / profile visibility (Services/Contacts). Scoped for the same
			// reason as the two modules above: the directory and the resolver read through the CALLER's
			// own AppDbContext, and the writer's row has to commit inside the caller's own
			// TrustedMutation transaction.
			.AddScoped<IPersonalRelationDirectory, PersonalRelationDirectory>()
			.AddScoped<IProfileVisibility, ProfileVisibilityService>()
			.AddScoped<IPersonalRelationService, PersonalRelationService>()
			// Stage 10 recipient/device statuses and unread (Services/Statuses). Scoped like every other
			// module that writes: its rows have to commit inside the CALLER's own transaction (the send's,
			// the membership mutation's) and it takes the chat lock on that same AppDbContext.
			.AddScoped<IMessageStatusService, MessageStatusService>()
			// Author rights for a future edit/delete: a pure decision over an already-resolved ChatAccess
			// and the caller's own claims, with no state and no database of its own.
			.AddSingleton<IMessageAuthorshipAuthority, MessageAuthorshipAuthority>()
			// Stage 11 atomic acceptance (plan/11-message-acceptance.md). The stage-04 crypto verifier and
			// the key module's provisioning/storage halves get their first production callers here, so they
			// are registered now; both are stateless (the store takes the caller's own AppDbContext per
			// call), hence Singleton. The registry and the acceptance service write through the CALLER's
			// own AppDbContext and transaction, so they are Scoped like every other writing module.
			.AddSingleton<IMessagePackageVerifier, MessagePackageVerifier>()
			.AddSingleton<IMessageKeyProvisioningService, MessageKeyProvisioningService>()
			.AddScoped<IMasterSecretRewrap, MasterSecretRewrapService>()
			.AddSingleton<IProtectedMessageKeyStore, ProtectedMessageKeyStore>()
			.AddScoped<IAuthorKeyRegistry, AuthorKeyRegistry>()
			.AddScoped<IMessageAcceptanceService, MessageAcceptanceService>()
			// Stage 12 outbox/live delivery (Services/Delivery). The broker holds one process-wide
			// connection and the wake-up signal is one per replica, so both are Singletons; the outbox store
			// and the delivery service read/write through a scope's own AppDbContext (one bounded portion per
			// scope, per MESSAGE_SYNC_ANALYSIS.md) and are therefore Scoped like every other such module.
			// The two workers are the only callers of the broker.
			.AddSingleton<IDeliveryBroker, RabbitMqDeliveryBroker>()
			.AddSingleton<IOutboxPublishSignal, OutboxPublishSignal>()
			.AddScoped<IOutboxStore, OutboxStore>()
			.AddScoped<ILiveDeliveryService, LiveDeliveryService>()
			.AddHostedService<OutboxPublisherHostedService>()
			.AddHostedService<DeliveryConsumerHostedService>()
			// Stage 13 server sync and history (Services/Sync). Every one of them reads and writes through
			// the CALLER's own AppDbContext and transaction - the handshake fixes its boundaries under the
			// account's catalog counter row, a page mints its cursor in the same unit of work that answers
			// it - so they are Scoped like every other module that writes. SyncProjection is registered as
			// a concrete type on purpose: it is this module's own internal collaborator (the one place
			// committed state becomes a v1 payload), not a seam another module may swap.
			// Stage 17 part 3 (plan/continuation-03-clock.md). The probe writer commits inside the CALLER's
			// own transaction (TrustedMutation on this scope's AppDbContext) and the selector reads at most
			// two rows through the same context, so both are Scoped like every other module here. The
			// selector has no production caller yet BY DESIGN: part 4 wires it into Seen acceptance, which
			// still refuses Seen today - a decision this part can make but must not act on.
			.AddScoped<IClockProbeService, ClockProbeService>()
			.AddScoped<ISeenTimestampSelector, SeenTimestampSelector>()
			.AddScoped<ISyncCursorStore, SyncCursorStore>()
			.AddScoped<SyncProjection>()
			.AddScoped<ISyncSessionService, SyncSessionService>()
			.AddScoped<ISyncPageService, SyncPageService>()
			.AddScoped<ISyncProfileService, SyncProfileService>()
			.AddScoped<ISyncRecipientSetService, SyncRecipientSetService>()
			.AddScoped<ISyncRetention, SyncRetentionService>()
			// Periodic bounded replay-payload cleanup + cross-replica idle-connection revalidation - see
			// SessionMaintenanceHostedService's own doc comment for why these two small, unrelated jobs
			// share one timer loop instead of being two near-identical hosted services.
			.AddHostedService<SessionMaintenanceHostedService>()
			// docs/replicas-rollout.md
			.AddSingleton<DependencyHealth>()
			.AddSingleton<IDependencyHealth>(provider => provider.GetRequiredService<DependencyHealth>())
			.AddSingleton<HubInvocationTracker>()
			.AddSingleton<IConnectionDrain, ConnectionDrain>()
			.AddHostedService<ConnectionRebalancer>()
			.AddHostedService<DependencyHealthMonitor>();

		ISignalRServerBuilder signalR = services
			.AddSignalR(options =>
				{
					// docs/replicas-rollout.md "Connection limits": the default of 15 s cuts off slow networks.
					options.HandshakeTimeout = TimeSpan.FromSeconds(45);
					// First, so a drain waits for the whole invocation including the trust check below.
					options.AddFilter<HubInvocationTracker>();
					// Re-checks current trust on every hub invocation (including OnConnectedAsync) -
					// see Services/Hubs/Filters/SessionGuardHubFilter.cs's own doc comment for why
					// [Authorize]'s connect-time-only check is not enough on its own.
					options.AddFilter<SessionGuardHubFilter>();
				})
				 .AddMessagePackProtocol(options =>
				 {
					 options.SerializerOptions = MessagePackSerializerOptions.Standard
						 .WithResolver(CompositeResolver.Create(
							  CustomResolver.Instance,
							  ContractlessStandardResolver.Instance,
							  StandardResolver.Instance));
				 });

		// Stage 12 (plan/12-outbox-delivery.md): "Live доставката използва SignalR Redis backplane". The
		// delivery consumer runs on whichever replica took the broker task, which is generally NOT the
		// replica holding the recipient's connection - without the backplane its group send would reach
		// only locally-held connections. The same Redis the distributed cache already uses; with none
		// configured this stays a single-replica deployment, exactly as before.
		string? redisConnectionString = configuration["RedisConnection"];
		if (!string.IsNullOrWhiteSpace(redisConnectionString))
		{
			signalR.AddStackExchangeRedis(redisConnectionString);
			// The backplane shares the multiplexer DependencyHealthMonitor pings, so its outage turns LiveReady off.
			services.AddOptions<RedisOptions>().Configure<IConnectionMultiplexer>(
				(options, redis) => options.ConnectionFactory = _ => Task.FromResult(redis));
		}

		return services.AddScoped<SessionGuardHubFilter>();
	}

	public static IServiceCollection InitializeTwilio(this IServiceCollection service, IConfiguration configuration)
	{
		TwilioClient.Init(configuration["TwillioAccountSid"], configuration["TwillioAuthToken"]);
		return service;
	}

	public static IServiceCollection InitializeFirebase(this IServiceCollection services, IConfiguration configuration)
	{
		string? androidPrivateKeyPath = configuration["AndroidPrivateKeyPath"];

		if (string.IsNullOrWhiteSpace(androidPrivateKeyPath))
		{
			Console.Error.WriteLine("[WARNING] AndroidPrivateKeyPath is not configured. Android push notifications will be disabled.");
			return services;
		}

		if (!File.Exists(androidPrivateKeyPath))
		{
			Console.Error.WriteLine($"[WARNING] Firebase credentials file not found at path: '{androidPrivateKeyPath}'. Android push notifications will be disabled.");
			return services;
		}

		try
		{
			FirebaseApp.Create(new AppOptions()
			{
				Credential = GoogleCredential.FromFile(androidPrivateKeyPath)
			});
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"[ERROR] Firebase initialization failed: {ex.Message}");
			Console.Error.WriteLine($"[ERROR] Android push notifications will be disabled. Exception: {ex}");
		}
		return services;
	}
}
