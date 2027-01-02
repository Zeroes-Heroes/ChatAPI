using System.Data.Common;
using Database.Enums;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Services.Presence.Interface;
using Services.Presence.Models;
using Services.Push.Interface;
using Services.Push.Models;
using Services.Sessions.Models;

namespace MembershipTests;

internal sealed record SentPush(OperatingSystemType Platform, string Token, PushMessage Message);

/// <summary>Stands in for APNs/FCM: records every send and answers per token.</summary>
internal sealed class RecordingPushSender : IPushSender
{
	public List<SentPush> Sent { get; } = [];

	public Dictionary<string, PushSendResult> Results { get; } = [];

	/// <summary>Runs after each recorded send, while the dispatcher is still waiting on it.</summary>
	public Func<Task>? AfterSend { get; set; }

	public async Task<PushSendResult> SendAsync(OperatingSystemType platform, string token, PushMessage message, CancellationToken ct = default)
	{
		lock (Sent)
		{
			Sent.Add(new SentPush(platform, token, message));
		}

		if (AfterSend is not null)
		{
			await AfterSend();
		}

		return Results.GetValueOrDefault(token, PushSendResult.Sent);
	}

	public SentPush[] To(string token) => [.. Sent.Where(s => s.Token == token)];
}

/// <summary>Presence by legacy user; everyone not listed is offline.</summary>
internal sealed class FakePushPresence : IPresenceService
{
	public Dictionary<int, PresenceState> States { get; } = [];

	public event Action? StoreReconnected { add { } remove { } }

	public Task ConnectionOpenedAsync(LiveSessionConnection connection) => Task.CompletedTask;

	public Task ConnectionClosedAsync(int userId, string deviceRegistrationId, string connectionId) => Task.CompletedTask;

	public Task RenewAsync(IReadOnlyCollection<LiveSessionConnection> connections) => Task.CompletedTask;

	public Task ChatEnteredAsync(int userId, string deviceRegistrationId, string connectionId, int chatId) => Task.CompletedTask;

	public Task ChatExitedAsync(int userId, string deviceRegistrationId, string connectionId, int chatId) => Task.CompletedTask;

	public Task<IReadOnlyDictionary<int, PresenceState>> GetRecipientPresenceAsync(IReadOnlyCollection<int> userIds, int? skipUserId = null) =>
		Task.FromResult<IReadOnlyDictionary<int, PresenceState>>(userIds
			.Where(id => id != skipUserId)
			.Distinct()
			.ToDictionary(id => id, id => States.GetValueOrDefault(id, PresenceState.Offline)));

	public Task<PresenceState> GetChatPresenceAsync(int userId, int chatId) => Task.FromResult(PresenceState.Offline);
}

/// <summary>Fails the caller right after its transaction has committed, as a crash between the commit and any later step would.</summary>
internal sealed class ThrowAfterCommitInterceptor : DbTransactionInterceptor
{
	public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
		throw new InvalidOperationException("Crashed right after the commit.");
}
