using Services.Rollout.Models;
using WireContracts = Services.Sync.Contracts;

namespace Services.Rollout.Interface;

/// <summary>
/// Moves this replica's hub connections elsewhere: every connection first gets a <c>session-control</c>
/// notice and only then, once its running hub invocations have finished or <see cref="RolloutOptions.InvocationGraceMs"/>
/// has run out, is closed, so the client reconnects through the balancer instead of treating
/// the close as a failure. Portions of <see cref="RolloutOptions.PortionSize"/> keep the reconnects from
/// arriving all at once.
/// </summary>
public interface IConnectionDrain
{
	ConnectionCount Count();

	/// <summary>Stops readiness, waits <see cref="RolloutOptions.ReadinessGraceSeconds"/> and moves every local connection with <c>Draining</c> within <see cref="RolloutOptions.DrainSeconds"/>, including those registered meanwhile, then waits for the closed connections to finish sending. Shutdown runs this before the host stops.</summary>
	Task DrainReplicaAsync(CancellationToken ct = default);

	/// <summary>Starts <see cref="DrainReplicaAsync"/> in the background. False while another drain or rebalance is running.</summary>
	bool TryStartDrain(out int connections);

	/// <summary>Starts moving up to <paramref name="count"/> of the oldest connections that are at least <see cref="RolloutOptions.MinConnectionAgeSeconds"/> old, in the background. Readiness stays on. False while draining or while another operation is running.</summary>
	bool TryStartRebalance(int count, out int selected);

	/// <summary>Sends the notice to every local connection and closes none of them.</summary>
	Task NotifyAllAsync(WireContracts.SessionControlReason reason);
}
