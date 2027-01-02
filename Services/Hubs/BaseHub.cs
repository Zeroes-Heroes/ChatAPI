using Database.Context;
using Database.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Services.Authorship.Interface;
using Services.Crypto;
using Services.Delivery.Interface;
using Services.Delivery.Service;
using Services.Extensions;
using Services.Hubs.Models;
using Services.Membership.Interface;
using Services.Membership.Models;
using Services.Messaging.Interface;
using Services.Messaging.Models;
using Services.Presence.Interface;
using Services.Sessions;
using Services.Sessions.Interface;
using Services.Sessions.Models;
using Services.Sessions.Service;
using Services.Statuses.Interface;
using Services.Statuses.Models;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Serialization;
using Services.Utilities;
using Services.Utilities.Statics;
using System.Security.Claims;

namespace Services.Hubs;

/*
Important things to note when working with SignalR Hubs:

Hubs are transient!
	* Don't store state in a property of the hub class.
	
	* Each hub method call is executed on a new hub instance.
	
	* Don't instantiate a hub directly via dependency injection.
		To send messages to a client from elsewhere in your application use
		IHubContext<T> : where T is Hub (ref. FriendshipService).

	* Use await when calling asynchronous methods that depend on the hub staying alive.
		For example, a method such as Clients.All.SendAsync(...) can fail if it's called without await
		and the hub method completes before SendAsync finishes.

Other things to note:
	- By default, SignalR uses the ClaimTypes.NameIdentifier from the ClaimsPrincipal associated 
	with the connection as the user identifier.

	- By default, hub method parameters are inspected and resolved from DI if possible.
	This means you can directly use dependency injection in the methods themselves.
	Or you can use DI the old-fashioned way, with a constructor.

	- You can change the name of the action/method using the [HubMethodName] attribute.

	- You can override the OnConnectAsync() and OnDisconnectAsync() methods.
*/

[Authorize]
public class BaseHub(IServiceScopeFactory serviceScopeFactory) : Hub
{
	public async override Task OnConnectedAsync()
	{
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;
		ISessionTrustChecker trustChecker = serviceProvider.GetRequiredService<ISessionTrustChecker>();
		ISessionConnectionRegistry connectionRegistry = serviceProvider.GetRequiredService<ISessionConnectionRegistry>();

		ClaimsPrincipal? user = Context.User;

		if (user == null)
			return;

		// The default authorization policy already requires an app-purpose, currently-trusted token
		// to reach this point (Services.Sessions.Authorization.AppSessionRequirement), so a SessionId
		// claim is always present here. Joining this group is what lets
		// Services.Sessions.Service.SessionRevocationNotifier reach exactly this device's own
		// connections - never the whole account/user - on revocation. Both this and the registration
		// below happen BEFORE the authoritative recheck further down, so a revoke committing in the gap
		// between SessionGuardHubFilter's own entry check and here still finds this connection
		// joinable/abortable rather than a blind spot until the next maintenance sweep.
		string? sessionId = user.FindFirstValue(SessionClaimTypes.SessionId);
		LiveSessionConnection? liveConnection = null;
		if (sessionId is not null)
		{
			await Groups.AddToGroupAsync(Context.ConnectionId, Services.Sessions.Service.SessionRevocationNotifier.GroupName(sessionId));

			string? accountId = user.FindFirstValue(SessionClaimTypes.AccountContextId);
			string? deviceRegistrationId = user.FindFirstValue(SessionClaimTypes.DeviceRegistrationId);

			// Joined from the session's own claims. This version sends to the session group above; a replica of
			// the previous version still sends messages here during a rolling update.
			if (deviceRegistrationId is not null)
			{
				await Groups.AddToGroupAsync(Context.ConnectionId, DeliveryGroups.ForDevice(deviceRegistrationId));
			}

			// The narrower of the two v1 addresses, for the changes that are this SQLite copy's alone - its
			// own device progress. Joined from this connection's OWN claims for the same reason as the
			// registration group above, so no connection can ever subscribe to another copy's progress.
			string? localInstanceId = user.FindFirstValue(SessionClaimTypes.LocalInstanceId);
			if (localInstanceId is not null)
			{
				await Groups.AddToGroupAsync(Context.ConnectionId, DeliveryGroups.ForInstance(localInstanceId));
			}

			// Registers this exact connection so a later revocation can actually abort it even while
			// idle (ISessionConnectionRegistry), not merely notify it - see that interface's own doc
			// comment for the same-replica/cross-replica split.
			string? trustVersionClaim = user.FindFirstValue(SessionClaimTypes.TrustVersion);
			string? expClaim = user.FindFirstValue(JwtRegisteredClaimNames.Exp);
			if (accountId is not null && deviceRegistrationId is not null && long.TryParse(trustVersionClaim, out long trustVersion) && long.TryParse(expClaim, out long expSeconds))
			{
				// Captured as a local, not `this.Context`: a Hub instance is transient (see this file's
				// own top-of-file warning) - closing over `Context` (the HubCallerContext, owned by the
				// long-lived connection, not by any one transient Hub instance) rather than an implicit
				// `this` keeps this delegate from pinning this particular Hub instance alive.
				HubCallerContext callerContext = Context;
				DateTimeOffset expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
				liveConnection = new LiveSessionConnection(callerContext.ConnectionId, accountId, sessionId, deviceRegistrationId, user.Id(), trustVersion, expiresAtUtc, DateTimeOffset.UtcNow, () => callerContext.Abort())
				{
					Closed = TransportClosed(callerContext),
				};
				connectionRegistry.Register(liveConnection);
			}
		}

		TrustCheckResult trust = await trustChecker.CheckAsync(user, Context.ConnectionAborted);

		if (!trust.IsTrusted)
		{
			if (liveConnection is not null)
			{
				connectionRegistry.Unregister(Context.ConnectionId);
			}
			Context.Abort();
			return;
		}

		// Only after the trust recheck, so an untrusted connection is never present; the maintenance
		// renewal skips the connection until it is confirmed. A store failure does not refuse the
		// connection: the next renewal writes the entry.
		if (liveConnection is not null)
		{
			liveConnection.ConfirmTrust();
			await serviceProvider.GetRequiredService<IPresenceService>().ConnectionOpenedAsync(liveConnection);
		}

		await base.OnConnectedAsync();
	}

