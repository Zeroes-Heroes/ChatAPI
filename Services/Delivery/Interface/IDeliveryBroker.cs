using Services.Delivery.Models;

namespace Services.Delivery.Interface;

public interface IDeliveryBroker
{
	Task PublishAsync(DeliveryTask task, CancellationToken ct = default);

	Task RunConsumerAsync(Func<DeliveryTask, CancellationToken, Task<bool>> handler, CancellationToken ct);

	/// <summary>True while <see cref="RunConsumerAsync"/> is consuming over a live connection.</summary>
	bool IsConsumerConnected { get; }
}
