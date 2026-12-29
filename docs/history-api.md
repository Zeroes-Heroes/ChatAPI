# Server sync and history (stage 13)

plan/13-history-api.md. The server half of a sync: the handshake that fixes what one connection will
download, the HTTP pages that deliver it, the position exchanges that make it ready, and the bounded
cleanup that keeps the journals from growing without ever costing recoverability. The client halves are
stages 14/15; nothing here depends on them.

## Surfaces

| Surface | Where | Answers |
| --- | --- | --- |
| `sync-handshake` | `BaseHub` | `SyncHandshakeResponse`: catalog boundary, up-to-ten priority chat ids, boundary cursor, rights version, Full/Delta |
| `sync-boundary-page` | `BaseHub` | `SyncBoundaryPage` over the fixed scope set, 1..25 per page |
| `sync-exchange-positions` | `BaseHub` | `SyncPositionBatchResult` for Resume / Acknowledge / Check |
| `sync-readiness` | `BaseHub` | `SyncReadiness` (global flags only) |
| `POST /sync/v1/catalog` | `SyncController` | the account's chats, memberships, unread and metadata |
| `POST /sync/v1/history` | `SyncController` | one chat scope's permitted messages with keys and statuses |
| `POST /sync/v1/delta` | `SyncController` | one stream's changes since the position this device uploaded |

Every one of them exchanges the v1 DTOs with `SyncProtocol.CreateJsonOptions()` - the hub as JSON
strings, the controller by reading the raw body and writing the raw answer - so the contract's encoding
and its byte caps hold on the real wire bytes rather than on whatever a transport's default serializer
would produce.

## What the handshake fixes, and why it holds

The handshake runs inside `TrustedMutation` (account → device → session locks) and then takes the
account's **catalog counter row** `FOR UPDATE`. Every membership grant and every freeze for that account
allocates its catalog sequence from exactly that row, so while it is held no rights change of this
account can commit. The captured set, the catalog boundary and the rights version are therefore one
consistent snapshot. The membership module reaches that same row last, after the chat row this
transaction never takes, so the two can never deadlock.

What is written, durably, in that one transaction:

* `SyncSessions` - the session, its connection, its mode, its snapshot id, the catalog boundary and the
  rights version (which **is** the account's catalog position: that number moves exactly when access
  does).
* `SyncSessionBoundaries` - one row per stint the account holds, with that scope's fixed upper bound in
  the chat's change-sequence space. A **frozen** stint's bound is the position it was frozen at; an
  archive cannot grow. `Ordinal` is the enumeration order - priority scopes first - and is what the
  boundary pages and the full catalog page through.
* One `SyncCursors` row: the boundary cursor handed back.

Mode is `Full` until `SyncLocalInstances.InitialRestoreCompletedAtUtc` is set, which survives a restart
and is cleared only by a new local instance (a new SQLite copy).

**Priority** ranks up to ten chats by the latest creation time among all *incoming logically unread*
messages in each current active stint (`SyncUnreadStates.LatestUnreadCreatedAtUtc`, then the message id),
regardless of message sequence. Remaining places go first to chats with an active membership, then to
chats the person has only as archives, most recent activity first within each group. Each chat counts
once, so subsequent syncs wait for every chat when the person has fewer than ten.

## Full, delta and archives

* **Full** pages read the ENTITY tables: `SyncMessages` inside the stint's `SyncMembershipHistoryGrants`
  ranges, the protected key rows, the recipient/device states, unread, the chat and membership snapshots and the
  membership events derived from the stint rows. They never touch the change journal.
* **Membership events** - the scope's own, and those of other participants inside the stint's own period:
  from the position its addition began at (`SyncMemberships.StartedAtChangeSequence`, shared by everyone
  added in one change) to its freeze (`SyncMembershipMetadataSnapshots.CapturedAtChangeSequence`). Full and
  delta apply the same rule. A start that was not recorded is read from the journal while the addition is
  there, and retention stores it before removing the addition. Where the position is known nowhere, the times
  decide, limited by the positions that are known.