	/// <summary>
	/// The WebSocket request ends only after SignalR's transport has finished, so what was queued before has
	/// been sent, which is what <see cref="LiveSessionConnection.Closed"/> promises.
	/// </summary>
	private static Task TransportClosed(HubCallerContext context)
	{
		Microsoft.AspNetCore.Http.HttpContext? http = context.GetHttpContext();
		if (http is null)
		{
			return Task.CompletedTask;
		}

		TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
		http.Response.OnCompleted(() =>
		{
			closed.TrySetResult();
			return Task.CompletedTask;
		});
		return closed.Task;
	}

	private static async Task SendToLegacyUsersAsync<T>(
		IHubCallerClients clients, IAccountContextBoundary boundary, int[] legacyUserIds, int legacyChatId,
		string eventName, T payload, CancellationToken ct)
	{
		LegacyRecipients delivery = await boundary.ResolveLegacyRecipientsAsync(legacyUserIds, legacyChatId, ct);
		if (delivery.UserIds.Count > 0)
		{
			await clients.GetUsersByIds([.. delivery.UserIds]).SendAsync(eventName, payload, ct);
		}
		if (delivery.ConnectionIds.Count > 0)
		{
			await clients.Clients(delivery.ConnectionIds).SendAsync(eventName, payload, ct);
		}
	}

	public async override Task OnDisconnectedAsync(Exception? exception)
	{
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;

		// Safe cleanup regardless of whether this connection ever reached the registration point in
		// OnConnectedAsync (Unregister is a no-op for an unknown ConnectionId) - every disconnect path
		// (graceful stop, transport drop, or this.Abort() being called by the registry/filter itself)
		// ends here, so a connection can never be left registered after it is actually gone.
		serviceProvider.GetRequiredService<ISessionConnectionRegistry>().Unregister(Context.ConnectionId);

		ClaimsPrincipal? user = Context.User;

		if (user == null)
			return;

		// After Unregister: a maintenance renewal that raced this removal finds the connection gone from
		// the registry on its own re-check and removes the entry again.
		string? deviceRegistrationId = user.FindFirstValue(SessionClaimTypes.DeviceRegistrationId);
		if (deviceRegistrationId is not null)
		{
			await serviceProvider.GetRequiredService<IPresenceService>()
				.ConnectionClosedAsync(user.Id(), deviceRegistrationId, Context.ConnectionId);
		}

		await base.OnDisconnectedAsync(exception);
	}

