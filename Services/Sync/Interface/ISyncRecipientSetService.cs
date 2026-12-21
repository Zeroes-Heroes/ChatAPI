using System.Security.Claims;
using Services.Sync.Contracts;
using Services.Sync.Models;

namespace Services.Sync.Interface;

/// <summary>
/// The recipient set of one of the caller's own messages, for the stint the message's live delivery named.
/// It answers the live author delivery that left the set out (<see cref="MessageDelivery.RecipientSetOmitted"/>)
/// at any time, independent of the fixed boundaries of a sync session, so a message sent after the
/// handshake is answerable too. Anything that is not the caller's own message under that stint fails
/// InvalidRequest, alike for a foreign and a non-existent message.
/// </summary>
public interface ISyncRecipientSetService
{
	Task<SyncResult<MessageRecipientSet>> ReadAsync(ClaimsPrincipal caller, RecipientSetQuery query, CancellationToken ct = default);
}
