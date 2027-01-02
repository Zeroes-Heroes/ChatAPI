using System.Security.Claims;
using Database.Entities.Sync;
using Services.Authorship.Interface;
using Services.Authorship.Models;
using Services.Extensions;
using Services.Membership.Models;
using Services.Sessions;

namespace Services.Authorship.Service;

/// <summary>See <see cref="IMessageAuthorshipAuthority"/> for the three conditions and why they are these three.</summary>
public sealed class MessageAuthorshipAuthority : IMessageAuthorshipAuthority
{
	public IReadOnlySet<int> RevisableByAuthor(
		ClaimsPrincipal caller, ChatAccess access, IReadOnlyCollection<AuthoredMessage> messages)
	{
		HashSet<int> revisable = [];
		if (messages.Count == 0)
		{
			return revisable;
		}

		string? accountContextId = caller.FindFirstValue(SessionClaimTypes.AccountContextId);
		string? deviceRegistrationId = caller.FindFirstValue(SessionClaimTypes.DeviceRegistrationId);
		if (string.IsNullOrEmpty(accountContextId) || string.IsNullOrEmpty(deviceRegistrationId))
		{
			return revisable;
		}

		int authorLegacyUserId = caller.Id();

		foreach (AuthoredMessage message in messages)
		{
			if (message.SenderLegacyUserId == authorLegacyUserId && access.PermitsMessageAt(message.CreatedAtUtc))
			{
				revisable.Add(message.MessageId);
			}
		}

		return revisable;
	}

	public bool RevisableByAuthor(string accountContextId, SyncMessageEntity deliveredMessage) =>
		string.Equals(deliveredMessage.SenderAccountId, accountContextId, StringComparison.Ordinal);
}
