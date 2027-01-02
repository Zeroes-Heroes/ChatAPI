using System.Security.Claims;
using Services.Membership.Models;
using Services.Utilities;

namespace Services.Membership.Interface;

public interface IChatMembershipService
{
	Task LockMembershipAccountsAsync(int? legacyChatId, int[] additions, CancellationToken ct);

	/// <summary>
	/// Creation rules that must hold at the moment of the insert, not merely when the request arrived:
	/// no existing chat already has exactly this active participant set (regardless of its name), and
	/// nobody being invited has blocked the creator. Called by
	/// <see cref="Services.Chat.Interface.IChatService.CreateChat"/> INSIDE its own transaction, just
	/// before the legacy chat row is inserted; it takes a transaction-scoped advisory lock derived from
	/// the participant set, so two concurrent creations of the same set cannot both pass.
	/// </summary>
	/// <exception cref="DuplicateChatMemberSetException">A chat with exactly this active participant set already exists.</exception>
	/// <exception cref="ChatMembershipForbiddenException">A participant has blocked the creator.</exception>
	/// <exception cref="InvalidOperationException">No explicit transaction is open on the shared DbContext.</exception>
	Task GuardChatCreationAsync(int creatorLegacyUserId, IReadOnlyCollection<int> memberLegacyUserIds, CancellationToken ct = default);

	/// <summary>
	/// Projects a just-inserted legacy chat into the sync model: the chat with its kind (exactly two
	/// participants = Direct, more = Group), its sequence counter, one active stint per participant with
	/// full history of this chat, the chat-change journal entries and each participant's catalog entry.
	/// Called inside the same transaction as the legacy insert, so the chat and its membership commit
	/// together or not at all.
	/// </summary>
	Task ProjectCreatedChatAsync(int legacyChatId, string? chatName, IReadOnlyCollection<int> memberLegacyUserIds, CancellationToken ct = default);

	Task EnsureProjectedAsync(int legacyChatId, CancellationToken ct = default);

	Task<Result<ChatMembershipChange>> AddMembersAsync(ClaimsPrincipal actingUser, int legacyChatId, IReadOnlyCollection<int> targetLegacyUserIds, SharedHistorySelection? sharedHistory = null, CancellationToken ct = default);

	Task<Result<ChatMembershipChange>> RemoveMemberAsync(ClaimsPrincipal actingUser, int legacyChatId, int targetLegacyUserId, CancellationToken ct = default);

	/// <summary>Leaves a group voluntarily; recorded distinguishably from a removal so even a freshly restored device can tell the two apart.</summary>
	Task<Result<ChatMembershipChange>> LeaveAsync(ClaimsPrincipal actingUser, int legacyChatId, CancellationToken ct = default);

	Task<IReadOnlyDictionary<int, ChatMembershipView>> DescribeAsync(ClaimsPrincipal caller, IReadOnlyCollection<int> legacyChatIds, CancellationToken ct = default);
}

/// <param name="MemberLegacyUserIds">Who this caller may see as participants - frozen stints see the composition as of their own removal, never later changes.</param>
public sealed record ChatMembershipView(bool IsGroup, bool IsArchived, IReadOnlyList<int> MemberLegacyUserIds);
