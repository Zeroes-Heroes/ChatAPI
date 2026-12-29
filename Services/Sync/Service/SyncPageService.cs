using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Services.Keys;
using Services.Membership.Interface;
using Services.Membership.Models;
using Services.Sync.Contracts;
using Services.Sync.Interface;
using Services.Sync.Models;
using static Services.Sync.Service.SyncWire;

namespace Services.Sync.Service;

/// <summary>See <see cref="ISyncPageService"/>.</summary>
public sealed class SyncPageService(
	AppDbContext db,
	IChatAccessAuthority authority,
	ISyncCursorStore cursors,
	SyncProjection projection,
	TimeProvider timeProvider,
	ILogger<SyncPageService> logger) : ISyncPageService
{
	private static readonly JsonSerializerOptions SyncJson = SyncProtocol.CreateJsonOptions();

	/// <summary>
	/// One position of an enumeration: a message with the statuses reported alongside it, one journal change,
	/// or one closing change of a history. A page takes it whole. Only a message with more statuses than a
	/// page holds has <paramref name="Keys"/>: one ascending, stable key per change, and a page may end
	/// between two different ones.
	/// </summary>
	private sealed record PageGroup(long Position, IReadOnlyList<SyncChange> Changes, IReadOnlyList<long>? Keys = null);

	/// <summary>
	/// The groups one page answers. <paramref name="CutAfterKey"/> is set when the only group is cut, and
	/// <paramref name="Complete"/> when nothing of the enumeration follows.
	/// </summary>
	private sealed record PageCut(IReadOnlyList<PageGroup> Groups, bool Complete, long? CutAfterKey = null)
	{
		public List<SyncChange> Changes => [.. Groups.SelectMany(g => g.Changes)];
	}

	public async Task<SyncResult<SyncPage>> ReadCatalogAsync(
		ClaimsPrincipal caller, SyncPageRequest request, CancellationToken ct = default)
	{
		PageContext context = await OpenAsync(caller, request, SyncCursorSurface.Catalog, ct);
		if (context.Failure is SyncErrorCode failure)
		{
			return SyncResult<SyncPage>.Fail(failure);
		}

		SyncSessionEntity session = context.Session!;
		if (context.Scope is not null)
		{
			// The catalog is the account's own stream and carries no chat scope.
			return SyncResult<SyncPage>.Fail(SyncErrorCode.InvalidRequest);
		}

		// A continuation may name a boundary ordinal, so compare the upload on every page.
		// Each membership adds a journal entry, so the last zero-based ordinal is below the
		// journal bound and PageAsync rejects a cursor from the other enumeration.
		if (session.Mode == SyncSessionMode.Delta)
		{
			PageBounds bounds = CatalogDeltaBounds(session);
			if (await PruneGuardAsync(context, bounds.First, ct) is null)
			{
				return await PageAsync(context, CatalogDeltaAsync, bounds, ct);
			}
		}

		return await PageAsync(context with { FullCatalogThrough = session.CatalogThroughSequence },
			CatalogFullAsync, FullCatalogBounds(session), ct);
	}

	public async Task<SyncResult<SyncPage>> ReadHistoryAsync(
		ClaimsPrincipal caller, SyncPageRequest request, CancellationToken ct = default)
	{
		PageContext context = await OpenAsync(caller, request, SyncCursorSurface.History, ct);
		if (context.Failure is SyncErrorCode failure)
		{
			return SyncResult<SyncPage>.Fail(failure);
		}

		if (context.Scope is null)
		{
			// History is always about one chat scope; the account's chat set is the catalog's answer.
			return SyncResult<SyncPage>.Fail(SyncErrorCode.InvalidRequest);
		}

		// The content enumeration is bounded by the newest message the scope may read, in MESSAGE
		// sequence space - the space its history grants are expressed in.
		long upper = await projection.MessageBoundAsync(context.Scope, ct);
		return await PageAsync(context, HistoryAsync, new PageBounds(First: 1, Upper: upper), ct);
	}

	public async Task<SyncResult<SyncPage>> ReadDeltaAsync(
		ClaimsPrincipal caller, SyncPageRequest request, CancellationToken ct = default)
	{
		// Read BEFORE the rights gate: a removal that commits in between is refused by the gate, so this
		// position can never reach past the end of the caller's stint.
		long current = await CurrentPositionAsync(request, ct);

		PageContext context = await OpenAsync(caller, request, SyncCursorSurface.Delta, ct);
		if (context.Failure is SyncErrorCode failure)
		{
			return SyncResult<SyncPage>.Fail(failure);
		}

		SyncSessionEntity session = context.Session!;

		if (context.Scope is null)
		{
			return await PageAsync(context, CatalogDeltaAsync, CatalogDeltaBounds(session), ct, PruneGuardAsync);
		}

		if (request.AppliedThroughSequence is null)
		{
			PageBounds fixedBounds = new(
				First: (context.Boundary!.UploadedSequence ?? 0) + 1,
				Upper: context.Boundary.ThroughChangeSequence);

			return await PageAsync(context, ChatDeltaAsync, fixedBounds, ct, PruneGuardAsync);
		}

		long applied = long.Parse(request.AppliedThroughSequence, CultureInfo.InvariantCulture);
		long upper = context.Scope.IsFrozen
			? context.Scope.ThroughChangeSequence
			: Math.Max(current, context.Scope.ThroughChangeSequence);

		if (request.Cursor is not null)
		{
			// The first page of this read fixed its end; the chat may have moved on since.
			SyncCursorEntity? cursor = await cursors.ResolveAsync(request.Cursor, context.Now, ct);
			upper = Math.Min(upper, cursor?.UpperBoundSequence ?? upper);
		}
		else if (applied > upper)
		{
			return SyncResult<SyncPage>.Fail(SyncErrorCode.CursorInvalid);
		}

		return await PageAsync(
			context with { Scope = context.Scope with { ThroughChangeSequence = upper } },
			ChatDeltaAsync, new PageBounds(First: applied + 1, Upper: upper), ct, PruneGuardAsync);
	}

	private async Task<long> CurrentPositionAsync(SyncPageRequest? request, CancellationToken ct) =>
		request?.AppliedThroughSequence is null || request.Boundary?.Scope is not MembershipScope scope
			? 0
			: await db.SyncChatSequenceCounters.AsNoTracking()
				.Where(c => c.ChatId == scope.ChatId)
				.Select(c => c.NextChangeSequence - 1)
				.FirstOrDefaultAsync(ct);

	/// <summary>Where an enumeration starts when no cursor names a position yet, and the fixed end it may never pass.</summary>
	private sealed record PageBounds(long First, long Upper);

	private static PageBounds FullCatalogBounds(SyncSessionEntity session) =>
		new(First: 0, Upper: session.BoundaryCount == 0 ? 0 : session.BoundaryCount - 1);

	/// <summary>
	/// A catalogue journal read starts after the uploaded position, or at sequence one if none was uploaded.
	/// </summary>
	private static PageBounds CatalogDeltaBounds(SyncSessionEntity session) =>
		new(First: (session.CatalogUploadedSequence ?? 0) + 1, Upper: session.CatalogThroughSequence);

	/// <summary>
	/// A journal read must start above the pruned watermark. Otherwise the catalogue surface
	/// rebuilds the permitted set from the fixed boundaries and the delta surface refuses the read.
	/// </summary>
	private async Task<SyncErrorCode?> PruneGuardAsync(PageContext context, long from, CancellationToken ct)
	{
		long applied = from - 1;
		long pruned = context.Scope is null
			? await db.SyncAccountCatalogCounters.AsNoTracking()
				.Where(c => c.AccountId == context.Session!.AccountId)
				.Select(c => c.PrunedThroughCatalogSequence)
				.FirstOrDefaultAsync(ct)
			: await db.SyncChatSequenceCounters.AsNoTracking()
				.Where(c => c.ChatId == context.Scope.ChatId)
				.Select(c => c.PrunedThroughChangeSequence)
				.FirstOrDefaultAsync(ct);

		return applied < pruned ? SyncErrorCode.CursorInvalid : null;
	}

	/// <summary>
	/// The shared page machine: resolve or mint the cursor, load the groups of the range, fit them into
	/// both caps, memoize exactly what was answered and mint the continuation.
	/// </summary>
	private async Task<SyncResult<SyncPage>> PageAsync(
		PageContext context,
		Func<PageContext, long, long, int, CancellationToken, Task<IReadOnlyList<PageGroup>>> load,
		PageBounds bounds,
		CancellationToken ct,
		Func<PageContext, long, CancellationToken, Task<SyncErrorCode?>>? guard = null)
	{
		SyncSessionEntity session = context.Session!;
		SyncSessionEntity cursorSession = session;
		DateTime now = context.Now;
		SyncCursorEntity cursor;

		if (context.Request.Cursor is null)
		{
			cursor = cursors.Mint(
				session, context.Surface, context.Scope is null ? SyncStreamKind.Catalog : SyncStreamKind.Chat,
				context.Scope?.ChatId, context.Scope?.MembershipId, bounds.First, bounds.Upper, now);
			await db.SaveChangesAsync(ct);
		}
		else
		{
			SyncCursorEntity? resolved = await cursors.ResolveAsync(context.Request.Cursor, now, ct);
			if (resolved is not null && context.Surface == SyncCursorSurface.History
				&& context.Request.AcceptOriginalBoundary && resolved.SyncSessionId != session.Id)
			{
				// The account's catalogue may have changed elsewhere. Compare this membership's rights
				// and keep the whole cursor chain on the original snapshot and expiry.
				SyncScopeContext scope = context.Scope!;
				SyncSessionBoundaryEntity? original = await db.SyncSessionBoundaries.AsNoTracking()
					.Include(b => b.Session)
					.FirstOrDefaultAsync(b => b.SyncSessionId == resolved.SyncSessionId
						&& b.Session.AccountId == session.AccountId
						&& b.Session.DeviceRegistrationId == session.DeviceRegistrationId
						&& b.Session.LocalInstanceId == session.LocalInstanceId
						&& b.Session.CreatedAtUtc <= session.CreatedAtUtc
						&& b.ChatId == scope.ChatId && b.MembershipId == scope.MembershipId
						&& b.RightsVersion == scope.RightsVersion
						&& b.ThroughChangeSequence <= scope.ThroughChangeSequence, ct);
				if (original is null)
				{
					return SyncResult<SyncPage>.Fail(SyncErrorCode.CursorInvalid);
				}

				cursorSession = original.Session;
				scope = SyncScopeContext.Of(original, cursorSession.SnapshotId);
				context = context with { Scope = scope, Boundary = original };
				bounds = bounds with { Upper = await projection.MessageBoundAsync(scope, ct) };
			}

			if (resolved is null
				|| !SyncSessionGate.Binds(resolved, cursorSession, context.Surface, context.Scope?.ChatId, context.Scope?.MembershipId)
				|| resolved.UpperBoundSequence != bounds.Upper)
			{
				// Unknown, expired, foreign, for another surface, or minted against a different fixed
				// bound: "Invalid/expired/mismatched cursor returns CursorInvalid and starts allowed-state
				// reconciliation preserving pending send/Seen queues."
				return SyncResult<SyncPage>.Fail(SyncErrorCode.CursorInvalid);
			}

			cursor = resolved;
		}

		// Applied to the position this page would actually start at, not to the enumeration's nominal
		// first: a continuation that is already above the watermark stays valid even if the journal was
		// cleaned under it, and one that is not is refused rather than answered with a hole.
		if (guard is not null && await guard(context, cursor.FromSequence, ct) is SyncErrorCode guarded)
		{
			return SyncResult<SyncPage>.Fail(guarded);
		}

		// A limit of 0 means "whatever the server's own cap is"; anything outside 0..100 was already
		// refused as a malformed request.
		int limit = context.Request.Limit > 0
			? Math.Min(context.Request.Limit, SyncProtocol.MaxPageItems)
			: SyncProtocol.MaxPageItems;

		if (cursor.IssuedThroughSequence is long issued)
		{
			// A retried cursor answers the page it already answered: the same range, the same continuation,
			// the same terminal flag. Statuses added since can make that page too large; the device cannot
			// have applied a page it never got, so the cursor is then answered anew.
			PageCut? replay = await ReplayAsync(load, context, cursor, issued, ct);
			if (replay is null)
			{
				return SyncResult<SyncPage>.Fail(SyncErrorCode.Unavailable);
			}

			if (Fits(context, replay, cursor.UpperBoundSequence))
			{
				if (await SyncSessionGate.CurrentCatalogPositionAsync(db, session.AccountId, ct) != session.RightsVersion)
				{
					return SyncResult<SyncPage>.Fail(SyncErrorCode.RightsChanged);
				}

				return SyncResult<SyncPage>.Ok(Page(
					context, replay.Changes, Through(replay, cursor.UpperBoundSequence), cursor.IsTerminal, cursor.NextCursorId));
			}
		}

		(IReadOnlyList<PageGroup> Groups, bool AtEnd)? loaded = await LoadAsync(load, context, cursor, end: long.MaxValue, limit, ct);
		if (loaded is null)
		{
			return SyncResult<SyncPage>.Fail(SyncErrorCode.Unavailable);
		}

		if (await SyncSessionGate.CurrentCatalogPositionAsync(db, session.AccountId, ct) != session.RightsVersion)
		{
			return SyncResult<SyncPage>.Fail(SyncErrorCode.RightsChanged);
		}

		PageCut page = Fit(loaded.Value.Groups, loaded.Value.AtEnd);

		// The byte cap is enforced on the real serialized page, including keys and envelopes, by dropping
		// whole groups until it fits.
		while (!Fits(context, page, cursor.UpperBoundSequence))
		{
			if (page.Groups.Count > 1)
			{
				page = new PageCut([.. page.Groups.Take(page.Groups.Count - 1)], Complete: false);
				continue;
			}

			if (page.Groups.Count == 1 && Cut(page.Groups[0], page.Groups[0].Changes.Count / 2) is PageCut smaller)
			{
				page = smaller;
				continue;
			}

			// What cannot be divided and does not fit the cap fails explicitly rather than producing an
			// unbounded response - the contract's own rule for an individual entity over the cap.
			logger.LogError(
				"Sync page for session {SyncSessionId} cannot fit one change group inside the page cap.", session.Id);
			return SyncResult<SyncPage>.Fail(SyncErrorCode.Unavailable);
		}

		long through = Through(page, cursor.UpperBoundSequence);
		bool complete = page.Complete;

		string? nextToken = null;
		cursor.IssuedThroughSequence = page.CutAfterKey is long key ? -key : through;
		cursor.IsTerminal = complete;
		cursor.NextCursorId = null;
		if (!complete)
		{
			SyncCursorEntity next = cursors.Mint(
				cursorSession, context.Surface, cursor.StreamKind, cursor.ChatId, cursor.MembershipId,
				page.CutAfterKey is null ? page.Groups[^1].Position + 1 : page.Groups[^1].Position, cursor.UpperBoundSequence, now);
			cursor.NextCursorId = next.Id;
			nextToken = next.Id;
		}

		await db.SaveChangesAsync(ct);

		return SyncResult<SyncPage>.Ok(Page(context, page.Changes, through, complete, nextToken));
	}

	/// <summary>The page this cursor answered before, read again; null while a message key cannot be opened.</summary>
	private async Task<PageCut?> ReplayAsync(
		Func<PageContext, long, long, int, CancellationToken, Task<IReadOnlyList<PageGroup>>> load,
		PageContext context, SyncCursorEntity cursor, long issued, CancellationToken ct)
	{
		// The continuation starts right behind what this page answered, also among the closing changes,
		// which lie past the bound IssuedThroughSequence may state.
		long end = cursor.IsTerminal ? long.MaxValue
			: issued < 0 ? cursor.FromSequence
			: await db.SyncCursors.AsNoTracking()
				.Where(c => c.Id == cursor.NextCursorId).Select(c => (long?)c.FromSequence).FirstOrDefaultAsync(ct) - 1 ?? issued;

		(IReadOnlyList<PageGroup> Groups, bool AtEnd)? loaded = await LoadAsync(load, context, cursor, end, SyncProtocol.MaxPageItems, ct);
		if (loaded is null)
		{
			return null;
		}

		IReadOnlyList<PageGroup> groups = loaded.Value.Groups;
		if (issued < 0 && groups is [{ Keys: IReadOnlyList<long> keys } only])
		{
			return Cut(only, keys.Count(k => k <= -issued)) ?? new PageCut(groups, Complete: false);
		}

		return new PageCut(groups, cursor.IsTerminal);
	}

	/// <summary>
	/// The groups from the cursor's position to <paramref name="end"/>, without the part of the first one an
	/// earlier page answered, and whether they reach the end of the enumeration. Null while a permitted
	/// message's key is waiting for its master secret: the page is then refused without moving its cursor, so
	/// a retry of the same request enumerates the range again and the scope cannot become DataReady without
	/// the message.
	/// </summary>
	private async Task<(IReadOnlyList<PageGroup> Groups, bool AtEnd)?> LoadAsync(
		Func<PageContext, long, long, int, CancellationToken, Task<IReadOnlyList<PageGroup>>> load,
		PageContext context, SyncCursorEntity cursor, long end, int limit, CancellationToken ct)
	{
		long upper = cursor.UpperBoundSequence;
		List<PageGroup> groups = [];
		try
		{
			if (cursor.FromSequence <= Math.Min(upper, end))
			{
				groups.AddRange(await load(context, cursor.FromSequence, Math.Min(upper, end), limit, ct));
			}
		}
		catch (MasterSecretUnavailableException ex)
		{
			logger.LogWarning(ex, "Sync page for session {SyncSessionId} is refused until a message key can be opened.", context.Session!.Id);
			return null;
		}

		if (groups.Count > 0 && groups[0].Keys is IReadOnlyList<long> keys && groups[0].Position == cursor.FromSequence
			&& await db.SyncCursors.AsNoTracking()
				.Where(c => c.SyncSessionId == cursor.SyncSessionId && c.NextCursorId == cursor.Id && c.IssuedThroughSequence < 0)
				.Select(c => -c.IssuedThroughSequence).FirstOrDefaultAsync(ct) is long answered)
		{
			int skip = keys.Count(k => k <= answered);
			groups[0] = new PageGroup(groups[0].Position, [.. groups[0].Changes.Skip(skip)], [.. keys.Skip(skip)]);
		}

		bool atEnd = end >= upper && (groups.Count == 0 || groups[^1].Position >= upper);
		if (atEnd)
		{
			// The closing changes take the positions behind the last one of the content.
			groups.AddRange((await TerminalChangesAsync(context, ct))
				.Select((change, index) => new PageGroup(upper + 1 + index, [change]))
				.Where(g => g.Position >= cursor.FromSequence && g.Position <= end));
		}

		return (groups, atEnd);
	}

	/// <summary>As many whole groups as the item cap holds; one that exceeds it alone is cut, on a page of its own.</summary>
	private static PageCut Fit(IReadOnlyList<PageGroup> groups, bool atEnd)
	{
		int taken = 0;
		int items = 0;
		while (taken < groups.Count && items + groups[taken].Changes.Count <= SyncProtocol.MaxPageItems)
		{
			items += groups[taken].Changes.Count;
			taken++;
		}

		return taken == 0 && groups.Count > 0 && Cut(groups[0], SyncProtocol.MaxPageItems) is PageCut cut
			? cut
			: new PageCut([.. groups.Take(taken)], Complete: atEnd && taken == groups.Count);
	}

	/// <summary>The first changes of a group, at most <paramref name="count"/>, ending between two different keys; null when it cannot be cut there.</summary>
	private static PageCut? Cut(PageGroup group, int count)
	{
		if (group.Keys is not IReadOnlyList<long> keys)
		{
			return null;
		}

		while (count > 0 && count < keys.Count && keys[count] == keys[count - 1])
		{
			count--;
		}

		return count <= 0 || count >= keys.Count
			? null
			: new PageCut([new PageGroup(group.Position, [.. group.Changes.Take(count)], [.. keys.Take(count)])], Complete: false, keys[count - 1]);
	}

	/// <summary>The position a page has covered; a cut group is not covered yet.</summary>
	private static long Through(PageCut page, long upper) =>
		page.Groups.Count == 0 ? upper
		: page.CutAfterKey is null ? Math.Min(page.Groups[^1].Position, upper)
		: page.Groups[^1].Position - 1;

	private static bool Fits(PageContext context, PageCut page, long upper)
	{
		List<SyncChange> changes = page.Changes;
		return changes.Count <= SyncProtocol.MaxPageItems
			&& JsonSerializer.SerializeToUtf8Bytes(
				Page(context, changes, Through(page, upper), page.Complete, new string('A', 43)), SyncJson).Length <= SyncProtocol.MaxPageBytes;
	}

	private static SyncPage Page(PageContext context, List<SyncChange> changes, long through, bool complete, string? nextCursor) =>
		new(SyncProtocol.Version,
			context.Session!.Id,
			context.Boundary is { } boundary && boundary.SyncSessionId != context.Session.Id
				? SyncSessionService.ToBoundary(boundary, context.Scope!.SnapshotId)
				: context.Request.Boundary,
			changes,
			nextCursor,
			AppliedThrough(context, through, complete),
			complete);

	/// <summary>
	/// What this page lets the device claim it has applied. A JOURNAL page advances position by position,
	/// so it reports what it just covered. A CONTENT enumeration (the full catalog, the history surface)
	/// does not walk the change stream at all: it rebuilds the current permitted state, so it claims the
	/// stream's fixed boundary only on its terminal page and zero before that - a half-restored scope
	/// must never look like a stream that has been applied up to some middle position.
	/// </summary>
	private static StreamPosition AppliedThrough(PageContext context, long through, bool complete)
	{
		if (context.Scope is SyncScopeContext scope)
		{
			bool journal = context.Surface == SyncCursorSurface.Delta;
			return ChatPosition(scope.ChatId, scope.MembershipId, journal ? through : (complete ? scope.ThroughChangeSequence : 0));
		}

		return CatalogPosition(context.FullCatalogThrough is long bound ? (complete ? bound : 0) : through);
	}

	/// <summary>
	/// What a completed CONTENT enumeration of a chat scope owes beyond its messages: the stint's own
	/// chat snapshot, unread counter, membership snapshot with the ranges it may read, and durable membership
	/// events that belong to its history. Each is an item of its own, so any number of them continues on
	/// further pages. A journal page delivers each of these at its own position
	/// instead, so it adds nothing here.
	/// </summary>
	private async Task<IReadOnlyList<SyncChange>> TerminalChangesAsync(PageContext context, CancellationToken ct)
	{
		if (context.Surface != SyncCursorSurface.History || context.Scope is not SyncScopeContext scope)
		{
			return [];
		}

		List<SyncChange> changes = [];
		long position = scope.ThroughChangeSequence;

		MembershipSnapshot? membership = await projection.MembershipSnapshotAsync(scope, ct);
		if (membership is not null)
		{
			changes.Add(SyncChangeFactory.Membership(scope, membership, position));
		}

		changes.Add(SyncChangeFactory.Unread(scope, await projection.UnreadAsync(scope, ct), position));

		foreach ((string membershipId, MembershipEvent change) in
			await projection.RecoverableMembershipEventsAsync(scope, context.Caller!.AccountContextId, ct))
		{
			changes.Add(SyncChangeFactory.MembershipEventChange(scope, membershipId, change, position));
		}

		ChatSnapshot? chat = await projection.ChatSnapshotAsync(scope, ct);
		if (chat is not null)
		{
			changes.Add(SyncChangeFactory.Chat(scope, chat, ChatPosition(scope.ChatId, scope.MembershipId, position)));
		}

		return changes;
	}

	/// <summary>The full catalogue reads the session's fixed boundary set as chat snapshots, paged by ordinal.</summary>
	private async Task<IReadOnlyList<PageGroup>> CatalogFullAsync(
		PageContext context, long from, long through, int limit, CancellationToken ct)
	{
		SyncSessionEntity session = context.Session!;

		List<SyncSessionBoundaryEntity> rows = await db.SyncSessionBoundaries.AsNoTracking()
			.Where(b => b.SyncSessionId == session.Id && b.Ordinal >= from && b.Ordinal <= through)
			.OrderBy(b => b.Ordinal)
			.Take(limit)
			.ToListAsync(ct);

		IReadOnlyDictionary<string, ChatSnapshot> snapshots = await projection.ChatSnapshotsAsync(
			[.. rows.Select(row => SyncScopeContext.Of(row, session.SnapshotId))], ct);

		List<PageGroup> groups = [];
		foreach (SyncSessionBoundaryEntity row in rows)
		{
			SyncScopeContext scope = SyncScopeContext.Of(row, session.SnapshotId);
			ChatSnapshot? snapshot = snapshots.GetValueOrDefault(row.MembershipId);
			if (snapshot is null)
			{
				// An isolated unreadable record is diagnosed and left out, but its ORDINAL still advances -
				// skipping the position itself would end the enumeration early and lose every chat after it.
				logger.LogWarning("Sync catalog skipped chat {ChatId}: no readable projection for stint {MembershipId}.", row.ChatId, row.MembershipId);
			}

			groups.Add(new PageGroup(
				row.Ordinal,
				snapshot is null ? [] : [SyncChangeFactory.Chat(scope, snapshot, CatalogPosition(session.CatalogThroughSequence))]));
		}

		return groups;
	}

	/// <summary>Delta catalog: the account's catalog journal, each entry resolved to the chat's current permitted snapshot.</summary>
	private async Task<IReadOnlyList<PageGroup>> CatalogDeltaAsync(
		PageContext context, long from, long through, int limit, CancellationToken ct)
	{
		SyncSessionEntity session = context.Session!;

		var entries = await db.SyncCatalogEntries.AsNoTracking()
			.Where(e => e.AccountId == session.AccountId && e.CatalogSequence >= from && e.CatalogSequence <= through)
			.OrderBy(e => e.CatalogSequence)
			.Take(limit)
			.Select(e => new { e.CatalogSequence, e.ChatId, e.ReferenceId })
			.ToListAsync(ct);

		if (entries.Count == 0)
		{
			return [];
		}

		Dictionary<string, SyncSessionBoundaryEntity> boundaries = await db.SyncSessionBoundaries.AsNoTracking()
			.Where(b => b.SyncSessionId == session.Id)
			.ToDictionaryAsync(b => b.MembershipId, StringComparer.Ordinal, ct);

		// Every catalog entry names the stint it is about. One outside this session's fixed set is a
		// scope the handshake did not fix - it belongs to a later rights version, not to this view -
		// so the position advances and nothing is delivered for it.
		SyncSessionBoundaryEntity? BoundaryOf(string chatId, string? referenceId) =>
			referenceId is not null
				&& boundaries.TryGetValue(referenceId, out SyncSessionBoundaryEntity? boundary)
				&& string.Equals(boundary.ChatId, chatId, StringComparison.Ordinal)
				? boundary
				: null;

		IReadOnlyDictionary<string, ChatSnapshot> snapshots = await projection.ChatSnapshotsAsync(
			[.. entries.Select(e => BoundaryOf(e.ChatId, e.ReferenceId)).OfType<SyncSessionBoundaryEntity>()
				.Select(b => SyncScopeContext.Of(b, session.SnapshotId))], ct);

		List<PageGroup> groups = [];
		foreach (var entry in entries)
		{
			if (BoundaryOf(entry.ChatId, entry.ReferenceId) is not SyncSessionBoundaryEntity boundary)
			{
				groups.Add(new PageGroup(entry.CatalogSequence, []));
				continue;
			}

			SyncScopeContext scope = SyncScopeContext.Of(boundary, session.SnapshotId);
			ChatSnapshot? snapshot = snapshots.GetValueOrDefault(boundary.MembershipId);

			groups.Add(new PageGroup(
				entry.CatalogSequence,
				snapshot is null ? [] : [SyncChangeFactory.Chat(scope, snapshot, CatalogPosition(entry.CatalogSequence))]));
		}

		return groups;
	}

	/// <summary>Full content of one chat scope: whole messages with their keys, author keys and statuses, in message-sequence order.</summary>
	private async Task<IReadOnlyList<PageGroup>> HistoryAsync(
		PageContext context, long from, long through, int limit, CancellationToken ct)
	{
		SyncScopeContext scope = context.Scope!;

		List<SyncMessageEntity> messages = await projection.PermittedMessagesAsync(
			scope, from, through, limit, newestFirst: false, ct);

		IReadOnlyList<SyncProjection.MessageGroup> described = await projection.DescribeMessagesAsync(
			scope, messages, context.Caller!, includeStatuses: true, ct);

		// A message whose key record is damaged or whose author key is unusable is left out of its own group but still advances
		// the enumeration, so one broken record cannot block the rest of the permitted set.
		Dictionary<long, SyncProjection.MessageGroup> bySequence = described.ToDictionary(g => g.MessageSequence);

		List<PageGroup> groups = [];
		foreach (SyncMessageEntity message in messages)
		{
			IReadOnlyList<SyncChange> changes = bySequence.TryGetValue(message.MessageSequence, out SyncProjection.MessageGroup? group)
				? group.Changes : [];
			groups.Add(changes.Count > SyncProtocol.MaxPageItems
				? await DivisibleAsync(message.MessageSequence, changes, ct)
				: new PageGroup(message.MessageSequence, changes));
		}

		return groups;
	}

	/// <summary>
	/// A message with more statuses than a page holds: the message first, then its people by their permanent
	/// user number, then the device's own progress. By person and not by account context, because a fresh
	/// start replaces a context between two pages; a person who reports for the first time in between also
	/// has a journal entry above this session's bound, so the delta delivers them.
	/// </summary>
	private async Task<PageGroup> DivisibleAsync(long position, IReadOnlyList<SyncChange> changes, CancellationToken ct)
	{
		string[] people = [.. changes.Where(c => c.RecipientState is not null).Select(c => c.RecipientState!.RecipientAccountContextId).Distinct()];
		Dictionary<string, int> numbers = await db.SyncAccounts.AsNoTracking()
			.Where(a => people.Contains(a.Id))
			.ToDictionaryAsync(a => a.Id, a => a.LegacyUserId, StringComparer.Ordinal, ct);

		(SyncChange Change, long Key)[] keyed =
		[
			.. changes.Select(c => (c, c.Kind switch
			{
				ChangeKind.Message => 1L,
				ChangeKind.RecipientState => 2L + numbers[c.RecipientState!.RecipientAccountContextId],
				_ => long.MaxValue,
			})).OrderBy(c => c.Item2),
		];
		return new PageGroup(position, [.. keyed.Select(k => k.Change)], [.. keyed.Select(k => k.Key)]);
	}

	/// <summary>Delta of one chat stream: the journal, each pointer resolved into the payload the caller may see.</summary>
	private async Task<IReadOnlyList<PageGroup>> ChatDeltaAsync(
		PageContext context, long from, long through, int limit, CancellationToken ct)
	{
		SyncScopeContext scope = context.Scope!;

		List<SyncChatChangeEntity> rows = await db.SyncChatChanges.AsNoTracking()
			.Where(c => c.ChatId == scope.ChatId && c.ChangeSequence >= from && c.ChangeSequence <= through)
			.OrderBy(c => c.ChangeSequence)
			.Take(limit)
			.ToListAsync(ct);

		List<PageGroup> groups = [];
		foreach (SyncChatChangeEntity row in rows)
		{
			SyncChange? change = await ResolveAsync(context, scope, row, ct);

			// A change this caller may not see leaves an EMPTY group: the position still advances, so the
			// page neither skips a position nor reveals anything.
			groups.Add(new PageGroup(row.ChangeSequence, change is null ? [] : [change]));
		}

		return groups;
	}

	/// <summary>One journal pointer, resolved against committed state and filtered by what this scope may see.</summary>
	private async Task<SyncChange?> ResolveAsync(
		PageContext context, SyncScopeContext scope, SyncChatChangeEntity row, CancellationToken ct)
	{
		switch (row.Kind)
		{
			case SyncChangeKind.Message:
				{
					SyncMessageEntity? message = await PermittedMessageAsync(scope, row.ReferenceId, ct);
					if (message is null)
					{
						return null;
					}

					IReadOnlyList<SyncProjection.MessageGroup> described = await projection.DescribeMessagesAsync(
						scope, [message], context.Caller!, includeStatuses: false, ct);

					return described.Count == 0 ? null
						: described[0].Changes.FirstOrDefault(c => c.Kind == ChangeKind.Message);
				}

			case SyncChangeKind.RecipientState:
				{
					SyncMessageEntity? message = await PermittedMessageAsync(scope, row.ReferenceId, ct);
					if (message is null || row.SecondaryId is null)
					{
						return null;
					}

					MessageRecipientState? state = await projection.RecipientStateAsync(scope, message.Id, row.SecondaryId, ct);
					return state is null ? null : SyncChangeFactory.RecipientState(scope, state, row.ChangeSequence);
				}

			case SyncChangeKind.DeviceState:
				{
					// The journal entry names the SQLite copy that reported it (SecondaryId), and the ONLY
					// surface it means anything to is that copy. Without this filter another local instance of
					// the same account would be handed a change describing ITS OWN row at a position where a
					// different copy's row moved - not a leak (it is the caller's own data, and the EventId is
					// derived from the caller's own version, so it dedupes) but a spurious change that says
					// something happened to a row that did not change.
					if (!string.Equals(row.SecondaryId, context.Caller!.LocalInstanceId, StringComparison.Ordinal))
					{
						return null;
					}

					SyncMessageEntity? message = await PermittedMessageAsync(scope, row.ReferenceId, ct);
					if (message is null)
					{
						return null;
					}

					// Device progress is private to the device that reported it; another device of the same
					// person learns nothing from it (the person's own public state is the recipient state).
					MessageDeviceState? state = await projection.OwnDeviceStateAsync(context.Caller!, message.Id, ct);
					return state is null ? null : SyncChangeFactory.DeviceState(scope, state, row.ChangeSequence);
				}

			case SyncChangeKind.Unread:
				{
					// Unread is per stint and per person: only this scope's own counter is this caller's.
					return string.Equals(row.ReferenceId, scope.MembershipId, StringComparison.Ordinal)
						? SyncChangeFactory.Unread(scope, await projection.UnreadAsync(scope, ct), row.ChangeSequence)
						: null;
				}

			case SyncChangeKind.Membership:
				{
					if (!string.Equals(row.ReferenceId, scope.MembershipId, StringComparison.Ordinal))
					{
						return null;
					}

					MembershipSnapshot? snapshot = await projection.MembershipSnapshotAsync(scope, ct);
					return snapshot is null ? null : SyncChangeFactory.Membership(scope, snapshot, row.ChangeSequence);
				}

			case SyncChangeKind.MembershipEvent:
				{
					if (row.MembershipEventKind is not SyncMembershipEventKind kind)
					{
						return null;
					}

					MembershipEvent? change = await projection.MembershipEventAsync(
						scope, row.ReferenceId, kind, row.ChangeSequence, row.OccurredAtUtc, context.Caller!.AccountContextId, ct);

					return change is null ? null : SyncChangeFactory.MembershipEventChange(scope, row.ReferenceId, change, row.ChangeSequence);
				}

			case SyncChangeKind.Chat:
			default:
				{
					ChatSnapshot? snapshot = await projection.ChatSnapshotAsync(scope, ct);
					return snapshot is null
						? null
						: SyncChangeFactory.Chat(scope, snapshot, ChatPosition(scope.ChatId, scope.MembershipId, row.ChangeSequence));
				}
		}
	}

	/// <summary>A message only if this scope's own history grants really cover it - the one authority for v1 content.</summary>
	private async Task<SyncMessageEntity?> PermittedMessageAsync(SyncScopeContext scope, string messageId, CancellationToken ct)
	{
		SyncMessageEntity? message = await db.SyncMessages.AsNoTracking()
			.FirstOrDefaultAsync(m => m.Id == messageId && m.ChatId == scope.ChatId, ct);

		if (message is null || message.ChangeSequence > scope.ThroughChangeSequence)
		{
			return null;
		}

		long bound = await projection.MessageBoundAsync(scope, ct);
		List<(long From, long Through, long? FrozenAt)> grants = await projection.GrantsAsync(scope.MembershipId, bound, ct);

		return grants.Any(g => message.MessageSequence >= g.From && message.MessageSequence <= g.Through) ? message : null;
	}

	/// <summary>The resolved request: the caller, the session, the scope the boundary names and the cursor surface it belongs to.</summary>
	private sealed record PageContext(
		SyncPageRequest Request,
		SyncCursorSurface Surface,
		DateTime Now,
		SyncSessionEntity? Session,
		SyncCallerIdentity? Caller,
		SyncScopeContext? Scope,
		SyncSessionBoundaryEntity? Boundary,
		SyncErrorCode? Failure)
	{
		public long? FullCatalogThrough { get; init; }
	}

	/// <summary>
	/// Everything a page must establish before it reads anything: the protocol version, the caller's own
	/// identity, the session, the CURRENT rights, that the supplied boundary really is one this session
	/// fixed, and - for a chat scope - the shared access check every other surface asks.
	/// </summary>
	private async Task<PageContext> OpenAsync(
		ClaimsPrincipal caller, SyncPageRequest request, SyncCursorSurface surface, CancellationToken ct)
	{
		DateTime now = timeProvider.GetUtcNow().UtcDateTime;

		if (request?.Boundary?.Through is null)
		{
			return Refuse(request, surface, now, SyncErrorCode.InvalidRequest);
		}

		if (request.ProtocolVersion != SyncProtocol.Version)
		{
			return Refuse(request, surface, now, SyncErrorCode.UnsupportedVersion);
		}

		if (request.Limit < 0 || request.Limit > SyncProtocol.MaxPageItems || !IsWellFormed(request.Boundary.Through))
		{
			return Refuse(request, surface, now, SyncErrorCode.InvalidRequest);
		}

		if (request.AppliedThroughSequence is not null
			&& (surface != SyncCursorSurface.Delta || request.Boundary.Scope is null
				|| !SyncProtocol.IsSequence(request.AppliedThroughSequence)))
		{
			return Refuse(request, surface, now, SyncErrorCode.InvalidRequest);
		}

		SyncSessionGate.Context gate = await SyncSessionGate.OpenAsync(db, caller, request.SyncSessionId, now, ct);
		if (gate.Failure is SyncErrorCode failure)
		{
			return Refuse(request, surface, now, failure);
		}

		SyncSessionEntity session = gate.Session!;
		if (!string.Equals(request.Boundary.SnapshotId, session.SnapshotId, StringComparison.Ordinal))
		{
			// A boundary from another session's snapshot describes another fixed view entirely.
			return Refuse(request, surface, now, SyncErrorCode.InvalidRequest);
		}

		if (request.Boundary.Scope is null)
		{
			bool catalogBoundary = request.Boundary.Through.StreamKind == StreamKind.Catalog
				&& string.Equals(request.Boundary.Through.Sequence, Seq(session.CatalogThroughSequence), StringComparison.Ordinal);

			return catalogBoundary
				? new PageContext(request, surface, now, session, gate.Caller, null, null, null)
				: Refuse(request, surface, now, SyncErrorCode.InvalidRequest);
		}

		MembershipScope scope = request.Boundary.Scope;
		SyncSessionBoundaryEntity? boundary = await db.SyncSessionBoundaries.AsNoTracking()
			.FirstOrDefaultAsync(b => b.SyncSessionId == session.Id
				&& b.ChatId == scope.ChatId
				&& b.MembershipId == scope.MembershipId, ct);

		if (boundary is null
			|| !string.Equals(scope.RightsVersion, Seq(boundary.RightsVersion), StringComparison.Ordinal)
			|| request.Boundary.Through.StreamKind != StreamKind.Chat
			|| !string.Equals(request.Boundary.Through.ChatId, boundary.ChatId, StringComparison.Ordinal)
			|| !string.Equals(request.Boundary.Through.MembershipId, boundary.MembershipId, StringComparison.Ordinal)
			|| !string.Equals(request.Boundary.Through.Sequence, Seq(boundary.ThroughChangeSequence), StringComparison.Ordinal))
		{
			// The boundary must be exactly one this handshake fixed: a scope, a rights version or a bound
			// the client invented is not a view this session has.
			return Refuse(request, surface, now, SyncErrorCode.InvalidRequest);
		}

		if (!int.TryParse(boundary.ChatId, NumberStyles.None, CultureInfo.InvariantCulture, out int legacyChatId))
		{
			return Refuse(request, surface, now, SyncErrorCode.InvalidRequest);
		}

		// The same shared check HTTP, socket and deferred delivery already share - including the stage-06
		// fresh-start exclusion. The stint's own sequence-space grants then decide each message; this
		// decides whether the chat may be read at all right now.
		ChatAccess access = await authority.GetAsync(caller, legacyChatId, ct);
		if (!access.CanRead)
		{
			// The rights version has not moved, yet the shared check refuses the chat: fail closed and
			// make the device reconcile rather than serve a page from a view nobody vouches for.
			return Refuse(request, surface, now, SyncErrorCode.RightsChanged);
		}

		return new PageContext(
			request, surface, now, session, gate.Caller, SyncScopeContext.Of(boundary, session.SnapshotId), boundary, null);
	}

	private static PageContext Refuse(SyncPageRequest? request, SyncCursorSurface surface, DateTime now, SyncErrorCode code) =>
		new(request!, surface, now, null, null, null, null, code);
}
