namespace Services.Membership.Models;

/// <summary>What a given account context may do with a given chat right now.</summary>
public enum ChatAccessState
{
	/// <summary>No membership stint, ever - or a stint belonging to a superseded account context.</summary>
	None = 0,

	Active = 1,

	/// <summary>Only ended stints: read-only archive of what each stint permitted. Also what every member of a group with zero active members has.</summary>
	Frozen = 2,
}

public sealed record LegacyHistoryWindow(DateTime? FromUtc, DateTime? ThroughUtc, string? MembershipId = null, bool IsFrozen = false)
{
	public bool Contains(DateTime createdAtUtc) =>
		(FromUtc is null || createdAtUtc >= FromUtc) && (ThroughUtc is null || createdAtUtc <= ThroughUtc);

	public (DateTime From, DateTime Through)? ClipTo(DateTime fromUtc, DateTime throughUtc)
	{
		DateTime from = FromUtc is null || FromUtc < fromUtc ? fromUtc : FromUtc.Value;
		DateTime through = ThroughUtc is null || ThroughUtc > throughUtc ? throughUtc : ThroughUtc.Value;

		return through < from ? null : (from, through);
	}
}

/// <summary>
/// One permitted range of v1 messages, read from
/// <see cref="Database.Entities.Sync.SyncMembershipHistoryGrantEntity"/>. Acceptance and every membership
/// change take their positions under the same chat lock, so a range orders a message against a removal
/// even when the two were stamped by different clocks.
/// </summary>
/// <param name="Through">Null means "and everything that is still to come".</param>
/// <param name="MembershipId">Null only for the unprojected-legacy-chat fallback.</param>
/// <param name="IsFrozen">Whether the owning stint has ended, as on <see cref="LegacyHistoryWindow"/>.</param>
public sealed record MessageSequenceRange(long From, long? Through, string? MembershipId = null, bool IsFrozen = false)
{
	public bool Contains(long messageSequence) =>
		messageSequence >= From && (Through is null || messageSequence <= Through);
}

public sealed record ChatAccess(
	ChatAccessState State, IReadOnlyList<LegacyHistoryWindow> Windows, IReadOnlyList<MessageSequenceRange> Ranges,
	bool PersonalCorrespondenceSuspended = false)
{
	public static readonly ChatAccess Denied = new(ChatAccessState.None, [], []);

	public static readonly ChatAccess UnboundedActive = new(
		ChatAccessState.Active, [new LegacyHistoryWindow(null, null)], [new MessageSequenceRange(1, null)]);

	/// <summary>
	/// An ACTIVE stint: may act in this chat at all - mark Seen, register presence, be acknowledged.
	/// False for a frozen (read-only archive) stint. Deliberately NOT affected by a personal block: the
	/// status traffic of the messages that already exist must continue
	/// (<see cref="CanSendNewMessages"/> is the gate for creating new ones).
	/// </summary>
	public bool CanSend => State == ChatAccessState.Active;

	/// <summary>
	/// May create NEW content here: an active stint whose personal correspondence is not suspended. This
	/// is the only gate that a block/removal closes.
	/// </summary>
	public bool CanSendNewMessages => CanSend && !PersonalCorrespondenceSuspended;

	/// <summary>May read something in this chat - current content or just a frozen archive.</summary>
	public bool CanRead => State != ChatAccessState.None;

	/// <summary>
	/// The per-message gate for a LEGACY message: whether this caller may receive/acknowledge the one
	/// created at <paramref name="createdAtUtc"/>. A v1 message is asked about by
	/// <see cref="PermitsSequence"/>.
	/// A member added later never reaches back before their own window, and a removed member never
	/// reaches past the moment of their removal.
	/// </summary>
	public bool PermitsMessageAt(DateTime createdAtUtc) => WindowAt(createdAtUtc) is not null;

	public LegacyHistoryWindow? WindowAt(DateTime createdAtUtc)
	{
		LegacyHistoryWindow? best = null;
		for (int i = 0; i < Windows.Count; i++)
		{
			LegacyHistoryWindow window = Windows[i];
			if (!window.Contains(createdAtUtc))
			{
				continue;
			}

			if (best is null
				|| (best.IsFrozen && !window.IsFrozen)
				|| (best.IsFrozen == window.IsFrozen && (window.FromUtc ?? DateTime.MinValue) > (best.FromUtc ?? DateTime.MinValue)))
			{
				best = window;
			}
		}

		return best;
	}

	/// <summary>The per-message gate for a v1 message and its key.</summary>
	public bool PermitsSequence(long messageSequence) => RangeAt(messageSequence) is not null;

	/// <summary>
	/// <see cref="WindowAt"/> for a v1 message: a still-open stint's range wins over a frozen one, then the
	/// latest-starting, then the most recent stint - <see cref="Ranges"/> lists stints oldest first.
	/// </summary>
	public MessageSequenceRange? RangeAt(long messageSequence)
	{
		MessageSequenceRange? best = null;
		foreach (MessageSequenceRange range in Ranges.Where(r => r.Contains(messageSequence)))
		{
			if (best is null
				|| (best.IsFrozen && !range.IsFrozen)
				|| (best.IsFrozen == range.IsFrozen && range.From >= best.From))
			{
				best = range;
			}
		}

		return best;
	}
}

public sealed record ChatParticipantAccess(int LegacyUserId, string? AccountContextId, ChatAccess Access);