* **Delta** pages walk `SyncChatChanges` / `SyncCatalogEntries` and resolve each pointer now, filtered by
  what the scope may see; a change the caller may not see leaves an empty group so the position still
  advances.
  A chat request that states `AppliedThroughSequence` starts after that position and ends at the chat's
  current one, read before the rights check so that it cannot pass the end of a stint; without it the
  read ends at the fixed boundary.
* The **membership snapshot** states an open grant with `SyncProtocol.OpenRangeEnd`, so messages accepted
  after the handshake are inside it; closed and frozen grants keep their own end.
* A **frozen** scope resolves its metadata from `SyncMembershipMetadataSnapshot*` and its statuses from
  `SyncMembershipMessageStatusSnapshots`. If a status has no stored version, the page uses the current
  folded version for that message and person only when the received time, seen time and seen reason
  all match the snapshot. Otherwise the missing version is reported as `0`. The freeze captures both
  legacy and sequence-space statuses (`ChatMembershipService.CaptureSequenceSpaceArchiveAsync`).
* A **new grant for old history** moves the account's catalog position, so the fixed view is no longer
  current: the next page answers `RightsChanged`, the next handshake fixes a set that contains the newly
  permitted ranges, and the history surface downloads them from their start - "независимо от текущия
  курсор".

The sequence-space grants are the authority for v1 content. The shared `IChatAccessAuthority` still
decides whether the chat may be read at all (including the stage-06 fresh-start exclusion); the grants
then decide each message. This is the sequence-space authority stage 12 recorded as owed.

## Cursors

Opaque 256-bit random tokens over `SyncCursors` rows: session, account, registration, local instance,
surface, stream, scope, rights version, snapshot, direction, fixed upper bound and next position. Every
page revalidates the session, device and rights before consulting the cursor. After loading a catalogue,
history or delta page, including a retry, the server checks the account's catalogue position again and
returns `RightsChanged` if it differs from the session's rights version.
Only history cursors can resume after a new handshake on the same account context, registration and
local instance. The chat, membership and its rights version must match. The request names the current
boundary, while the pages and continuations keep the original boundary, snapshot and expiry.
Set `AcceptOriginalBoundary` to `true` on each History request that uses an earlier session's cursor.
If the field is absent or `false`, the server returns `CursorInvalid` for that cursor.
The device reads a delta from the final page's `AppliedThrough` to catch up.

A cursor records the issued range and continuation. A retry rebuilds the range
from current data and reuses the continuation if the page still fits. Otherwise the server issues a
smaller page with a new continuation. The next page starts after the last position returned.

Unknown, expired, foreign, wrong-surface or wrong-bound cursors answer `CursorInvalid`, which is the
client's signal to reconcile its allowed state rather than to restart a stream at zero.

Every page, also a retried one, is bounded by 100 items **and** 1 MiB of serialized UTF-8, enforced on the
real page bytes. A page takes whole groups: a message with its statuses, or one journal change. What does
not fit continues on the next page:

* the closing changes of a history (membership snapshot, unread, membership events, chat snapshot) are groups of their own
  behind the last message, at the positions after the cursor's upper bound;
* a message with more statuses than a page holds is the only group that is cut. Its changes are ordered by
  the person's user number and the cursor remembers the last one issued
  (`SyncCursorEntity.IssuedThroughSequence`, negative).

A single group that cannot be cut and exceeds the byte cap fails explicitly.

`AppliedThrough` means what it says: a journal page advances position by position, while a content
enumeration (full catalog, history) claims the stream's fixed boundary only on its terminal page - a
half-restored scope must never look like a stream applied up to some middle position.

## Keys that cannot be opened

* **Damaged for good** - the stored key record fails authentication under the right master secret, names another message or carries an
  unknown master key version, or it or the author key is missing: the page leaves that message's body out with a warning in the log and goes on, so
  one record does not block the rest.
