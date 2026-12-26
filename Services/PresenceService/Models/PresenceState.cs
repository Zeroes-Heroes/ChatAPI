namespace Services.Presence.Models
{
	public enum PresenceState
	{
		Offline,
		Online,

		/// <summary>The presence store could not answer; the caller must not treat this as offline.</summary>
		Unavailable,
	}
}
