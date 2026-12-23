namespace Database.Enums.Sync;

public enum SyncPushOutcome
{
	Sent = 1,
	Online = 2,
	Seen = 3,
	NoRights = 4,
	NoEnabledDevice = 5,

	/// <summary>Shown on at least one device while another one failed: still retried automatically, never after a manual release.</summary>
	SentToSome = 6,
}