	/// <summary>
	/// Publishes committed status marks only for messages whose authors see live statuses in history.
	/// <see cref="IMessageStatusService"/> has already committed the marks, so a crash costs a live event
	/// and never a status - the next chat list / history read re-derives it from the committed rows.
	/// </summary>
	private async Task PublishStatusMarksAsync(
		IAccountContextBoundary contextBoundary, IMessageStatusService statusService,
		int legacyChatId, IReadOnlyList<RecipientStatusMark> marks)
	{
		foreach (RecipientStatusMark mark in await statusService.FilterLiveMarksAsync(legacyChatId, marks, Context.ConnectionAborted))
		{
			MessageStatusUpdateEvent statusUpdate = new(
				legacyChatId, mark.RecipientLegacyUserId, mark.IsSeen ? MessageStatus.Seen : MessageStatus.Received,
				mark.AtUtc, [.. mark.LegacyMessageIds]);

			await SendToLegacyUsersAsync(
				Clients, contextBoundary, [mark.AuthorLegacyUserId], legacyChatId,
				LiveEvents.MessageStatusUpdate, statusUpdate, Context.ConnectionAborted);
		}
	}

	// Named ReportMessageReceipts, not MessageReceipt: a method whose name equals the
	// Services.Statuses.Models.MessageReceipt type this body uses would shadow that type inside this
	// class. The wire name clients call is unchanged.
	[HubMethodName("message-receipt")]
	public async Task<MessageReceiptBatchResult?> ReportMessageReceipts(MessageReceiptBatch batch)
	{
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;

		ClaimsPrincipal? user = Context.User;

		if (user == null || batch?.Receipts is null)
			return null;

		IAccountContextBoundary contextBoundary = serviceProvider.GetRequiredService<IAccountContextBoundary>();
		if (await contextBoundary.IsLegacyChatExcludedAsync(user, batch.ChatId, Context.ConnectionAborted))
		{
			return null;
		}

		List<MessageReceipt> receipts = [];
		foreach (MessageReceiptItem item in batch.Receipts)
		{
			if (!Enum.IsDefined(typeof(ReceiptKind), item.Kind))
			{
				// An unknown kind is refused rather than guessed: a future kind must not silently become
				// one of today's three.
				continue;
			}

			ReceiptKind kind = (ReceiptKind)item.Kind;
			receipts.Add(new MessageReceipt(
				item.MessageId,
				kind,
				kind == ReceiptKind.Seen && item.ClientObservedAtUtc is DateTime observedAt
					? new ReportedObservation(observedAt, item.WasOffline)
					: null));
		}

		IMessageStatusService statusService = serviceProvider.GetRequiredService<IMessageStatusService>();
		Result<ReceiptBatchResult> result = await statusService.AcceptReceiptsAsync(
			user, batch.ChatId, receipts, Context.ConnectionAborted);

		if (!result.IsSuccess)
		{
			if (result.StatusCode == (int)System.Net.HttpStatusCode.Unauthorized)
			{
				// The caller stopped being trusted while this invocation ran - same treatment as every
				// other mutating hub method.
				Context.Abort();
			}

			return null;
		}

		await PublishStatusMarksAsync(contextBoundary, statusService, batch.ChatId, result.Data.Marks);

		// After the broadcast, like every other answer here: the outcomes describe committed state, and
		// the caller learns them only once that state is really published.
		return new MessageReceiptBatchResult
		{
			ChatId = result.Data.ChatId,
			Outcomes = [.. result.Data.Outcomes.Select(outcome => new MessageReceiptOutcomeItem
			{
				MessageId = outcome.LegacyMessageId,
				Disposition = (int)outcome.Disposition,
				StateVersion = outcome.StateVersion,
			})],
		};
	}

