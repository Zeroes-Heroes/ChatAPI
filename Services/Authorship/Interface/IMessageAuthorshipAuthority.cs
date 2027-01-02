using System.Security.Claims;
using Database.Entities.Sync;
using Services.Authorship.Models;
using Services.Membership.Models;

namespace Services.Authorship.Interface;

public interface IMessageAuthorshipAuthority
{
	/// <summary>
	/// Of <paramref name="messages"/> (already authorized for reading by <paramref name="access"/>), the
	/// ids this caller holds author rights over.
	/// </summary>
	IReadOnlySet<int> RevisableByAuthor(ClaimsPrincipal caller, ChatAccess access, IReadOnlyCollection<AuthoredMessage> messages);

	/// <summary>
	/// The same answer for a v1 message about to be delivered to a trusted device of
	/// <paramref name="accountContextId"/>. The delivery itself has already established the device's trust
	/// and, through the stint's own grants (a frozen archive's included), the access to this message.
	/// </summary>
	bool RevisableByAuthor(string accountContextId, SyncMessageEntity deliveredMessage);
}
