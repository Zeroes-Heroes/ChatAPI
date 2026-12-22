namespace Services.Rollout.Models;

/// <param name="Connections">Hub connections registered on this replica.</param>
/// <param name="Movable">How many of them a rebalance may move now (old enough).</param>
/// <param name="Draining">Whether this replica is draining.</param>
public sealed record ConnectionCount(int Connections, int Movable, bool Draining);
