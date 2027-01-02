namespace Database.Enums.Sync;

public enum SyncSharedHistoryPeriod
{
	/// <summary>No previous history. The stint may read only what is created from its own add onwards.</summary>
	None = 0,

	/// <summary>The last 24 hours before the add.</summary>
	Last24Hours = 1,

	/// <summary>Ten days back from the add.</summary>
	LastTenDays = 2,

	/// <summary>From midnight at the supplied fixed UTC offset to the add, at most 24 hours.</summary>
	CurrentCalendarDay = 3
}
