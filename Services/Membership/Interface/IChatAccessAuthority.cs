using System.Security.Claims;
using Services.Membership.Models;

namespace Services.Membership.Interface;

public interface IChatAccessAuthority
{
	/// <summary>Access of the CALLER's own authenticated account context (never a user id alone).</summary>
	Task<ChatAccess> GetAsync(ClaimsPrincipal caller, int legacyChatId, CancellationToken ct = default);

	/// <summary>One round trip for a list surface; chats the caller cannot see at all are present with <see cref="ChatAccess.Denied"/>.</summary>
	Task<IReadOnlyDictionary<int, ChatAccess>> GetManyAsync(ClaimsPrincipal caller, IReadOnlyCollection<int> legacyChatIds, CancellationToken ct = default);

	Task<ChatAccess> LockChatAndAuthorizeAsync(ClaimsPrincipal caller, int legacyChatId, CancellationToken ct = default);

	Task<ChatAccess> GetForAccountAsync(string accountContextId, int legacyChatId, CancellationToken ct = default);

	/// <summary>
	/// <see cref="GetForAccountAsync"/> for a list surface, in one round trip; chats the account cannot see
	/// at all are present with <see cref="ChatAccess.Denied"/>.
	/// </summary>
	Task<IReadOnlyDictionary<int, ChatAccess>> GetManyForAccountAsync(
		string accountContextId, IReadOnlyCollection<int> legacyChatIds, CancellationToken ct = default);

	Task<IReadOnlyList<ChatParticipantAccess>> DescribeParticipantsAsync(int legacyChatId, CancellationToken ct = default);

	Task<IReadOnlyList<ChatParticipantAccess>> DescribeSupersededParticipantsAsync(int legacyChatId, CancellationToken ct = default);

	/// <summary>
	/// Of <paramref name="candidateLegacyUserIds"/>, those whose CURRENT account context is an active
	/// member of this chat - i.e. who may receive new content. Used for live fan-out, so a removed or
	/// departed member stops receiving new messages immediately while keeping their archive. Legacy ids
	/// are what SignalR addresses; the fresh-start boundary is applied by the caller, as before.
	/// </summary>
	Task<IReadOnlyList<int>> ActiveLegacyRecipientsAsync(int legacyChatId, IReadOnlyCollection<int> candidateLegacyUserIds, CancellationToken ct = default);
}