* **Waiting** - the master secret version the record needs is known, but not mounted or readable, or mounted
  with bytes that are wrong or not proven to be right (`MasterSecretUnavailableException`; `docs/key-module.md`, `IMasterSecretCheck`): the whole History or Delta page answers `Unavailable` and its
  cursor stays as it was. The same request returns the messages once the secret is back, and the scope
  cannot reach `DataReady` without them.

`IProtectedMessageKeyStore.IsKnownVersionAsync` recognises a well-formed version id if it appears in
`SyncMasterKeyChecks` or on another protected record (a message key, recovery envelope, author key escrow
or protected refresh token replay). A version found only on the record being read cannot be told
apart from a damaged one and counts as damaged, so a new master secret has to be mounted on every host
before it becomes the current one.

## Position exchanges and readiness

`ExchangePositions` carries Resume, Acknowledge and Check over one bounded transport; the three share
nothing else. Each batch is stored under `(session, exchange, index)` with a digest of its positions, so
an identical retry returns the saved result while a changed batch under the same index, a gap, a kind
change or anything after `Final` is `InvalidRequest`. The session row is taken `FOR UPDATE` for the
whole batch, so two racing batches of one exchange cannot both decide they are next.

* **Resume** records the uploaded position per scope and, on `Final`, the completed resume set.
* **Acknowledge** verifies the position is within the fixed boundary and monotone, records it, and
  reports the scopes that have reached their bound as `DataReadyScopes`.
* **Check** records nothing and answers the CURRENT committed position, which is how a device learns it
  is behind; it then reads a delta with `AppliedThroughSequence`. When nothing after the submitted
  position of an open chat scope is for that scope, the answer is the submitted position. For each
  chat scope where the server is ahead, `checkGaps` reports whether only Chat, Membership or
  MembershipEvent changes apply to that scope, or null if the journal was pruned in that range.

`LiveReady` requires the completed resume set, the catalog acknowledged to its bound and every fixed
scope acknowledged to its own - never one page's doing - and only on the connection the session was
fixed on. Reaching it in a Full session is what sets the local instance's initial-restore marker, after
which every handshake of that SQLite copy is a Delta one.

## Journal cleanup

`ISyncRetention`, run as a third small job on `SessionMaintenanceHostedService`'s loop at its own slower
cadence:

* Each sweep deletes up to 20 batches of 500 expired sync sessions, including their boundaries,
  cursors and exchanges. Devices keep their applied positions and start a new handshake.
* Journal rows are pruned only below BOTH a 30-day horizon and the lowest position any live session
  still needs, and the stream's pruned watermark is raised in the SAME transaction, under the counter
  row every allocation and every boundary read goes through. The sweep takes the oldest eligible
  streams first, excluding pinned rows before applying the limit. A frozen scope pins its outstanding
  history until the device reaches the fixed archive boundary. It never needs changes beyond that point.

The same job removes expired challenges unless they still carry an unacknowledged author-key handoff.
It keeps refresh rotation hashes for the session's lifetime. Ended sessions and sessions past refresh
expiry plus an access-token lifetime are removed with their rotations once no sync session or live
approval needs them. Clock samples have no age limit. Completed push work is removed with its recipient
rows. Pending, leased and failed push tasks and the entire delivery outbox remain.

A delta read whose applied position is below that watermark answers `CursorInvalid`, because the
server cannot prove it would skip nothing. The catalog surface then answers a Delta session with the
full catalog from its fixed boundaries, so a device that was away longer than the horizon still
recovers. Nothing is lost: the full surfaces read the entity tables and
the archive snapshots, which is exactly why the journal may be cleaned at all.

## Limits of this stage

* Only the SEQUENCE space is served. Legacy `Messages` rows (everything written before stage 11) have no
  v1 identity and are read through the stage-08 legacy history surface instead; a chat with only legacy
  messages answers a v1 catalog entry with no `lastMessageId`.
* No client consumes any of this yet (stages 14/15), and the `SyncReadiness` flags are pulled rather
  than pushed.
* Chat snapshots carry the CALLER's own membership only. Who is in the chat is `memberAccountContextIds`;
  what each of them may read is nobody else's business.