	[HubMethodName("sync-register-author-key")]
	public async Task<string?> RegisterAuthorKey(string requestJson)
	{
		if (!SyncRequestJson.TryRead(requestJson, out AuthorKeyRegistrationRequest? request)
			|| request!.Reference is null
			|| request.ProtocolVersion != SyncProtocol.Version
			|| !Base64Url.TryDecode(request.Spki, out byte[] spki))
		{
			return WriteSync(new SyncFailure(
				request?.ProtocolVersion is int version && version != SyncProtocol.Version
					? SyncErrorCode.UnsupportedVersion
					: SyncErrorCode.InvalidRequest,
				null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Result<Services.Authorship.Models.AuthorKeyRegistration> result = await scope.ServiceProvider
			.GetRequiredService<IAuthorKeyRegistry>()
			.RegisterAsync(user, request.Reference, spki, Context.ConnectionAborted);

		if (!result.IsSuccess)
		{
			if (result.StatusCode == (int)System.Net.HttpStatusCode.Unauthorized)
			{
				Context.Abort();
				return WriteSync(new SyncFailure(SyncErrorCode.SessionExpired, null));
			}

			SyncErrorCode code = (System.Net.HttpStatusCode)result.StatusCode switch
			{
				System.Net.HttpStatusCode.NotFound => SyncErrorCode.RightsChanged,
				System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable
					=> SyncErrorCode.Unavailable,
				_ => SyncErrorCode.InvalidRequest,
			};
			return WriteSync(new SyncFailure(code, null));
		}

		return WriteSync(new AuthorKeyRegistrationResult(result.Data.Reference, result.Data.AlreadyRegistered));
	}

	[HubMethodName("sync-send-message")]
	public async Task<string?> SyncSendMessage(string requestJson)
	{
		if (System.Text.Encoding.UTF8.GetByteCount(requestJson ?? string.Empty) > SyncProtocol.MaxHubMessageBytes)
		{
			// "Enforce actual complete wire sizes at send/receive" - refused before anything is parsed.
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		if (!SyncRequestJson.TryRead(requestJson, out SendMessageRequest? request))
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;
		Result<AcceptanceOutcome> result = await serviceProvider
			.GetRequiredService<IMessageAcceptanceService>()
			.AcceptAsync(user, request!, Context.ConnectionAborted);

		if (!result.IsSuccess)
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		// The OwnSend marks describe committed state, so they are published only after the commit.
		await PublishStatusMarksAsync(
			serviceProvider.GetRequiredService<IAccountContextBoundary>(),
			serviceProvider.GetRequiredService<IMessageStatusService>(),
			LegacyChatIdOf(request!.Scope?.ChatId),
			result.Data.OwnSendSeen);

		if (result.Data.OutboxId is not null)
		{
			serviceProvider.GetRequiredService<IOutboxPublishSignal>().Notify();
		}

		string answer = WriteSync(result.Data.Result);

		if (result.Data.SessionUntrusted)
		{
			// Same treatment as every other mutating hub method; the answer above is Retryable, never
			// Rejected, so the client keeps its saved package.
			Context.Abort();
		}

		return answer;
	}

	/// <summary>
	/// Reconciles an operation whose answer was lost. Authenticates, checks the identity is this device's
	/// own, and answers the committed result - or <c>Unknown</c>, never <c>Rejected</c>, when nothing is
	/// committed yet. No membership check at all, by contract.
	/// </summary>
	[HubMethodName("sync-query-operation")]
	public async Task<string?> SyncQueryOperation(string requestJson)
	{
		if (!SyncRequestJson.TryRead(requestJson, out OperationQuery? query))
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Result<AcceptanceOutcome> result = await scope.ServiceProvider
			.GetRequiredService<IMessageAcceptanceService>()
			.QueryAsync(user, query!, Context.ConnectionAborted);

		return result.IsSuccess
			? WriteSync(result.Data.Result)
			: WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
	}

	/// <summary>See <see cref="IMessageAcceptanceService.CancelAsync"/>; the answer is sent after the commit.</summary>
	[HubMethodName("sync-cancel-operation")]
	public async Task<string?> SyncCancelOperation(string requestJson)
	{
		if (!SyncRequestJson.TryRead(requestJson, out OperationQuery? query))
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Result<AcceptanceOutcome> result = await scope.ServiceProvider
			.GetRequiredService<IMessageAcceptanceService>()
			.CancelAsync(user, query!, Context.ConnectionAborted);

		if (!result.IsSuccess)
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		if (result.Data.SessionUntrusted)
		{
			Context.Abort();
		}

		return WriteSync(result.Data.Result);
	}

	[HubMethodName("sync-clock-probe")]
	public async Task<string?> SyncClockProbe(string requestJson)
	{
		if (System.Text.Encoding.UTF8.GetByteCount(requestJson ?? string.Empty) > SyncProtocol.MaxHubMessageBytes
			|| !SyncRequestJson.TryRead(requestJson, out ClockProbeRequest? request))
		{
			// "Enforce actual complete wire sizes at send/receive" - refused before anything is parsed.
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		// Disposed with this invocation: the probe owns a transaction on this scope's own DbContext, so the
		// scope must not outlive the answer it produced.
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Services.Sync.Models.SyncResult<ClockProbeResult> result = await scope.ServiceProvider
			.GetRequiredService<IClockProbeService>()
			.ProbeAsync(user, Context.ConnectionId, request!, Context.ConnectionAborted);

		return AnswerSync(result);
	}

	/// <summary>
	/// The v1 receipt surface: ONE device's report about ONE message, as a single JSON-string
	/// <c>ReceiptRequest</c> answered with a JSON-string <c>ReceiptResult</c> or <c>SyncFailure</c>.
	/// Deliberately SINGULAR on the wire - <c>SyncProtocol.MaxReceiptBatchItems</c> bounds a batched
	/// receipt surface, and this invocation is not one, so the only limit that applies here is
	/// <see cref="SyncProtocol.MaxHubMessageBytes"/>, enforced below on the real wire bytes before
	/// anything is parsed.
	///
	/// Every rule (what a scope authorizes, idempotence, a frozen archive updating private progress only,
	/// a terminal NotApplicable, how a Seen observation is timed) lives in
	/// <see cref="IMessageStatusService"/>. This method enforces the transport limit, hands the request
	/// over and answers strictly AFTER the commit - so a device that receives an answer knows the state it
	/// describes is durable.
	///
	/// The ONE thing it contributes to the Seen decision is this invocation's own
	/// <see cref="HubCallerContext.ConnectionId"/>: the physical connection is what makes an online clock
	/// probe usable evidence, and it must come from the hub context rather than from the request body,
	/// which a device could set to any value.
	/// </summary>
	[HubMethodName("sync-receipt")]
	public async Task<string?> SyncReceipt(string requestJson)
	{
		if (System.Text.Encoding.UTF8.GetByteCount(requestJson ?? string.Empty) > SyncProtocol.MaxHubMessageBytes)
		{
			// "Enforce actual complete wire sizes at send/receive" - refused before anything is parsed.
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		if (!SyncRequestJson.TryRead(requestJson, out ReceiptRequest? request))
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		// Disposed with this invocation: the status write owns a transaction on this scope's own
		// DbContext, so the scope must not outlive the answer it produced.
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;

		Services.Sync.Models.SyncResult<ReceiptAcceptance> result = await serviceProvider
			.GetRequiredService<IMessageStatusService>()
			.AcceptSyncReceiptAsync(user, request!, Context.ConnectionAborted, receiptConnectionId: Context.ConnectionId);

		if (result.Failure is SyncFailure failure)
		{
			if (failure.Code == SyncErrorCode.SessionExpired)
			{
				// The caller stopped being trusted while this invocation ran - same treatment as every
				// other mutating hub method. The failure is transient by contract, so the device keeps the
				// receipt queued.
				Context.Abort();
			}

			return WriteSync(failure);
		}

		if (result.Value!.QueuedForDelivery)
		{
			// This receipt queued an outbox row, so wake this replica's publisher instead of letting the
			// status change wait for the next poll. Latency only - the committed row is what makes it
			// deliverable, from any replica, after any crash.
			serviceProvider.GetRequiredService<IOutboxPublishSignal>().Notify();
		}

		return WriteSync(result.Value.Result);
	}

	[HubMethodName("sync-handshake")]
	public async Task<string?> SyncHandshake(string requestJson)
	{
		if (!SyncRequestJson.TryRead(requestJson, out SyncHandshakeRequest? request))
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		string? deviceRegistrationId = user.FindFirstValue(SessionClaimTypes.DeviceRegistrationId);
		if (deviceRegistrationId is null)
		{
			return WriteSync(new SyncFailure(SyncErrorCode.SessionExpired, null));
		}

		await Groups.AddToGroupAsync(Context.ConnectionId, DeliveryGroups.ForDevice(deviceRegistrationId));

		// Private device progress travels to the instance group alone.
		if (user.FindFirstValue(SessionClaimTypes.LocalInstanceId) is string handshakeInstanceId)
		{
			await Groups.AddToGroupAsync(Context.ConnectionId, DeliveryGroups.ForInstance(handshakeInstanceId));
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Services.Sync.Models.SyncResult<SyncHandshakeResponse> result = await scope.ServiceProvider
			.GetRequiredService<ISyncSessionService>()
			.HandshakeAsync(user, Context.ConnectionId, request!, Context.ConnectionAborted);

		return AnswerSync(result);
	}

	/// <summary>One bounded page of the fixed chat/member boundary set; the cursor comes from the handshake or from the previous page.</summary>
	// Named GetSyncBoundaryPage, not SyncBoundaryPage: a method whose name equals the contract type this
	// body uses would hide that type inside this class (same reason as ReportMessageReceipts above). The
	// wire name clients call is unchanged.
	[HubMethodName("sync-boundary-page")]
	public async Task<string?> GetSyncBoundaryPage(string requestJson)
	{
		if (!SyncRequestJson.TryRead(requestJson, out SyncBoundaryPageRequest? request))
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Services.Sync.Models.SyncResult<SyncBoundaryPage> result = await scope.ServiceProvider
			.GetRequiredService<ISyncSessionService>()
			.GetBoundaryPageAsync(user, request!, Context.ConnectionAborted);

		return AnswerSync(result);
	}

	/// <summary>One batch of a Resume/Acknowledge/Check exchange. The connection is this invocation's own, never the payload's claim about it.</summary>
	[HubMethodName("sync-exchange-positions")]
	public async Task<string?> SyncExchangePositions(string requestJson)
	{
		if (System.Text.Encoding.UTF8.GetByteCount(requestJson ?? string.Empty) > SyncProtocol.MaxHubMessageBytes)
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		if (!SyncRequestJson.TryRead(requestJson, out SyncPositionBatch? batch))
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Services.Sync.Models.SyncResult<SyncPositionBatchResult> result = await scope.ServiceProvider
			.GetRequiredService<ISyncSessionService>()
			.ExchangePositionsAsync(user, Context.ConnectionId, batch!, Context.ConnectionAborted);

		return AnswerSync(result);
	}

	/// <summary>
	/// This session's global readiness. Pull-based on purpose: readiness is derived from committed
	/// acknowledgements, so the device asks for it when it matters rather than depending on an event it
	/// might have missed - and a connection other than the one the session was fixed on is never ready.
	/// </summary>
	[HubMethodName("sync-readiness")]
	public async Task<string?> SyncReadinessState(string syncSessionId)
	{
		// The one v1 request that is a bare text, so no JSON reader refused it.
		if (syncSessionId?.Contains('\0') == true)
		{
			return WriteSync(new SyncFailure(SyncErrorCode.InvalidRequest, null));
		}

		ClaimsPrincipal? user = Context.User;
		if (user is null)
		{
			return null;
		}

		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		Services.Sync.Models.SyncResult<SyncReadiness> result = await scope.ServiceProvider
			.GetRequiredService<ISyncSessionService>()
			.GetReadinessAsync(user, Context.ConnectionId, syncSessionId, Context.ConnectionAborted);

		return AnswerSync(result);
	}

	/// <summary>
	/// The v1 answer or its failure, in the one encoding. A caller that stopped being trusted has its
	/// connection aborted as well - the same treatment every other v1 method gives.
	/// </summary>
	private string AnswerSync<T>(Services.Sync.Models.SyncResult<T> result) where T : class
	{
		if (result.Failure is SyncFailure failure)
		{
			if (failure.Code == SyncErrorCode.SessionExpired)
			{
				Context.Abort();
			}

			return WriteSync(failure);
		}

		return WriteSync(result.Value!);
	}

	/// <summary>The v1 JSON options, built once: the contract's own encoding, never the legacy resolver's.</summary>
	private static readonly System.Text.Json.JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	private static string WriteSync<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, SyncJson);

	/// <summary>The legacy chat id behind a v1 ChatId, or 0 when it names no legacy chat - which publishes nothing, because the mark list is then empty anyway.</summary>
	private static int LegacyChatIdOf(string? chatId) => int.TryParse(chatId, out int legacyChatId) ? legacyChatId : 0;

	/// <summary>
	/// Presence only. An open chat is not an observation of any message: Seen comes from the device's own
	/// receipt for a message that was really visible, and never from invisible mode.
	/// </summary>
	[HubMethodName("chat-entered")]
	public async Task ChatEntered(ChatEnteredEvent chatEnteredEvent)
	{
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;

		int chatId = chatEnteredEvent.ChatId;
		ClaimsPrincipal? user = Context.User;

		if (user == null)
			return;

		int receiverId = user.Id();

		// Same fresh-start boundary as every other surface: an excluded chat is not this context's
		// history, so this caller must not be registered as present in it.
		IAccountContextBoundary contextBoundary = serviceProvider.GetRequiredService<IAccountContextBoundary>();
		if (await contextBoundary.IsLegacyChatExcludedAsync(user, chatId, Context.ConnectionAborted))
		{
			return;
		}

		IChatAccessAuthority accessAuthority = serviceProvider.GetRequiredService<IChatAccessAuthority>();
		ChatAccess access = await accessAuthority.GetAsync(user, chatId, Context.ConnectionAborted);
		if (!access.CanSend)
		{
			return;
		}

		string? deviceRegistrationId = user.FindFirstValue(SessionClaimTypes.DeviceRegistrationId);
		if (deviceRegistrationId is not null)
		{
			await serviceProvider.GetRequiredService<IPresenceService>()
				.ChatEnteredAsync(receiverId, deviceRegistrationId, Context.ConnectionId, chatId);
		}
	}

	[HubMethodName("chat-exited")]
	public async Task ChatExited(ChatExitedEvent chatExitedEvent)
	{
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;
		ClaimsPrincipal? user = Context.User;

		if (user == null)
			return;

		string? deviceRegistrationId = user.FindFirstValue(SessionClaimTypes.DeviceRegistrationId);
		if (deviceRegistrationId is not null)
		{
			await serviceProvider.GetRequiredService<IPresenceService>()
				.ChatExitedAsync(user.Id(), deviceRegistrationId, Context.ConnectionId, chatExitedEvent.ChatId);
		}
	}

	[HubMethodName("message-status-update-received")]
	public async Task MessageStatusUpdateReceived(MessageStatusUpdateConfirmation messageStatusUpdateConfirmation)
	{
		await using AsyncServiceScope scope = serviceScopeFactory.CreateAsyncScope();
		IServiceProvider serviceProvider = scope.ServiceProvider;
		AppDbContext dbContext = serviceProvider.GetRequiredService<AppDbContext>();

		ClaimsPrincipal? user = Context.User;

		if (user == null)
			return;

		int authorId = user.Id();
		int chatId = messageStatusUpdateConfirmation.ChatId;

		if (await serviceProvider.GetRequiredService<IAccountContextBoundary>()
			.IsLegacyChatExcludedAsync(user, chatId, Context.ConnectionAborted))
		{
			return;
		}

		IChatAccessAuthority accessAuthority = serviceProvider.GetRequiredService<IChatAccessAuthority>();
		ISessionTrustChecker trustChecker = serviceProvider.GetRequiredService<ISessionTrustChecker>();

		TrustCheckResult trust = await TrustedMutation.RunAsync(dbContext, trustChecker, user, async () =>
		{
			ChatAccess access = await accessAuthority.LockChatAndAuthorizeAsync(user, chatId, Context.ConnectionAborted);
			if (!access.CanSend)
			{
				return;
			}

			// A status update is announced to the message's author alone, so only the author can confirm it.
			await dbContext.MessagesStatus
				.Where(ms => ms.Message.ChatId == chatId
					&& ms.Message.SenderId == authorId
					&& ms.Status == messageStatusUpdateConfirmation.Status
					&& !ms.StatusUpdateDeliveryConfirmed)
				.ExecuteUpdateAsync(set => set.SetProperty(ms => ms.StatusUpdateDeliveryConfirmed, true), Context.ConnectionAborted);
		}, Context.ConnectionAborted);

		if (!trust.IsTrusted)
		{
			Context.Abort();
		}
	}
}
