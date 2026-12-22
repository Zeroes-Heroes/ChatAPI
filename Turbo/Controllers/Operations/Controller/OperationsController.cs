using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.Rollout.Interface;
using Services.Rollout.Models;
using Turbo.Controllers.Operations.Filters;

namespace Turbo.Controllers.Operations.Controller;

/// <summary>
/// This replica's connection count, drain and rebalance (docs/replicas-rollout.md), for the operator or
/// the deployment tooling. No user token: the operations secret is the only credential.
/// </summary>
[ApiController]
[AllowAnonymous]
[OperationsSecret]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("operations")]
public class OperationsController(IConnectionDrain drain) : ControllerBase
{
	public sealed record RebalanceRequest(int Count);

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
}
