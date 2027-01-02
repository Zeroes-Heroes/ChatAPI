using Services.Delivery.Models;

namespace Services.Delivery.Interface;

public interface ILiveDeliveryService
{
	Task<DeliveryOutcome> DeliverAsync(DeliveryTask task, CancellationToken ct = default);
}

/// <summary>
/// Wakes the publisher loop on the replica that just accepted a message, so live delivery does not wait
/// for the next poll. Latency only: a missed signal (another replica, a crash, a restart) costs at most
/// one <see cref="DeliveryOptions.PollSeconds"/>, because the outbox row itself is what makes the task
/// recoverable.
/// </summary>
public interface IOutboxPublishSignal
{
	void Notify();

	/// <summary>Waits for a signal, returning false when <paramref name="timeout"/> elapsed first.</summary>
	Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct);
}
