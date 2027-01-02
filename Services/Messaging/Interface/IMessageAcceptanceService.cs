using System.Security.Claims;
using Services.Messaging.Models;
using Services.Sync.Contracts;
using Services.Utilities;

namespace Services.Messaging.Interface;

public interface IMessageAcceptanceService
{
	/// <summary>
	/// Accepts (or re-answers) one signed package. The failure side of the <see cref="Result{T}"/> means
	/// no operation could even be NAMED - a package that does not parse - which the caller reports as a
	/// transport-level failure rather than as an outcome of some operation; every other refusal is a
	/// well-formed <see cref="OperationResult"/> on the success side.
	/// </summary>
	Task<Result<AcceptanceOutcome>> AcceptAsync(ClaimsPrincipal caller, SendMessageRequest request, CancellationToken ct = default);

	/// <summary>
	/// The committed outcome of one of the CALLER'S OWN operations, or <see cref="UnknownOperation"/>
	/// when none is committed at this lookup's serialization point ("Unknown means no committed result at
	/// lookup's serialization point; an in-flight attempt may still commit"). Authenticates the session
	/// and checks that the queried identity is this device's own, and then consults the result -
	/// deliberately WITHOUT any membership check, per the contract's "After authenticating active
	/// session/device, consult the own operation result before checking current membership."
	/// </summary>
	Task<Result<AcceptanceOutcome>> QueryAsync(ClaimsPrincipal caller, OperationQuery query, CancellationToken ct = default);

	/// <summary>
	/// Ends one of the CALLER'S OWN operations whose outcome is not known: answers the committed result
	/// when there is one, otherwise commits a rejection for that identity, so a request still on its way can
	/// never be accepted. Serialized with <see cref="AcceptAsync"/> by the operation-identity lock,
	/// idempotent, and without any chat or membership check, so the answer says nothing about the chat.
	/// </summary>
	Task<Result<AcceptanceOutcome>> CancelAsync(ClaimsPrincipal caller, OperationQuery query, CancellationToken ct = default);
}
