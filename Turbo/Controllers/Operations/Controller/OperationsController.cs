using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.Delivery.Interface;
using Services.Keys.Interface;
using Services.Push.Interface;
using Services.Rollout.Interface;
using Services.Rollout.Models;
using Turbo.Controllers.Operations.Filters;

namespace Turbo.Controllers.Operations.Controller;

/// <summary>
/// This replica's connection count, drain and rebalance, the release of failed delivery tasks and the
/// move of protected records to a new master secret (docs/replicas-rollout.md), for the operator or the deployment tooling. No user token: the operations secret is the only credential.
/// </summary>
[ApiController]
[AllowAnonymous]
[OperationsSecret]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("operations")]
public class OperationsController(IConnectionDrain drain) : ControllerBase
{
	public sealed record RebalanceRequest(int Count);

	public sealed record ReleaseRequest(int Count);

	public sealed record RewrapRequest(string MasterKeyVersion, int Count);

	[HttpGet("connections")]
	public ConnectionCount Connections() => drain.Count();

	/// <summary>Readiness off, then every local connection moved. The replica keeps running and stays out of rotation until it is restarted.</summary>
	[HttpPost("drain")]
	public IActionResult Drain() =>
		drain.TryStartDrain(out int connections) ? Accepted(new { connections }) : Conflict();

	/// <summary>Moves up to <see cref="RebalanceRequest.Count"/> of this replica's oldest connections; readiness stays on.</summary>
	[HttpPost("rebalance")]
	public IActionResult Rebalance(RebalanceRequest request)
	{
		if (request.Count < 1)
		{
			return BadRequest();
		}

		return drain.TryStartRebalance(request.Count, out int selected) ? Accepted(new { selected }) : Conflict();
	}

	/// <summary>Live deliveries kept as Failed, from every replica, get a fresh set of attempts, oldest first.</summary>
	[HttpPost("outbox/release")]
	public async Task<IActionResult> ReleaseOutbox(ReleaseRequest request, [FromServices] IOutboxStore outbox, CancellationToken ct) =>
		request.Count < 1 ? BadRequest() : Ok(new { released = await outbox.ReleaseFailedAsync(request.Count, ct) });

	/// <summary>The same for push tasks.</summary>
	[HttpPost("push/release")]
	public async Task<IActionResult> ReleasePush(ReleaseRequest request, [FromServices] IPushTaskStore tasks, CancellationToken ct) =>
		request.Count < 1 ? BadRequest() : Ok(new { released = await tasks.ReleaseFailedAsync(request.Count, ct) });

	/// <summary>
	/// Moves up to <see cref="RewrapRequest.Count"/> records to the current master secret. The caller names
	/// the version it expects: a replica still configured with another one would move records back.
	/// </summary>
	[HttpPost("keys/rewrap")]
	public async Task<IActionResult> RewrapKeys(
		RewrapRequest request, [FromServices] IMasterSecretProvider masterSecrets, [FromServices] IMasterSecretRewrap rewrap, CancellationToken ct)
	{
		if (request.Count is < 1 or > IMasterSecretRewrap.MaxPerCall)
		{
			return BadRequest();
		}

		return string.Equals(request.MasterKeyVersion, masterSecrets.CurrentVersion, StringComparison.Ordinal)
			? Ok(await rewrap.RewrapAsync(request.Count, ct))
			: Conflict();
	}
}
