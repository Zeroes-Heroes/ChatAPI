using Database.Context;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;

namespace Services.Sync.Service;

/// <summary>
/// The start positions the change journal still knows for stints whose own row has none
/// (<c>SyncMembershipEntity.StartedAtChangeSequence</c>). Keyed by the time of the addition: everyone added
/// by one change carries the same time and shares its first position.
/// </summary>
internal static class UnrecordedMembershipStarts
{
	public static async Task<IReadOnlyDictionary<DateTime, long?>> ReadAsync(AppDbContext db, string chatId, CancellationToken ct) =>
		await db.SyncChatChanges.AsNoTracking()
			.Where(c => c.ChatId == chatId
				&& c.Kind == SyncChangeKind.MembershipEvent
				&& c.MembershipEventKind == SyncMembershipEventKind.Added
				&& db.SyncMemberships.Any(m =>
					m.ChatId == chatId && m.StartedAtChangeSequence == null && m.CreatedAtUtc == c.OccurredAtUtc))
			.GroupBy(c => c.OccurredAtUtc)
			.Select(g => new { At = g.Key, Start = (long?)g.Min(c => c.ChangeSequence) })
			.ToDictionaryAsync(g => g.At, g => g.Start, ct);
}
