using System.Security.Claims;
using Services.History.Models;
using Services.Utilities;

namespace Services.History.Interface;

public interface IChatHistoryService
{
	/// <summary>
	/// One bounded page of permitted history, newest first. <paramref name="beforeMessageId"/> is the
	/// previous page's <see cref="ChatHistoryPage.NextBeforeMessageId"/>; null starts at the newest.
	/// With <paramref name="missingOnThisDeviceOnly"/> the page skips archived messages this SQLite copy
	/// has already confirmed storing, which is what lets an interrupted archive restore resume instead
	/// of starting over.
	/// </summary>
	Task<Result<ChatHistoryPage>> ReadAsync(
		ClaimsPrincipal caller, int legacyChatId, int? beforeMessageId, int limit, bool missingOnThisDeviceOnly, CancellationToken ct = default);

	Task<Result<ArchiveStoreResult>> ConfirmArchiveStoredAsync(
		ClaimsPrincipal caller, int legacyChatId, IReadOnlyCollection<int> legacyMessageIds, CancellationToken ct = default);
}
