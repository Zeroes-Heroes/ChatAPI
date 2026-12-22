using Services.Presence.Models;
using Services.Sessions.Models;

namespace Services.Presence.Interface
{
	/// <summary>
	/// Presence per legacy user, device registration and SignalR connection, each entry with an expiry
	/// that the owning replica renews while the connection is live. Writes never throw: a store failure
	/// is logged and healed by the next renewal. Reads report <see cref="PresenceState.Unavailable"/>
	/// instead of guessing.
	/// </summary>
	public interface IPresenceService
	{
		/// <summary>Raised when the store connection comes back after a failure; entries written or expired meanwhile may be missing until renewed.</summary>
		event Action? StoreReconnected;

		Task ConnectionOpenedAsync(LiveSessionConnection connection);

		/// <summary>Removes only this connection's entry and its open-chat record.</summary>
		Task ConnectionClosedAsync(int userId, string deviceRegistrationId, string connectionId);

		Task RenewAsync(IReadOnlyCollection<LiveSessionConnection> connections);

		Task ChatEnteredAsync(int userId, string deviceRegistrationId, string connectionId, int chatId);

		/// <summary>Clears the connection's open-chat record only when it still names <paramref name="chatId"/>.</summary>
		Task ChatExitedAsync(int userId, string deviceRegistrationId, string connectionId, int chatId);

		/// <summary><see cref="PresenceState.Online"/> when at least one unexpired connection of the user exists.</summary>
		Task<IReadOnlyDictionary<int, PresenceState>> GetRecipientPresenceAsync(IReadOnlyCollection<int> userIds, int? skipUserId = null);

		/// <summary><see cref="PresenceState.Online"/> when at least one unexpired connection of the user has the chat open.</summary>
		Task<PresenceState> GetChatPresenceAsync(int userId, int chatId);
	}
}
