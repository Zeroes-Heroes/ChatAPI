using Services.Presence.Interface;
using Services.Presence.Models;
using Services.Sessions.Models;

namespace SessionTests;

internal sealed class FakePresenceService : IPresenceService
{
	public readonly List<string[]> Renewals = [];
	public readonly List<string> Closed = [];
	public readonly Dictionary<int, PresenceState> States = [];
	public Exception? RenewFailure;
	public Action? DuringRenew;
	public Task? RenewBlock;
	public Task? CloseBlock;

	public event Action? StoreReconnected;

	public void RaiseStoreReconnected() => StoreReconnected?.Invoke();

	public Task ConnectionOpenedAsync(LiveSessionConnection connection) => Task.CompletedTask;

	public Task ConnectionClosedAsync(int userId, string deviceRegistrationId, string connectionId)
	{
		lock (Closed)
		{
			Closed.Add(connectionId);
		}
		return CloseBlock ?? Task.CompletedTask;
	}

	public Task RenewAsync(IReadOnlyCollection<LiveSessionConnection> connections)
	{
		if (RenewFailure is not null)
		{
			throw RenewFailure;
		}

		Renewals.Add([.. connections.Select(c => c.ConnectionId)]);
		DuringRenew?.Invoke();
		return RenewBlock ?? Task.CompletedTask;
	}

	public Task ChatEnteredAsync(int userId, string deviceRegistrationId, string connectionId, int chatId) => Task.CompletedTask;

	public Task ChatExitedAsync(int userId, string deviceRegistrationId, string connectionId, int chatId) => Task.CompletedTask;

	public Task<IReadOnlyDictionary<int, PresenceState>> GetRecipientPresenceAsync(IReadOnlyCollection<int> userIds, int? skipUserId = null) =>
		Task.FromResult<IReadOnlyDictionary<int, PresenceState>>(userIds
			.Where(id => id != skipUserId)
			.Distinct()
			.ToDictionary(id => id, id => States.GetValueOrDefault(id, PresenceState.Offline)));

	public Task<PresenceState> GetChatPresenceAsync(int userId, int chatId) => Task.FromResult(PresenceState.Offline);
}
