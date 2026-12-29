using System.Globalization;
using System.Security.Cryptography;
using Database.Context;
using Database.Entities.Sync;
using Database.Enums.Sync;
using Database.Sequencing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Services.Authorship.Interface;
using Services.Crypto;
using Services.Keys;
using Services.Keys.Interface;
using Services.Keys.Models;
using Services.Membership.Interface;
using Services.Membership.Models;
using Services.Sessions;
using Services.Statuses.Models;
using Services.Sync.Contracts;
using Services.Sync.Models;
using static Services.Sync.Service.SyncWire;

namespace Services.Sync.Service;

/// <summary>
/// Turns committed server state into the v1 payloads a page carries: chat/membership/unread metadata,
/// whole encrypted messages with their key grants and author verification keys, and the per-person and
/// per-device statuses that belong to them.
///
/// Two rules run through all of it:
/// <list type="bullet">
/// <item>A FROZEN scope is resolved at its own snapshot rows (metadata, composition, statuses) and at
/// its own frozen bound - "Resolve archive metadata/status at the named snapshot, not today's state".</item>
/// <item>Key material is materialized only after the caller's right to the exact message has been
/// decided by the caller of this class, is unwrapped through the key module with the message's own
/// context, and is zeroed before the method returns.</item>
/// </list>
/// It decides no rights of its own: every method answers about messages its caller has already selected
/// from the stint's own history grants.
/// </summary>
public sealed class SyncProjection(
	AppDbContext db,
	IAuthorKeyRegistry authorKeys,
	IMessageKeyProvisioningService messageKeys,
	IProtectedMessageKeyStore keyStore,
	IMasterSecretCheck masterSecretCheck,
	IChatAccessAuthority authority,
	IMessageAuthorshipAuthority authorship,
	ILogger<SyncProjection> logger)
{
	/// <summary>
	/// The part of a chat's life one stint took part in. Its bounds are positions in the chat's change stream,
	/// the order the chat lock gave the changes; the clocks of the replicas that stamped them can disagree.
	/// Where a position is missing the times decide, and the positions that are known can only narrow that.
	/// A start without a position has left the journal, so it is at or before <see cref="PrunedThrough"/>.
	/// </summary>
	private sealed record StintPeriod(long? From, long? Through, DateTime FromUtc, DateTime? ThroughUtc)
	{
		public long PrunedThrough { get; init; } = long.MaxValue;

		public bool Contains(long? position, DateTime at)
		{
			bool? started = (From, position) switch
			{
				(long from, long known) => known >= from,
				(null, long known) when known > PrunedThrough => true,
				_ => null,
			};
			bool? open = ThroughUtc is null ? true : Through is long through && position is long p ? p <= through : null;

			return started is not null && open is not null
				? started.Value && open.Value
				: started != false && open != false && at >= FromUtc && (ThroughUtc is null || at <= ThroughUtc);
		}
	}

	/// <summary>One message and the status changes a page reports with it.</summary>
	public sealed record MessageGroup(long MessageSequence, IReadOnlyList<SyncChange> Changes);

	/// <summary>
	/// The permitted message ranges of one stint, in MESSAGE-sequence space. This - not the legacy time
	/// window - is the authority for v1 content.
	/// </summary>
	public async Task<List<(long From, long Through, long? FrozenAt)>> GrantsAsync(
		string membershipId, long openRangeEnd, CancellationToken ct)
	{
		var rows = await db.SyncMembershipHistoryGrants.AsNoTracking()
			.Where(g => g.MembershipId == membershipId)
			.OrderBy(g => g.FromMessageSequence)
			.Select(g => new { g.FromMessageSequence, g.ThroughMessageSequence, g.FrozenAtChangeSequence })
			.ToListAsync(ct);

		// A still-open range ends at whatever this read's own upper bound is; a frozen one keeps its own.
		return [.. rows.Select(r => (r.FromMessageSequence, r.ThroughMessageSequence ?? openRangeEnd, r.FrozenAtChangeSequence))];
	}

	/// <summary>The largest message sequence that lies at or below a scope's fixed change bound: the upper end of everything this session may ever read in it.</summary>
	public async Task<long> MessageBoundAsync(SyncScopeContext scope, CancellationToken ct) =>
		await db.SyncMessages.AsNoTracking()
			.Where(m => m.ChatId == scope.ChatId && m.ChangeSequence <= scope.ThroughChangeSequence)
			.Select(m => (long?)m.MessageSequence)
			.MaxAsync(ct) ?? 0;

	/// <summary>
	/// The whole encrypted messages of one page, each with its key grant, its author verification key and
	/// the statuses that belong to it. Batched deliberately: a page is one bounded portion, not N round
	/// trips.
	/// </summary>
	/// <exception cref="MasterSecretUnavailableException">
	/// A permitted key cannot be opened right now; the caller must not advance past its message.
	/// </exception>
	public async Task<IReadOnlyList<MessageGroup>> DescribeMessagesAsync(
		SyncScopeContext scope, IReadOnlyList<SyncMessageEntity> messages, SyncCallerIdentity caller,
		bool includeStatuses, CancellationToken ct)
	{
		if (messages.Count == 0)
		{
			return [];
		}

		string[] ids = [.. messages.Select(m => m.Id)];

		// Through the key module's own storage seam, in one bounded read per page - never a query of this
		// module's own against the protected-key table.
		IReadOnlyDictionary<string, SyncMessageKeyEntity> keys = await keyStore.FindManyAsync(db, ids, ct);

		// A delta page reports a status change as its own journal entry at its own position, so only a
		// full restoration carries the statuses alongside the message they belong to.
		// Even delta Message deliveries carry the caller's own scope proof. Other public statuses remain
		// separate journal entries there; full history additionally carries their complete status groups.
		ILookup<string, MessageRecipientState> recipientStates = await RecipientStatesAsync(scope, ids, ct);

		ILookup<string, MessageDeviceState> deviceStates = includeStatuses
			? await DeviceStatesAsync(caller.Device, ids, ct)
			: EmptyLookup<MessageDeviceState>();

		IReadOnlyDictionary<string, IReadOnlyList<string>> recipientSets = await RecipientSetsAsync(
			scope, [.. messages.Where(m => string.Equals(m.SenderAccountId, caller.AccountContextId, StringComparison.Ordinal))], ct);

		Dictionary<string, byte[]> spkiCache = new(StringComparer.Ordinal);
		List<MessageGroup> groups = [];

		foreach (SyncMessageEntity message in messages)
		{
			// These messages were already selected through this scope's grants. Status metadata remains
			// authorized even when this device cannot receive the encrypted body/key. A full history cursor
			// must not claim coverage while silently dropping an unread exclusion with a corrupt key.
			List<SyncChange> changes = [];
			if (includeStatuses)
			{
				changes.AddRange(recipientStates[message.Id]
					.Select(state => SyncChangeFactory.RecipientState(scope, state, message.ChangeSequence)));
			}
			changes.AddRange(deviceStates[message.Id]
				.Select(state => SyncChangeFactory.DeviceState(scope, state, message.ChangeSequence)));
			groups.Add(new MessageGroup(message.MessageSequence, changes));

			AuthorKeyReference reference = new(
				message.SenderAccountId, message.ChatId, message.AuthorKeyId, message.AuthorKeyVersion);

			string referenceKey = $"{reference.AccountContextId}|{reference.ChatId}|{reference.AuthorKeyId}|{reference.AuthorKeyVersion}";
			if (!spkiCache.TryGetValue(referenceKey, out byte[]? spki))
			{
				// The server-authorized registry, never the package's own header - the same source live
				// delivery uses.
				byte[]? found = await authorKeys.FindSpkiAsync(reference, ct);
				if (found is null)
				{
					// An isolated unreadable record: reported with diagnostics and skipped, never delivered
					// without the key that proves its authorship ("Пропуснат изолиран повреден ... запис се
					// отчита с диагностика и не блокира останалия набор").
					logger.LogWarning(
						"Sync page skipped message {MessageId}: its author key reference is not bound to a key.", message.Id);
					continue;
				}

				spki = found;
				spkiCache[referenceKey] = spki;
			}

			if (!keys.TryGetValue(message.Id, out SyncMessageKeyEntity? keyRow))
			{
				logger.LogWarning("Sync page skipped message {MessageId}: no protected key row.", message.Id);
				continue;
			}

			MessageDelivery? delivery = await DeliverAsync(message, keyRow, reference, spki, scope, ct);
			if (delivery is null)
			{
				continue;
			}
			delivery = delivery with
			{
				ScopeSeen = recipientStates[message.Id].Select(s => s.ScopeSeen).FirstOrDefault(s => s is not null),
				RecipientAccountContextIds = recipientSets.GetValueOrDefault(message.Id),
				CanAuthorRevise = authorship.RevisableByAuthor(caller.AccountContextId, message),
			};

			changes.Insert(0, SyncChangeFactory.Message(scope, delivery, message.ChangeSequence));
		}

		return groups;
	}

	/// <summary>Unwraps the content key for one already-authorized message and leaves no plaintext copy behind.</summary>
	private async Task<MessageDelivery?> DeliverAsync(
		SyncMessageEntity message, SyncMessageKeyEntity keyRow, AuthorKeyReference reference, byte[] spki,
		SyncScopeContext scope, CancellationToken ct)
	{
		byte[] messageKey;
		try
		{
			messageKey = messageKeys.UnwrapForAuthorizedDelivery(keyRow, new MessageKeyAccessContext(message.Id, message.ChatId));
		}
		catch (Exception ex) when (ex is KeyContextMismatchException or KeyProtectionIntegrityException)
		{
			if (ex is KeyProtectionIntegrityException && !await masterSecretCheck.IsRightSecretAsync(db, keyRow.KeyVersion, ct))
			{
				// The message may open once the secret is corrected, so it may not be left out of a page that
				// the device takes as complete.
				logger.LogError(
					"Message {MessageId} is waiting: the mounted master secret version {Version} is wrong or not proven to be the right one.",
					message.Id, keyRow.KeyVersion);
				throw new MasterSecretUnavailableException($"Master secret version '{keyRow.KeyVersion}' is not proven to be the right one.", ex);
			}

			// The stored record itself is damaged and stays so: it is reported and left out, and the rest of
			// the permitted set still arrives.
			logger.LogWarning(ex, "Sync page skipped message {MessageId}: its protected key record is damaged.", message.Id);
			return null;
		}
		catch (MasterSecretUnavailableException ex)
		{
			if (!await keyStore.IsKnownVersionAsync(db, keyRow, ct))
			{
				logger.LogWarning(ex, "Sync page skipped message {MessageId}: its protected key record names an unknown master key version.", message.Id);
				return null;
			}

			// Nothing is wrong with the record, so it may not be left out: the device would take the page as
			// complete and never ask for this message again.
			logger.LogWarning(ex, "Message {MessageId} is waiting for its master secret.", message.Id);
			throw;
		}

		try
		{
			return new MessageDelivery(
				new MessageEnvelope(
					message.Id,
					message.ChatId,
					message.SenderAccountId,
					Seq(message.MessageSequence),
					// A message is immutable, so its version is its own position in the chat's change stream.
					Seq(message.ChangeSequence),
					RfcTimestamp.Format(message.CreatedAtUtc),
					message.SignedPackage),
				new MessageKeyGrant(message.Id, keyRow.KeyVersion, Base64Url.Encode(messageKey)),
				new AuthorVerificationKey(reference, Base64Url.Encode(spki)),
				scope.Scope);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(messageKey);
		}
	}

	/// <summary>
	/// Per-person logical statuses: today's rows for an active scope, and the stint's own frozen copies
	/// for an archive - "Публичните отметки ... в замразения чат остават непроменени", so an archive's
	/// view cannot drift with the chat's later life.
	///
	/// Exactly ONE record per (message, person) either way. The stored rows are per STINT, and a rejoined
	/// person legitimately holds more than one of them for the same message, so the live branch folds them
	/// through <see cref="PublicRecipientState"/> - the same fold the frozen capture uses. A frozen
	/// status can use the current fold's version only if its own version is missing and all public
	/// values still match.
	///
	/// Part 4d adds ONE record beside that fold rather than changing it:
	/// <see cref="MessageRecipientState.ScopeSeen"/>, what the SCOPE's own stint row says. It is the
	/// per-membership provenance a device's local unread effect needs and the fold structurally cannot
	/// carry; nothing about which mark is shown, or when, changes.
	/// </summary>
	private async Task<ILookup<string, MessageRecipientState>> FoldedRecipientStatesAsync(
		SyncScopeContext scope, string[] messageIds, string? scopeAccountId, CancellationToken ct)
	{
		if (scope.IsFrozen)
		{
			var frozen = await db.SyncMembershipMessageStatusSnapshots.AsNoTracking()
				.Where(s => s.MembershipId == scope.MembershipId && messageIds.Contains(s.MessageId))
				.Select(s => new { s.MessageId, s.RecipientAccountId, s.Version, s.ReceivedAtUtc, s.SeenAtUtc, s.SeenReason })
				.ToListAsync(ct);

			string[] missing = [.. frozen.Where(s => s.Version is null).Select(s => s.MessageId).Distinct(StringComparer.Ordinal)];
			Dictionary<(string, string), PublicRecipientState> current = [];
			if (missing.Length > 0)
			{
				var statuses = await db.SyncMessageRecipientStates.AsNoTracking()
					.Where(s => s.ChatId == scope.ChatId && missing.Contains(s.MessageId))
					.Select(s => new
					{
						s.MessageId,
						s.AccountId,
						State = new PublicRecipientState(s.Version, s.ReceivedAtUtc, s.SeenAtUtc, s.SeenReason, s.SeenAcceptedSequence),
					})
					.ToListAsync(ct);
				current = statuses.GroupBy(s => (s.MessageId, s.AccountId), s => s.State)
					.ToDictionary(g => g.Key, g => PublicRecipientState.Fold(g));
			}

			return frozen.ToLookup(
				s => s.MessageId,
				s => new MessageRecipientState(
					s.MessageId,
					s.RecipientAccountId,
					Seq(s.Version ?? (current.TryGetValue((s.MessageId, s.RecipientAccountId), out var state)
						&& state.ReceivedAtUtc == s.ReceivedAtUtc
						&& state.SeenAtUtc == s.SeenAtUtc
						&& state.SeenReason == s.SeenReason ? state.Version : 0)),
					s.ReceivedAtUtc is DateTime received ? RfcTimestamp.Format(received) : null,
					Seen(s.SeenAtUtc, s.SeenReason)),
				StringComparer.Ordinal);
		}

		var rows = await db.SyncMessageRecipientStates.AsNoTracking()
			.Where(s => s.ChatId == scope.ChatId && messageIds.Contains(s.MessageId))
			.Select(s => new
			{
				s.MessageId,
				s.AccountId,
				s.MembershipId,
				s.Version,
				s.ReceivedAtUtc,
				s.SeenAtUtc,
				s.SeenReason,
				s.SeenAcceptedSequence,
				s.SeenScopeSequence,
				s.SeenScopeNeverCounted,
				Superseded = s.Membership.Account.EndedAtUtc != null,
			})
			.ToListAsync(ct);

		// A superseded context's row stays exactly while the context is still one of the message's
		// recipients, so the states and the recipient set name the same people.
		string[] withSuperseded = [.. rows
			.Where(r => r.Superseded && !string.Equals(r.AccountId, scopeAccountId, StringComparison.Ordinal))
			.Select(r => r.MessageId)
			.Distinct(StringComparer.Ordinal)];
		IReadOnlyDictionary<string, IReadOnlyList<string>> recipientsOf = withSuperseded.Length == 0
			? new Dictionary<string, IReadOnlyList<string>>()
			: await ActiveRecipientSetsAsync(scope.ChatId, await db.SyncMessages.AsNoTracking()
				.Where(m => m.ChatId == scope.ChatId && withSuperseded.Contains(m.Id))
				.Select(m => new MessageFacts(m.Id, m.SenderAccountId, m.MessageSequence))
				.ToListAsync(ct), ct);
		var live = rows.Where(r => !r.Superseded
			|| string.Equals(r.AccountId, scopeAccountId, StringComparison.Ordinal)
			|| (recipientsOf.TryGetValue(r.MessageId, out IReadOnlyList<string>? recipients) && recipients.Contains(r.AccountId, StringComparer.Ordinal)));

		// One canonical state per (message, person), never one per stint row: a public mark is one fact
		// about one person, and emitting the rows of a rejoined person separately would let a surface
		// show the same person twice - with the second record contradicting the first.
		List<MessageRecipientState> result = live
			.GroupBy(s => (s.MessageId, s.AccountId))
			.Select(rows =>
			{
				PublicRecipientState state = PublicRecipientState.Fold(rows.Select(
					r => new PublicRecipientState(r.Version, r.ReceivedAtUtc, r.SeenAtUtc, r.SeenReason, r.SeenAcceptedSequence)));

				// Part 4d: the one PER-STINT fact a reader cannot derive from the fold above - what THIS
				// scope's OWN row says. Stated only when the server is really speaking about that row:
				// a live (non-frozen) scope, and the caller's own account, so it is never somebody
				// else's per-stint detail and never an archive's view of a chat that moved on. Present
				// with a null sequence is the meaningful answer "that row carries no mark", which is
				// what lets a reader tell it apart from "nobody said"; absent is always the second.
				//
				// The sequence is the row's OWN transition (SeenScopeSequence), never the canonical
				// SeenAcceptedSequence, which ApplyFirstSyncSeenAsync copies forward from an older
				// stint and which therefore names a transaction that never touched this one. A mark
				// without its reason is not a usable mark, and a pre-provenance row has no transition
				// to state - both answer a null sequence. See ScopeSeenProvenance.
				bool ownScope = scopeAccountId is not null
					&& string.Equals(rows.Key.AccountId, scopeAccountId, StringComparison.Ordinal);
				var ownRow = !ownScope
					? null
					: rows.FirstOrDefault(r =>
						string.Equals(r.MembershipId, scope.MembershipId, StringComparison.Ordinal));
				// A mark without its reason is not a usable mark, which is the same pair rule the fold
				// applies - so "this row carries a Seen" is decided exactly as it is everywhere else.
				bool ownSeen = ownRow is not null && ownRow.SeenAtUtc is not null && ownRow.SeenReason is not null;

				return new MessageRecipientState(
					rows.Key.MessageId,
					rows.Key.AccountId,
					Seq(state.Version),
					state.ReceivedAtUtc is DateTime received ? RfcTimestamp.Format(received) : null,
					Seen(state.SeenAtUtc, state.SeenReason),
					ownScope
						? new ScopeSeenProvenance(
							scope.MembershipId,
							ownSeen,
							ownSeen && ownRow!.SeenScopeSequence is long transition
								&& transition >= SyncSequenceConventions.FirstSequence
								? Seq(transition)
								: null,
							Seq(ownRow?.Version ?? 0),
							ownSeen ? ownRow!.SeenScopeNeverCounted : false)
						: null);
			})
			.ToList();

		// New unread messages need not yet have any recipient-state row. State absence in a complete
		// history page is useful evidence only when explicitly scoped; never synthesize a sender as its
		// own recipient. The bounded query uses the already-authorized message ids supplied to this method.
		if (scopeAccountId is not null)
		{
			HashSet<string> stated = result.Where(s => s.ScopeSeen is not null)
				.Select(s => s.MessageId).ToHashSet(StringComparer.Ordinal);
			List<string> incoming = await db.SyncMessages.AsNoTracking()
				.Where(m => m.ChatId == scope.ChatId && messageIds.Contains(m.Id)
					&& m.SenderAccountId != scopeAccountId)
				.Select(m => m.Id).ToListAsync(ct);
			foreach (string messageId in incoming.Where(id => !stated.Contains(id)))
			{
				result.Add(new MessageRecipientState(messageId, scopeAccountId, "0", null, null,
					new ScopeSeenProvenance(scope.MembershipId, false, null, "0", false)));
			}
		}

		return result.ToLookup(s => s.MessageId, StringComparer.Ordinal);
	}

	private async Task<ILookup<string, MessageRecipientState>> RecipientStatesAsync(
		SyncScopeContext scope, string[] messageIds, CancellationToken ct)
	{
		// Part 4d: whose per-stint row this page may speak about - the scope's own stint belongs to
		// exactly one account, and that is the only account whose row-level detail this caller is
		// entitled to (and the only one it has any use for). One keyed read per page.
		string? scopeAccountId = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.Id == scope.MembershipId)
			.Select(m => m.AccountId)
			.FirstOrDefaultAsync(ct);

		ILookup<string, MessageRecipientState> states = await FoldedRecipientStatesAsync(scope, messageIds, scopeAccountId, ct);
		return await WithSupersededContextsAsync(scope, scopeAccountId, states, ct);
	}

	/// <summary>
	/// "Получателите се броят по хора": a person's earlier context stays a recipient of its old messages,
	/// in a delivered recipient set or a state row, until the person's fresh context is counted for the
	/// same message (<see cref="MessageRecipients"/>). Once the fresh context reports about that message,
	/// the author's copy of its state names the earlier contexts it replaces, so the device can retire
	/// them instead of counting the person twice. Only the author's own messages, and only a current
	/// context naming ended contexts of the same person in this chat.
	/// </summary>
	private async Task<ILookup<string, MessageRecipientState>> WithSupersededContextsAsync(
		SyncScopeContext scope, string? scopeAccountId, ILookup<string, MessageRecipientState> states, CancellationToken ct)
	{
		if (scopeAccountId is null)
		{
			return states;
		}

		string[] recipients = [.. states.SelectMany(g => g)
			.Select(s => s.RecipientAccountContextId)
			.Where(id => !string.Equals(id, scopeAccountId, StringComparison.Ordinal))
			.Distinct(StringComparer.Ordinal)];
		if (recipients.Length == 0)
		{
			return states;
		}

		var superseded = await (
			from recipient in db.SyncAccounts.AsNoTracking()
			where recipients.Contains(recipient.Id) && recipient.EndedAtUtc == null
			from stint in db.SyncMemberships.AsNoTracking()
			where stint.ChatId == scope.ChatId
				&& stint.Account.EndedAtUtc != null
				&& stint.Account.LegacyUserId == recipient.LegacyUserId
				&& stint.AccountId != recipient.Id
			select new { Recipient = recipient.Id, Superseded = stint.AccountId })
			.Distinct()
			.ToListAsync(ct);
		if (superseded.Count == 0)
		{
			return states;
		}

		string[] messageIds = [.. states.Select(g => g.Key)];
		HashSet<string> own = new(await db.SyncMessages.AsNoTracking()
			.Where(m => m.ChatId == scope.ChatId && messageIds.Contains(m.Id) && m.SenderAccountId == scopeAccountId)
			.Select(m => m.Id)
			.ToListAsync(ct), StringComparer.Ordinal);

		ILookup<string, string> byRecipient = superseded.ToLookup(s => s.Recipient, s => s.Superseded, StringComparer.Ordinal);
		return states.SelectMany(g => g)
			.Select(s => own.Contains(s.MessageId) && byRecipient.Contains(s.RecipientAccountContextId)
				? s with { SupersededAccountContextIds = [.. byRecipient[s.RecipientAccountContextId].Order(StringComparer.Ordinal)] }
				: s)
			.ToLookup(s => s.MessageId, StringComparer.Ordinal);
	}

	/// <summary>
	/// The recipient set of each message for its AUTHOR's own scope: the people entitled to it, author
	/// excluded, plus anyone who has already reported something about it - the denominator of the group
	/// proportions (<see cref="MessageRecipients"/>). An active scope answers with today's rights through
	/// the same participant check acceptance counts unread with
	/// (<see cref="IChatAccessAuthority.DescribeParticipantsAsync"/>), so a removed member whose archive
	/// covers a message stays in its set and a member added later is in it only for the history shared
	/// with it. A frozen scope answers from its own freeze-time status snapshot, which already holds one
	/// row per entitled person.
	///
	/// Callers pass only messages the scope's own account wrote: nobody else is told who may read what.
	/// </summary>
	public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> RecipientSetsAsync(
		SyncScopeContext scope, IReadOnlyList<SyncMessageEntity> ownMessages, CancellationToken ct)
	{
		if (ownMessages.Count == 0)
		{
			return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
		}

		if (!scope.IsFrozen)
		{
			return await ActiveRecipientSetsAsync(
				scope.ChatId, [.. ownMessages.Select(m => new MessageFacts(m.Id, m.SenderAccountId, m.MessageSequence))], ct);
		}

		string[] ids = [.. ownMessages.Select(m => m.Id)];
		var frozen = await db.SyncMembershipMessageStatusSnapshots.AsNoTracking()
			.Where(s => s.MembershipId == scope.MembershipId && ids.Contains(s.MessageId))
			.Select(s => new { s.MessageId, s.RecipientAccountId })
			.ToListAsync(ct);

		Dictionary<string, IReadOnlyList<string>> result = new(StringComparer.Ordinal);
		foreach (SyncMessageEntity message in ownMessages)
		{
			result[message.Id] = [.. frozen
				.Where(s => string.Equals(s.MessageId, message.Id, StringComparison.Ordinal)
					&& !string.Equals(s.RecipientAccountId, message.SenderAccountId, StringComparison.Ordinal))
				.Select(s => s.RecipientAccountId)
				.Distinct(StringComparer.Ordinal)
				.Order(StringComparer.Ordinal)];
		}

		return result;
	}

	private sealed record MessageFacts(string Id, string SenderAccountId, long MessageSequence);

	/// <summary>Today's recipients of each message, whoever wrote it.</summary>
	private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ActiveRecipientSetsAsync(
		string chatId, IReadOnlyList<MessageFacts> messages, CancellationToken ct)
	{
		Dictionary<string, IReadOnlyList<string>> result = new(StringComparer.Ordinal);
		if (messages.Count == 0
			|| !int.TryParse(chatId, NumberStyles.None, CultureInfo.InvariantCulture, out int legacyChatId))
		{
			return result;
		}

		IReadOnlyList<ChatParticipantAccess> participants = await authority.DescribeParticipantsAsync(legacyChatId, ct);
		IReadOnlyList<ChatParticipantAccess> superseded = await authority.DescribeSupersededParticipantsAsync(legacyChatId, ct);

		string[] ids = [.. messages.Select(m => m.Id)];
		ILookup<string, MessageRecipients.Reporter> reported = (await db.SyncMessageRecipientStates.AsNoTracking()
				.Where(s => s.ChatId == chatId && ids.Contains(s.MessageId))
				.Select(s => new { s.MessageId, s.AccountId, s.Membership.Account.LegacyUserId, Superseded = s.Membership.Account.EndedAtUtc != null })
				.ToListAsync(ct))
			.ToLookup(s => s.MessageId, s => new MessageRecipients.Reporter(s.AccountId, s.LegacyUserId, s.Superseded), StringComparer.Ordinal);

		string[] senders = [.. messages.Select(m => m.SenderAccountId).Distinct(StringComparer.Ordinal)];
		Dictionary<string, int> senderLegacyUser = await db.SyncAccounts.AsNoTracking()
			.Where(a => senders.Contains(a.Id))
			.ToDictionaryAsync(a => a.Id, a => a.LegacyUserId, StringComparer.Ordinal, ct);

		foreach (MessageFacts message in messages)
		{
			result[message.Id] = MessageRecipients.Of(
				message.MessageSequence,
				message.SenderAccountId,
				senderLegacyUser.TryGetValue(message.SenderAccountId, out int user) ? user : null,
				participants,
				superseded,
				reported[message.Id]);
		}

		return result;
	}

	/// <summary>
	/// One recipient's state for one message, resolved the same way as a whole page's: today's folded
	/// state, or the archive's frozen copy. The pick below is unambiguous rather than arbitrary -
	/// <see cref="RecipientStatesAsync"/> answers at most one record per person per message.
	/// </summary>
	public async Task<MessageRecipientState?> RecipientStateAsync(
		SyncScopeContext scope, string messageId, string recipientAccountId, CancellationToken ct)
	{
		ILookup<string, MessageRecipientState> states = await RecipientStatesAsync(scope, [messageId], ct);
		return states[messageId].FirstOrDefault(s =>
			string.Equals(s.RecipientAccountContextId, recipientAccountId, StringComparison.Ordinal));
	}

	/// <summary>This device's own progress for one message, or null when it has reported nothing about it.</summary>
	public Task<MessageDeviceState?> OwnDeviceStateAsync(SyncCallerIdentity caller, string messageId, CancellationToken ct) =>
		DeviceStateAsync(caller.Device, messageId, ct);

	/// <summary>
	/// One named device's own progress for one message, for the surface that is not the device itself -
	/// live delivery, which addresses the registration/local instance the receipt came from. Same single
	/// mapping as the page's, so a live event and a page cannot describe the same row differently.
	/// </summary>
	public async Task<MessageDeviceState?> DeviceStateAsync(DeviceContext device, string messageId, CancellationToken ct)
	{
		ILookup<string, MessageDeviceState> states = await DeviceStatesAsync(device, [messageId], ct);
		return states[messageId].FirstOrDefault();
	}

	private static RecipientSeen? Seen(DateTime? seenAtUtc, SyncSeenReason? reason) =>
		seenAtUtc is DateTime seen && reason is SyncSeenReason seenReason
			? new RecipientSeen(
				seenReason switch
				{
					SyncSeenReason.HistoryShared => SeenReason.HistoryShared,
					SyncSeenReason.OwnSend => SeenReason.OwnSend,
					_ => SeenReason.Observed,
				},
				RfcTimestamp.Format(seen))
			: null;

	/// <summary>
	/// Only the CALLER's own device rows. Device progress is per registration and local instance and is
	/// nobody else's business - the person's public marks are the recipient states above.
	/// </summary>
	private async Task<ILookup<string, MessageDeviceState>> DeviceStatesAsync(
		DeviceContext device, string[] messageIds, CancellationToken ct)
	{
		var states = await db.SyncMessageDeviceStates.AsNoTracking()
			.Where(s => s.LocalInstanceId == device.LocalInstanceId
				&& s.DeviceRegistrationId == device.DeviceRegistrationId
				&& messageIds.Contains(s.MessageId))
			.Select(s => new { s.MessageId, s.Version, s.CiphertextStoredAtUtc, s.ReceivedAtUtc, s.ObservedSeenAtUtc })
			.ToListAsync(ct);

		return states.ToLookup(
			s => s.MessageId,
			s => new MessageDeviceState(
				s.MessageId,
				device,
				Seq(s.Version),
				s.CiphertextStoredAtUtc is DateTime stored ? RfcTimestamp.Format(stored) : null,
				s.ReceivedAtUtc is DateTime received ? RfcTimestamp.Format(received) : null,
				s.ObservedSeenAtUtc is DateTime observed ? RfcTimestamp.Format(observed) : null),
			StringComparer.Ordinal);
	}

	/// <summary>The chat as this scope is entitled to see it: today's state for an active stint, the stint's own exit snapshot for an archive.</summary>
	public async Task<ChatSnapshot?> ChatSnapshotAsync(SyncScopeContext scope, CancellationToken ct) =>
		(await ChatSnapshotsAsync([scope], ct)).GetValueOrDefault(scope.MembershipId);

	/// <summary>
	/// <see cref="ChatSnapshotAsync"/> for a catalog page, keyed by membership id; a scope without a
	/// readable projection is absent. The send right is read once per account for the whole page.
	/// </summary>
	public async Task<IReadOnlyDictionary<string, ChatSnapshot>> ChatSnapshotsAsync(
		IReadOnlyList<SyncScopeContext> scopes, CancellationToken ct)
	{
		List<(SyncScopeContext Scope, ChatSnapshot Snapshot, int? LegacyChatId)> built = [];
		foreach (SyncScopeContext scope in scopes.DistinctBy(s => s.MembershipId, StringComparer.Ordinal))
		{
			if (await SnapshotWithoutSendRightAsync(scope, ct) is ChatSnapshot snapshot)
			{
				int? legacyChatId = !scope.IsFrozen
					&& int.TryParse(snapshot.ChatId, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : null;
				built.Add((scope, snapshot, legacyChatId));
			}
		}

		// Today's right of each scope's own account, not the session's fixed view: a block or a removed
		// contact closes new personal correspondence at once, and an archive never sends.
		Dictionary<string, IReadOnlyDictionary<int, ChatAccess>> rights = new(StringComparer.Ordinal);
		foreach (var byAccount in built.Where(b => b.LegacyChatId is not null)
			.GroupBy(b => b.Snapshot.Unread.AccountContextId, StringComparer.Ordinal))
		{
			rights[byAccount.Key] = await authority.GetManyForAccountAsync(
				byAccount.Key, [.. byAccount.Select(b => b.LegacyChatId!.Value)], ct);
		}

		Dictionary<string, ChatSnapshot> result = new(StringComparer.Ordinal);
		foreach ((SyncScopeContext scope, ChatSnapshot snapshot, int? legacyChatId) in built)
		{
			result[scope.MembershipId] = snapshot with
			{
				CanSendNewMessages = legacyChatId is int chat && rights[snapshot.Unread.AccountContextId][chat].CanSendNewMessages,
			};
		}

		return result;
	}

	private async Task<ChatSnapshot?> SnapshotWithoutSendRightAsync(SyncScopeContext scope, CancellationToken ct)
	{
		SyncChatEntity? chat = await db.SyncChats.AsNoTracking().FirstOrDefaultAsync(c => c.Id == scope.ChatId, ct);
		if (chat is null)
		{
			return null;
		}

		MembershipSnapshot? membership = await MembershipSnapshotAsync(scope, ct);
		if (membership is null)
		{
			return null;
		}

		UnreadState unread = await UnreadAsync(scope, ct);
		List<string> members;
		string name;
		ChatKind kind;

		if (scope.IsFrozen)
		{
			SyncMembershipMetadataSnapshotEntity? snapshot = await db.SyncMembershipMetadataSnapshots.AsNoTracking()
				.FirstOrDefaultAsync(s => s.MembershipId == scope.MembershipId, ct);

			members = await db.SyncMembershipMetadataSnapshotMembers.AsNoTracking()
				.Where(m => m.MembershipId == scope.MembershipId)
				.Select(m => m.ParticipantAccountId)
				.ToListAsync(ct);

			name = snapshot?.ChatName ?? chat.Name ?? string.Empty;
			kind = Kind(snapshot?.ChatKindAtSnapshot ?? chat.Kind);
		}
		else
		{
			members = await db.SyncMemberships.AsNoTracking()
				.Where(m => m.ChatId == scope.ChatId && m.State == SyncMembershipState.Active && m.Account.EndedAtUtc == null)
				.Select(m => m.AccountId)
				.Distinct()
				.ToListAsync(ct);

			name = chat.Name ?? string.Empty;
			kind = Kind(chat.Kind);
		}

		// The newest message this scope may actually read, which is what a catalog entry previews. Only
		// the sequence space: a legacy message has no v1 identity and is served by the stage-08 legacy
		// history surface, not by this stream.
		long messageBound = await MessageBoundAsync(scope, ct);
		var last = await PermittedMessagesAsync(scope, from: 0, through: messageBound, limit: 1, newestFirst: true, ct);

		return new ChatSnapshot(
			chat.Id,
			// The chat's own fixed position in this session: a later page can never replace it with an
			// older view, and a frozen scope's version is the position it was frozen at.
			Seq(scope.ThroughChangeSequence),
			kind,
			name,
			members,
			[membership],
			unread,
			last.Count > 0 ? last[0].Id : null,
			last.Count > 0 ? RfcTimestamp.Format(last[0].CreatedAtUtc) : null,
			CanSendNewMessages: false);
	}

	/// <summary>
	/// The caller's OWN stint, with the disjoint ranges it may read. Other participants' grants are
	/// deliberately absent: a chat snapshot says who is in the chat, never what each of them may read.
	/// </summary>
	public async Task<MembershipSnapshot?> MembershipSnapshotAsync(SyncScopeContext scope, CancellationToken ct)
	{
		SyncMembershipEntity? stint = await db.SyncMemberships.AsNoTracking()
			.FirstOrDefaultAsync(m => m.Id == scope.MembershipId && m.ChatId == scope.ChatId, ct);

		if (stint is null)
		{
			return null;
		}

		// An open grant is stated as open, not cut at this session's bound: the messages the server
		// delivers later on the same connection are permitted by it. An ended stint has no open end.
		bool open = !scope.IsFrozen && stint.State == SyncMembershipState.Active;
		long messageBound = await MessageBoundAsync(scope, ct);
		List<(long From, long Through, long? FrozenAt)> grants = await GrantsAsync(
			scope.MembershipId, open ? long.MaxValue : messageBound, ct);

		List<HistoryRange> ranges =
		[
			.. grants
				.Where(g => g.Through >= g.From)
				.Select(g => new HistoryRange(
					Seq(g.From),
					open && g.Through == long.MaxValue ? SyncProtocol.OpenRangeEnd : Seq(Math.Min(g.Through, messageBound)),
					// A frozen range's snapshot identity IS its own stint (see
					// SyncMembershipHistoryGrantEntity); a still-open one is resolved at this session's
					// fixed view, which is the only snapshot it has.
					g.FrozenAt is null ? scope.SnapshotId : scope.MembershipId,
					g.FrozenAt is long frozen ? Seq(frozen) : null)),
		];

		return new MembershipSnapshot(
			scope.Scope,
			Seq(stint.RightsVersion),
			stint.State == SyncMembershipState.Frozen ? MembershipState.Frozen : MembershipState.Active,
			ranges,
			scope.IsFrozen ? scope.MembershipId : scope.SnapshotId);
	}

	/// <summary>
	/// This stint's unread counter. A stint that has never been incremented has no row; the answer is
	/// then an explicit zero at version 0, because a catalog entry always states the count it knows.
	///
	/// Part 4d: the count is also given its PROVENANCE, and it is carried ON THE ROW rather than derived
	/// here. Every writer of that row records, inside its own transaction and while holding the chat's
	/// counter row, the chat change position its value accounts for
	/// (<c>SyncUnreadStateEntity.AccountedThroughChangeSequence</c>). Reading the chat's live maximum
	/// here instead would give only an UPPER bound - the count could be older than it - and the position
	/// the change is delivered at gives only a LOWER one; both leave an interval in which a reader can
	/// decide neither "still counted" nor "already excluded". The stored marker is exact in both
	/// directions, which is the whole point (see the contract comment and the client's
	/// docs/unread-reconciliation.md).
	///
	/// A stint that has never been written has no row and therefore no marker: an explicit zero at
	/// version 0 with "unknown" provenance, which a reader answers by publishing no overlay.
	/// </summary>
	public async Task<UnreadState> UnreadAsync(SyncScopeContext scope, CancellationToken ct)
	{
		var row = await db.SyncUnreadStates.AsNoTracking()
			.Where(u => u.MembershipId == scope.MembershipId)
			.Select(u => new
			{
				u.Version,
				u.Count,
				u.OldestUnreadMessageId,
				u.LatestUnreadMessageId,
				u.LatestUnreadCreatedAtUtc,
				u.AccountedThroughChangeSequence,
				u.AccountedThroughUnreadVersion,
				u.Membership.AccountId,
			})
			.FirstOrDefaultAsync(ct);

		string accountId = row?.AccountId ?? await db.SyncMemberships.AsNoTracking()
			.Where(m => m.Id == scope.MembershipId)
			.Select(m => m.AccountId)
			.FirstAsync(ct);

		return new UnreadState(
			scope.ChatId,
			accountId,
			scope.MembershipId,
			Seq(row?.Version ?? 0),
			Seq(row?.Count ?? 0),
			row?.OldestUnreadMessageId,
			row?.LatestUnreadMessageId,
			row?.LatestUnreadCreatedAtUtc is DateTime latest ? RfcTimestamp.Format(latest) : null,
			row?.AccountedThroughChangeSequence is long accounted
				&& row.AccountedThroughUnreadVersion == row.Version ? Seq(accounted) : null);
	}

	/// <summary>
	/// One durable membership event, with the actor resolved per RECIPIENT: "ActorAccountContextId is
	/// null whenever unauthorized, and always null for a Removed event delivered to the removed subject"
	/// - the removed person learns that they were removed, never by whom. Null for an event outside the
	/// scope's own period (<see cref="StintPeriod"/>).
	/// </summary>
	public async Task<MembershipEvent?> MembershipEventAsync(
		SyncScopeContext scope, string membershipId, SyncMembershipEventKind kind, long position, DateTime occurredAtUtc,
		string recipientAccountId, CancellationToken ct)
	{
		if (!string.Equals(membershipId, scope.MembershipId, StringComparison.Ordinal))
		{
			StintPeriod? period = await db.SyncMemberships.AsNoTracking()
				.Where(m => m.Id == scope.MembershipId)
				.Select(m => new StintPeriod(
					m.StartedAtChangeSequence,
					m.MetadataSnapshot == null ? (long?)null : m.MetadataSnapshot.CapturedAtChangeSequence,
					m.CreatedAtUtc,
					m.EndedAtUtc))
				.FirstOrDefaultAsync(ct);
			if (period is { From: null })
			{
				period = await WithStartAsync(
					period, scope.ChatId, await UnrecordedMembershipStarts.ReadAsync(db, scope.ChatId, ct), ct);
			}
			if (period is null || !period.Contains(position, occurredAtUtc))
			{
				return null;
			}
		}

		var stint = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.Id == membershipId && m.ChatId == scope.ChatId)
			.Select(m => new { m.AccountId, m.AddedByAccountId, m.EndedByAccountId })
			.FirstOrDefaultAsync(ct);

		if (stint is null)
		{
			return null;
		}

		string? actor = kind switch
		{
			SyncMembershipEventKind.Added => stint.AddedByAccountId,
			SyncMembershipEventKind.Removed => stint.EndedByAccountId,
			// A voluntary departure is the subject's own act, which is exactly what distinguishes it from
			// a removal even on a newly restored device.
			_ => stint.AccountId,
		};

		if (kind == SyncMembershipEventKind.Removed && string.Equals(recipientAccountId, stint.AccountId, StringComparison.Ordinal))
		{
			actor = null;
		}

		return new MembershipEvent(
			scope.Scope,
			kind switch
			{
				SyncMembershipEventKind.Left => MembershipEventKind.Left,
				SyncMembershipEventKind.Removed => MembershipEventKind.Removed,
				_ => MembershipEventKind.Added,
			},
			stint.AccountId,
			actor,
			RfcTimestamp.Format(occurredAtUtc));
	}

	/// <summary>
	/// The membership events a full restoration recovers for this scope, derived from the STINT ROWS -
	/// not from the change journal, which is a liveness mechanism and may be pruned. Each stint carries
	/// its own join (and, once ended, its own departure) with the actor that caused it, so the events are
	/// recoverable for as long as the memberships themselves are: "MembershipEvent is a durable,
	/// history-recoverable system event ... permitted system events remain recoverable in history."
	///
	/// A caller sees its own stint's events - including its own removal, which is exactly the event the
	/// contract insists is kept for the subject - and the events of other participants that happened
	/// inside its own period (<see cref="StintPeriod"/>).
	/// </summary>
	public async Task<IReadOnlyList<(string MembershipId, MembershipEvent Event)>> RecoverableMembershipEventsAsync(
		SyncScopeContext scope, string recipientAccountId, CancellationToken ct)
	{
		// Before the stints: retention moves these positions to the stint rows, so a start is in one of the two.
		IReadOnlyDictionary<DateTime, long?> unrecorded = await UnrecordedMembershipStarts.ReadAsync(db, scope.ChatId, ct);
		var stints = await db.SyncMemberships.AsNoTracking()
			.Where(m => m.ChatId == scope.ChatId)
			.Select(m => new
			{
				m.Id,
				m.AccountId,
				m.CreatedAtUtc,
				m.EndedAtUtc,
				m.EndReason,
				m.AddedByAccountId,
				m.EndedByAccountId,
				StartedAt = m.StartedAtChangeSequence,
				EndedAt = m.MetadataSnapshot == null ? (long?)null : m.MetadataSnapshot.CapturedAtChangeSequence,
			})
			.ToListAsync(ct);

		var own = stints.FirstOrDefault(s => s.Id == scope.MembershipId);
		if (own is null)
		{
			return [];
		}

		StintPeriod period = new(own.StartedAt, own.EndedAt, own.CreatedAtUtc, own.EndedAtUtc);
		if (period.From is null)
		{
			period = await WithStartAsync(period, scope.ChatId, unrecorded, ct);
		}
		bool Visible(string membershipId, long? position, DateTime at) =>
			string.Equals(membershipId, scope.MembershipId, StringComparison.Ordinal) || period.Contains(position, at);

		List<(string MembershipId, long? Position, DateTime At, MembershipEvent Event)> events = [];
		foreach (var stint in stints)
		{
			long? startedAt = stint.StartedAt ?? unrecorded.GetValueOrDefault(stint.CreatedAtUtc);
			if (Visible(stint.Id, startedAt, stint.CreatedAtUtc))
			{
				events.Add((stint.Id, startedAt, stint.CreatedAtUtc, new MembershipEvent(
					scope.Scope, MembershipEventKind.Added, stint.AccountId, stint.AddedByAccountId, RfcTimestamp.Format(stint.CreatedAtUtc))));
			}

			if (stint.EndedAtUtc is not DateTime endedAt || !Visible(stint.Id, stint.EndedAt, endedAt))
			{
				continue;
			}

			bool removed = stint.EndReason == SyncMembershipEndReason.Removed;
			events.Add((stint.Id, stint.EndedAt, endedAt, new MembershipEvent(
				scope.Scope,
				removed ? MembershipEventKind.Removed : MembershipEventKind.Left,
				stint.AccountId,
				// "always null for a Removed event delivered to the removed subject" - the removed person
				// learns that they were removed, never by whom. A voluntary departure is the subject's own
				// act, so its actor is the subject and the two stay distinguishable.
				removed
					? (string.Equals(recipientAccountId, stint.AccountId, StringComparison.Ordinal) ? null : stint.EndedByAccountId)
					: stint.AccountId,
				RfcTimestamp.Format(endedAt))));
		}

		// An event without a position stands before the first one that has a position and a later time.
		return
		[
			.. events
				.OrderBy(e => e.Position ?? events.Where(o => o.Position is not null && o.At > e.At).Min(o => o.Position) ?? long.MaxValue)
				.ThenBy(e => e.Position is not null)
				.ThenBy(e => e.At)
				.ThenBy(e => e.MembershipId, StringComparer.Ordinal)
				.Select(e => (e.MembershipId, e.Event)),
		];
	}

	private async Task<StintPeriod> WithStartAsync(
		StintPeriod period, string chatId, IReadOnlyDictionary<DateTime, long?> unrecorded, CancellationToken ct) =>
		unrecorded.GetValueOrDefault(period.FromUtc) is long start
			? period with { From = start }
			: period with
			{
				PrunedThrough = await db.SyncChatSequenceCounters.AsNoTracking()
					.Where(c => c.ChatId == chatId)
					.Select(c => c.PrunedThroughChangeSequence)
					.FirstAsync(ct),
			};

	/// <summary>
	/// The messages of one scope inside its own history grants, ordered by message sequence. This is the
	/// only place a v1 message is selected for reading, so the grant ranges are the one authority for
	/// what a stint may see - an added member never reaches before its own range, and a frozen one never
	/// past the position it was frozen at.
	/// </summary>
	public async Task<List<SyncMessageEntity>> PermittedMessagesAsync(
		SyncScopeContext scope, long from, long through, int limit, bool newestFirst, CancellationToken ct)
	{
		List<(long From, long Through, long? FrozenAt)> grants = await GrantsAsync(scope.MembershipId, through, ct);
		if (grants.Count == 0 || through <= 0)
		{
			return [];
		}

		// One bounded query PER permitted range, merged in memory: a stint holds a handful of disjoint
		// ranges (a rejoin's archive plus its newly shared period), and the gap between them - the period
		// nobody shared - simply matches nothing, so it is absent rather than filled in.
		List<SyncMessageEntity> found = [];
		foreach ((long From, long Through, long? FrozenAt) grant in grants)
		{
			long lower = Math.Max(from, grant.From);
			long upper = Math.Min(through, grant.Through);
			if (upper < lower)
			{
				continue;
			}

			IQueryable<SyncMessageEntity> query = db.SyncMessages.AsNoTracking()
				.Where(m => m.ChatId == scope.ChatId
					&& m.MessageSequence >= lower
					&& m.MessageSequence <= upper
					&& m.ChangeSequence <= scope.ThroughChangeSequence);

			found.AddRange(await (newestFirst
					? query.OrderByDescending(m => m.MessageSequence)
					: query.OrderBy(m => m.MessageSequence))
				.Take(limit)
				.ToListAsync(ct));
		}

		return
		[
			.. (newestFirst
					? found.OrderByDescending(m => m.MessageSequence)
					: found.OrderBy(m => m.MessageSequence))
				.Take(limit),
		];
	}

	private static ChatKind Kind(SyncChatKind kind) => kind == SyncChatKind.Group ? ChatKind.Group : ChatKind.Direct;

	private static ILookup<string, T> EmptyLookup<T>() => Array.Empty<T>().ToLookup(_ => string.Empty, StringComparer.Ordinal);
}
