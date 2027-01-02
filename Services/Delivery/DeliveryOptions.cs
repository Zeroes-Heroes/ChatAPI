namespace Services.Delivery;

public sealed class DeliveryOptions
{
	/// <summary>AMQP URI of the shared RabbitMQ, e.g. <c>amqp://user:secret@rabbitmq:5672/</c>. Null/empty disables the delivery workers.</summary>
	public string? ConnectionUri { get; set; }

	/// <summary>Durable direct exchange every delivery task is published to.</summary>
	public string Exchange { get; set; } = "chat.delivery";

	/// <summary>The shared live-delivery queue every replica competes on. Push does not use the broker: its durable queue is <c>SyncPushTasks</c> (docs/push.md).</summary>
	public string LiveQueue { get; set; } = "chat.delivery.live";

	/// <summary>Routing key binding <see cref="LiveQueue"/> to <see cref="Exchange"/>; a publish that routes nowhere fails rather than being confirmed.</summary>
	public string LiveRoutingKey { get; set; } = "live";

	public int ClaimBatchSize { get; set; } = 50;

	/// <summary>How long a claimed row stays owned by its publisher. A publisher that dies mid-batch loses its rows after this, and another replica re-claims them.</summary>
	public int LeaseSeconds { get; set; } = 60;

	/// <summary>Upper bound on how long the publisher sleeps when nothing signalled it. Latency comes from the in-process signal; this poll is what makes another replica's rows and a crashed publisher's lease recoverable.</summary>
	public int PollSeconds { get; set; } = 5;

	/// <summary>First retry delay after a transient failure; doubled per attempt up to <see cref="RetryMaxSeconds"/>.</summary>
	public int RetryBaseSeconds { get; set; } = 2;

	public int RetryMaxSeconds { get; set; } = 300;

	public int MaxAttempts { get; set; } = 12;

	/// <summary>Unacknowledged broker messages one consumer may hold at a time.</summary>
	public ushort PrefetchCount { get; set; } = 20;

	public bool IsConfigured => !string.IsNullOrWhiteSpace(ConnectionUri);
}
