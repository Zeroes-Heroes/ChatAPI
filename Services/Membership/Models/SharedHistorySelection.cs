using Database.Enums.Sync;

namespace Services.Membership.Models;

/// <summary>
/// What an adder chose to share, and the one place the chosen option becomes an actual instant.
///
/// The server resolves the boundary once, at the add, using its own clock and the supplied offset.
/// </summary>
/// <param name="Period">The option the adder chose.</param>
/// <param name="TimeZoneOffsetMinutes">
/// The adder's current offset east of UTC, in minutes - only <see cref="SyncSharedHistoryPeriod.CurrentCalendarDay"/>
/// uses it. The server clamps the offset to ±14 hours.
/// </param>
public sealed record SharedHistorySelection(SyncSharedHistoryPeriod Period, int TimeZoneOffsetMinutes)
{
	/// <summary>Stage 07's behaviour, and what an omitted selection means: the member starts with no previous history.</summary>
	public static readonly SharedHistorySelection None = new(SyncSharedHistoryPeriod.None, 0);

	private const int MaxOffsetMinutes = 14 * 60;

	/// <summary>
	/// The inclusive start of the shared period, or null for <see cref="SyncSharedHistoryPeriod.None"/>
	/// (and for an unrecognized value, which is treated as None - sharing nothing is the safe reading of
	/// an option this server does not know). The upper bound is always the add itself.
	/// </summary>
	public DateTime? ResolveFromUtc(DateTime nowUtc) => Period switch
	{
		SyncSharedHistoryPeriod.Last24Hours => nowUtc.AddHours(-24),
		SyncSharedHistoryPeriod.LastTenDays => nowUtc.AddDays(-10),
		SyncSharedHistoryPeriod.CurrentCalendarDay => CurrentCalendarDayStart(nowUtc),
		_ => null,
	};

	/// <summary>
	/// Midnight at the fixed offset supplied for the add. The offset carries no daylight-saving
	/// history, so the shared interval cannot exceed 24 hours.
	/// </summary>
	private DateTime CurrentCalendarDayStart(DateTime nowUtc)
	{
		int offset = Math.Clamp(TimeZoneOffsetMinutes, -MaxOffsetMinutes, MaxOffsetMinutes);
		DateTime localNow = nowUtc.AddMinutes(offset);
		DateTime localMidnight = localNow.Date;
		DateTime startUtc = localMidnight.AddMinutes(-offset);

		DateTime earliest = nowUtc.AddHours(-24);
		return startUtc < earliest ? earliest : (startUtc > nowUtc ? nowUtc : startUtc);
	}
}
