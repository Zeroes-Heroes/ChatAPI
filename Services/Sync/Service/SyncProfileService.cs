using System.Security.Claims;
using Database.Context;
using Microsoft.EntityFrameworkCore;
using Services.Contacts.Interface;
using Services.Contacts.Models;
using Services.Sessions;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Models;

namespace Services.Sync.Service;

/// <summary>See <see cref="ISyncProfileService"/>.</summary>
public sealed class SyncProfileService(AppDbContext db, IProfileVisibility profiles) : ISyncProfileService
{
	public async Task<SyncResult<ProfilePage>> ResolveAsync(ClaimsPrincipal caller, ProfileQuery query, CancellationToken ct = default)
	{
		if (query?.AccountContextIds is null)
		{
			return SyncResult<ProfilePage>.Fail(SyncErrorCode.InvalidRequest);
		}

		if (query.ProtocolVersion != SyncProtocol.Version)
		{
			return SyncResult<ProfilePage>.Fail(SyncErrorCode.UnsupportedVersion);
		}

		IReadOnlyList<string> requested = query.AccountContextIds;
		if (requested.Count is 0 or > SyncProtocol.MaxPageItems
			|| requested.Any(id => !RestrictedAsciiId.IsValid(id))
			|| requested.Distinct(StringComparer.Ordinal).Count() != requested.Count)
		{
			return SyncResult<ProfilePage>.Fail(SyncErrorCode.InvalidRequest);
		}

		SyncCallerIdentity? identity = await SyncCallerIdentity.ResolveAsync(db, caller, ct);
		int? viewer = identity is null ? null : await db.SyncAccounts.AsNoTracking()
			.Where(a => a.Id == identity.AccountContextId && a.EndedAtUtc == null)
			.Select(a => (int?)a.LegacyUserId)
			.SingleOrDefaultAsync(ct);
		if (identity is null || viewer is null)
		{
			return SyncResult<ProfilePage>.Fail(SyncErrorCode.SessionExpired);
		}

		string[] ids = [.. requested];
		IQueryable<string> callerChats = db.SyncMemberships
			.Where(m => m.AccountId == identity.AccountContextId)
			.Select(m => m.ChatId);

		// Ended stints count on both sides: a removed member stays a recipient of its allowed old
		// messages, and a removed caller keeps its archive's participants.
		Dictionary<string, int> visible = (await db.SyncMemberships.AsNoTracking()
				.Where(m => ids.Contains(m.AccountId) && callerChats.Contains(m.ChatId))
				.Select(m => new { m.AccountId, m.Account.LegacyUserId })
				.Distinct()
				.ToListAsync(ct))
			.ToDictionary(m => m.AccountId, m => m.LegacyUserId, StringComparer.Ordinal);
		if (ids.Contains(identity.AccountContextId, StringComparer.Ordinal))
		{
			visible[identity.AccountContextId] = viewer.Value;
		}

		IReadOnlyDictionary<int, ProfileIdentity> resolved = visible.Count == 0
			? new Dictionary<int, ProfileIdentity>()
			: await profiles.ResolveAsync(viewer.Value, [.. visible.Values.Distinct()], ct);

		List<MemberProfile> answer = [];
		foreach (string id in requested)
		{
			ProfileIdentity profile = visible.TryGetValue(id, out int userId) && resolved.TryGetValue(userId, out ProfileIdentity? found)
				? found
				: ProfileIdentity.Unknown(0);
			answer.Add(new MemberProfile(id, profile.IsKnown, profile.Name, profile.Phone));
		}

		return SyncResult<ProfilePage>.Ok(new ProfilePage(answer));
	}
}
