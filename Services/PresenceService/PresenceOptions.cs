namespace Services.Presence
{
	/// <summary>Bound from the "Presence" configuration section (env vars <c>Presence__KeyPrefix</c>, <c>Presence__TtlSeconds</c>).</summary>
	public sealed class PresenceOptions
	{
		public string KeyPrefix { get; set; } = "presence:";

		/// <summary>How long a connection stays present without renewal. Renewal runs every SessionMaintenanceHostedService tick (15 s), so this must stay several ticks longer.</summary>
		public int TtlSeconds { get; set; } = 60;
	}
}
