# v1 receipts: CiphertextStored, Received and Seen (parts 2 and 4a)

`plan/10-recipient-status.md`, in the SEQUENCE space this time. Stage 10 built the legacy-shaped status
model; stage 11 started committing `SyncMessages`; stage 12 delivered them. This part adds the surface a
device uses to say what it actually holds of a v1 message, and the delivery of the status changes that
produces.

Part 2 accepted `CiphertextStored` and `Received` and **refused `Seen`**, because fixing a logical Seen
time, its reason and an unread decrement needs clock rules and a column for the client's original
observation instant that did not exist yet. Part 3 (`docs/sync-clock.md`) built the clock half. **Part 4a
— this document's `## Seen` section — accepts `Seen`**: the selector is wired to the one call site that
may open that one-way door, and the columns that keep the original client instant are added by
`20261130120000_AddObservedSeen`.

Part 4a is the SERVER half only. Real per-message visibility (50 % for 500 ms, invisible mode, the
covering-screen rule) is still stage 17's client work and depends on local decrypted history, which does
not exist yet; nothing here claims it.

## The wire is singular

`BaseHub.sync-receipt` takes **one** JSON-string `ReceiptRequest` and answers **one** JSON-string
`ReceiptResult` — or a `SyncFailure`. It is not a batch surface: `SyncProtocol.MaxReceiptBatchItems`
(50) bounds a batched receipt endpoint and this is not one, so the only limit that applies is
`SyncProtocol.MaxHubMessageBytes` (32768), enforced on the real UTF-8 wire bytes **before** the payload
is parsed. The encoding is `SyncProtocol.CreateJsonOptions()`, like every other v1 hub method, never the
legacy MessagePack resolver.

The legacy `message-receipt` method (legacy int message ids, batched) is untouched and still live. The
two surfaces cannot cross over: one speaks legacy integer ids, the other v1 lowercase UUIDs.

## What the server decides

```
ReceiptRequest { protocolVersion, operation{device,clientOperationId}, scope{chatId,membershipId,rightsVersion}, messageId, kind, observation }
```

1. `protocolVersion` must be 1, before anything else — "Unknown protocolVersion fails before mutation".
2. Shape: every id is an `[A-Za-z0-9_-]{1,128}` token, `rightsVersion` a canonical decimal, `chatId` the
   legacy chat id as a decimal string, `messageId` a **canonical lowercase** UUID. `observation` is
   present with a canonical UTC `clientObservedAtUtc` **iff** the kind is `Seen` — a `Seen` without one
   and any other kind with one are both `InvalidRequest`.
   The casing is enforced, not assumed: `Guid.TryParseExact(…, "D")` is case-insensitive, so the id is
   round-tripped through `Guid.ToString("D")` and compared ordinally. An uppercase UUID is therefore
   `InvalidRequest` — a malformed request the client can fix — and never a terminal `NotApplicable`,
   which is what "no row matched" would otherwise have made a client casing bug look like.
3. `TrustedMutation` — the device/session row is locked inside the transaction that will write, so a
   concurrent revocation serializes against this receipt instead of racing it.
4. `SyncCallerIdentity.ResolveAsync` — account, registration, local instance and session are re-read
   from the rows they will be used with, and `operation.device` must equal that tuple **exactly**. A
   receipt naming another account, registration or SQLite copy is refused, never re-attributed.
5. `LockChatAndAuthorizeAsync` — the chat's own `SyncChatSequenceCounters` row, i.e. the same point every
   membership mutation and every send serializes on; it also applies the plan/06 fresh-start boundary.
6. The **named** stint must exist and belong to this account.
7. `rightsVersion` may be **lower** than the stint's current one — an offline receipt carries the version
   of its enqueue moment and that is normal. Only a HIGHER one is refused, as `RightsChanged`: the client
   claims rights the server never issued, so it reconciles rather than dropping anything.
8. The message must exist in that chat and must lie inside that stint's own
   `SyncMembershipHistoryGrants` ranges. **Sequence grants of the named stint**, not the union of the
   person's windows and not `ChatAccess.WindowAt` — after a rejoin with an overlapping period two stints
   mean different things about the same message, and the device said which one it is reporting under.

## Dispositions

| Answer | When | StateVersion |
| --- | --- | --- |
| `Applied` | something actually moved | the device row's `Version` |
| `AlreadyApplied` | everything was already recorded | the same `Version` |
| `NotApplicable` | **permanently** irrelevant: no readable chat, no such stint of this account, no such message, or a message outside the named stint's grants | null (terminal) |
| `SyncFailure` | session expired/untrusted, diverged rights, malformed request | — |

`Applied`, `AlreadyApplied` and `NotApplicable` all finish the queued operation. `NotApplicable`
finishes it without applying a status because the named scope no longer authorizes the receipt.
An authorization or infrastructure failure is a `SyncFailure`, so the device keeps the receipt
in its queue — nothing is dropped because the server was unavailable or the token had expired.

## What it writes

**Private device progress** — `SyncMessageDeviceStates`, keyed by (message, registration, local
instance). Monotone: a timestamp that is set is never moved, `Received` back-fills
`CiphertextStoredAtUtc`, a `Seen` back-fills both (an observation is evidence that this copy holds the
message), and the row's `MembershipId` is fixed by the FIRST receipt and never rewritten, so a later
receipt naming a rejoined stint cannot silently move the old stint's archive progress.
`ObservedSeenAtUtc` holds the SELECTED instant and `ObservedSeenClientReportedAtUtc` the device's own
claim, so a disputed time can be explained even when the two differ.

**The person's public mark** — `SyncMessageRecipientStates`, written only when the named stint is
**Active** and the message is not the caller's own. `ReceivedAtUtc` is set while no row of this person
for this message carries one yet (one person, one first proof, whichever stint or device produced it);
`SeenAtUtc`/`SeenReason`/`SeenAcceptedSequence`/`SeenClientReportedAtUtc` are set by the first accepted
Seen, per the next section. The row written is the **named stint's own**; another stint's row is never
rewritten.

**Only physical evidence sets a public `ReceivedAtUtc` in the sequence space.** A `Received` receipt is
such evidence, and so is an `Observed` Seen — a device cannot observe a message it does not hold, and
the private rows above record exactly that. The LOGICAL marks (`HistoryShared`, `OwnSend`) are **not**:
sharing history is a rights decision and replying proves the person read something, neither proves the
server ever got a durable, key-verified copy confirmation from any device of theirs, and plan/10 makes
that confirmation the condition for Received. So a v1 message can legitimately read "Seen, never
Received", and `PublicRecipientState.Fold` folds the two facts independently rather than deriving one
from the other. (The LEGACY rows keep their historical `ReceivedAtUtc ??= seenAt` back-fill; that
predates this rule and is deliberately not changed here.)

**One person, one public state — folded, not picked.** The table is keyed by
(`MessageId`, `MembershipId`), so one person can hold several rows for one message: a rejoin gives them
a second stint, and the OwnSend pass (`MarkOwnSendSeenInSequenceSpaceAsync` →
`SyncRecipientStateAsync`) creates and marks the **current** stint's row for every older incoming
message, independently of the receipt guard above and of what an older stint's row already says. That
is a normal data shape, not a defect, and it is why `PublicRecipientState.Fold` — one shared helper in
`Services/Statuses/Models` — is what every public reader answers from:

| Field | Rule |
| --- | --- |
| `ReceivedAtUtc` | the **earliest** non-null across the person's rows |
| `Seen` | the row with the **lowest `SeenAcceptedSequence`** — its instant AND its reason. Ties (the migrated zeros) keep the old instant/reason tie-break |
| `Version` | the **sum** of the rows' versions |

The sum is the monotone choice. Each row's `Version` only increments, no writer deletes a row, and a
new row starts at 0 — so the aggregate never decreases and it moves whenever *any* contributing row
moves. An arbitrary row's version regresses the moment the chosen row changes, and a maximum silently
swallows an increment made on the other row.

Both readers use it: `SyncProjection.RecipientStatesAsync` (live scopes — it emits one record per
*person*, not per row) and `ChatMembershipService`'s frozen capture, so an archive freezes exactly the
state the chat was showing. Frozen snapshots themselves stay immutable: nothing here ever writes to
`SyncMembershipMessageStatusSnapshots`, and a frozen scope reads its own rows, which are already one
per (membership, message, recipient) and need no fold.

Consequences that are enforced structurally rather than by convention:

- a **frozen** stint writes the private row only — "Публичните отметки и unread в замразения чат остават
  непроменени" — which is exactly how a removed member confirms downloading its archive;
- a **rejoin overlap** does not lose the public mark: the two writes are independent, so a receipt that
  finds the device row already complete (`AlreadyApplied` for the device) still creates the public mark
  the new active stint owes;
- a `Received` receipt touches no `SeenAtUtc`, no `SeenReason` and no unread counter. `Received` is not
  an observation, and unread recomputation stays Seen-only.

## Seen

A `Seen` is a **one-way door**: it fixes an instant, a reason and an unread decrement that nothing later
undoes. Four separate rules keep it honest.

**1. The time is selected, never taken.** `ISeenTimestampSelector` (part 3) resolves the device's claimed
`clientObservedAtUtc` against clock probes this exact device really took, and answers either the client's
instant or the server's receipt time with a fallback reason. The **connection id it is given is the hub's
own `HubCallerContext.ConnectionId`**, never a wire field: an online proof is only a proof on the
transport it was taken on, and a device must not be able to name the connection it would like to be
believed on. The client's original claim is persisted either way —
`SyncMessageRecipientStates.SeenClientReportedAtUtc` for the person and
`SyncMessageDeviceStates.ObservedSeenClientReportedAtUtc` for the copy.

**2. "First" is a COMMIT ORDER, not a clock comparison.** Every logical writer runs under the chat's own
counter row, and the first accepted Seen stores the chat change sequence it was accepted at in
`SeenAcceptedSequence`. That is what `PublicRecipientState.Fold` orders by. Ordering by `min(SeenAtUtc)`
would be wrong in the ordinary case this feature exists for: a second device delivers a genuinely earlier
offline observation hours later, and the author would watch a time they were already shown jump
backwards — and a rejoin, a freeze or an OwnSend pass would then copy the moved value forward forever.
`SeenAcceptedSequence` makes a late arrival late, whatever its clock says.

**3. One fact per person, copied rather than re-decided.** `ApplyFirstSyncSeenAsync` looks up the
person's first committed mark across all of their stints and copies its instant, reason, acceptance
position and original client instant onto the row being written. So a rejoin, a `HistoryShared` share,
an `OwnSend` reply and a second device all end up agreeing, and existing frozen snapshots — which are
immutable — are never rewritten to match anything.

**4. Unread falls at most once, in the right stint.** Only an **Active** named stint reaches the public
branch at all, so a frozen archive's counter is structurally untouchable here. When the mark is genuinely
new, the transaction **flushes it first** and only then recomputes — the recomputation asks the DATABASE
what is still unread, and a mark sitting unsaved in the change tracker would not be part of that answer.
A changed counter gets its own `SyncChangeKind.Unread` journal position keyed by the stint, exactly as
the send path writes it. Recomputation is derived, not decremented, so a retry cannot double-count.

The logical marks follow the same rules from their own call sites:

| Reason | Written by | Acceptance marker | Unread | Public Received |
| --- | --- | --- | --- | --- |
| `Observed` | `sync-receipt` | a freshly allocated chat change sequence | falls once in the active stint | yes (physical evidence) |
| `HistoryShared` | `MarkSyncHistorySharedSeenAsync`, inside the membership mutation | a freshly allocated chat change sequence | **never**, in either direction | no |
| `OwnSend` | `MarkOwnSendSeenInSequenceSpaceAsync`, inside the send | the accepted message's **own** `ChangeSequence` | recomputed once for the sender | no |

`MarkSyncHistorySharedSeenAsync` runs **independently** of its legacy twin and is given the exact v1 ids
the membership mutation already selected from the adder's authorized windows. Both points matter: a chat
whose history is entirely v1 has no legacy ids at all, so chaining it behind the legacy pass would share
nothing; and the new stint and its grants may still be tracked-only at that moment, so re-deriving the
set from a database query would answer about a membership that does not exist yet.

## Delivery of a status change

Each committed change appends ONE `SyncChatChanges` entry and — when the gate below is on — ONE
`SyncOutbox` row at that position. The journal allocation is free of extra contention: the chat counter
row is already held by step 5 above.

The outbox row carries its **own** `ChangeKind` and `SecondaryId`. That is not duplication: the journal
is a liveness/cursor mechanism that `SyncRetentionService` prunes after 30 days, and a delivery task
that waited longer than its journal entry survived must still know what it delivers and to whom. The
broker payload is unchanged — `LiveDeliveryService` re-reads the row by `task.OutboxId`, verifies that
the task's chat/message/change-sequence match it, and then switches on the persisted kind.

| Kind | `SecondaryId` | Audience |
| --- | --- | --- |
| `Message` | null | unchanged: every reauthorized account's trusted registrations, with the key grant |
| `RecipientState` | the subject account context | every account whose rights to **this message** are current right now, **excluding frozen stints** |
| `DeviceState` | the reporting **local instance** | that one SQLite copy, via `sync-instance:{localInstanceId}` — **nothing at all** when the reporting stint is frozen |

- `SecondaryId` holds exactly ONE id because a pointer at the row that changed needs one reference, not
  because of width: the value is always copied from a row the server already resolved, and every
  persisted id column is `varchar(100)` like this one. A *pair* is what would not fit, which is why the
  owning registration is read back from the device-state row instead of being stored next to the
  instance id.
- A frozen archive never receives a status change produced after it was frozen — its content is resolved
  at its own snapshot, and post-freeze updates are outside its access. This holds for the **private**
  `DeviceState` event too, which is the common case for an archive: a removed member's device confirms
  the archive it just downloaded, one receipt per message, and every one of those changes is allocated
  **after** the stint's frozen bound (`SyncMembershipMetadataSnapshots.CapturedAtChangeSequence`,
  stamped at freeze time and fixed forever). An event carrying such a position is structurally
  unappliable: a client applies a live event only at `applied + 1` and otherwise flips to catch-up, and
  a frozen scope's catch-up is bounded by that same fixed position, so it would never arrive — costing
  a readiness flap and a wasted HTTP pass per message. Worse, one landing exactly at `bound + 1` *would*
  be applied and persisted, and the next `Resume` submitting a position above the boundary is answered
  `InvalidRequest` for the whole batch, which retrying cannot clear.
  `DeliverDeviceStateAsync` therefore answers `Delivered(0)` for a frozen stint. The receipt is
  unaffected: the private row, its journal entry and the `ReceiptResult` all commit exactly as before,
  and the outbox row (if the gate queued one) is consumed as a no-op, so rows already queued by an
  earlier build drain the same way.
  This check uses the device row's membership, pinned by its first receipt. If the same copy
  later reports `Received` after rejoining, a row pinned to the old frozen stint still has no
  live device-state echo. Its receipt commits normally; HTTP delta can return the private state
  under the new active stint when that stint's grants cover the message.
- Private progress is delivered to the exact instance, never to the registration group: a phone that
  cleared its local database has a second instance under the same registration, and that copy's progress
  is not this one's. The group is joined in `OnConnectedAsync` (and re-asserted in `sync-handshake`) from
  the connection's own claims.
- The HTTP delta applies the same narrowing: a `DeviceState` journal entry is resolved only for the
  local instance named by the row's own `SecondaryId`. Every other caller — including another copy of
  the same account — gets an empty group at that position. Without that filter a second copy would be
  handed a change describing *its own* row at a position where a different copy's row moved: no leak,
  since it is the caller's own data and the `EventId` comes from the caller's own version, but a
  spurious "something changed" about a row that did not change.
- A status task never unwraps a content key. The key is materialized only on the `Message` path.
- Event ids come from `SyncChangeFactory`/`SyncEventId` — derived from the state's own version — so a
  live status event and the same change arriving later in an HTTP delta page deduplicate against each
  other.

After the commit the hub wakes this replica's publisher (`IOutboxPublishSignal.Notify()`) and only then
returns the answer: a device that receives a `ReceiptResult` knows the state it describes is durable.

## Deployment ordering, and the gate

The two columns are additive (`20261127120000_AddReceiptOutboxDiscriminator`, `ChangeKind` default
`1` = `Message`, nullable `SecondaryId`), but the **meaning** of an outbox row is not backward
compatible: an older consumer treats every claimed row as a message delivery and would re-ship the
message body and its content key — under a new `EventId`, so client-side dedupe would not stop it.

Required order:

1. apply the additive migration;
2. deploy the new consumer (this build) to **every** replica;
3. only then set `Delivery__PublishStatusChanges=true`.

`DeliveryOptions.PublishStatusChanges` defaults to **false**, and this is the whole of the mixed-version
story — there is no other guard, so do not treat a half-upgraded fleet as safe without it. With the gate
off, receipts are still accepted, the state and its journal entry still commit and the answer is still
`Applied`; only the live hop is skipped, and every device still receives the change through the HTTP
delta, which reads the journal rather than the outbox. Rolling back the columns while status rows exist
would erase their delivery meaning, so roll the gate back first and let the queue drain.

### Part 4a: `20261130120000_AddObservedSeen` needs a COORDINATED rollout

The three columns are additive and nullable, but the acceptance marker is not something an old writer
knows about, and a Seen row without one would silently sort as the historical zero — i.e. would outrank
every mark accepted since and become the public answer. The migration therefore back-fills `0` onto
existing Seen rows (which really are older than anything accepted afterwards) and then adds
`CK_SyncMessageRecipientStates_SeenOrder`:

```
"SeenAtUtc" IS NULL OR ("SeenAcceptedSequence" IS NOT NULL AND "SeenAcceptedSequence" >= 0)
```

The CHECK is the guard, not a convention: an old replica's `OwnSend`/`HistoryShared` write would be
REFUSED by the database rather than poisoning the order. That is deliberate — a failed write is loud and
recoverable, a mis-ordered public Seen is neither — but it means an un-upgraded writer breaks instead of
degrading. Required order:

1. **pause mutating traffic** — sends, membership changes and receipts, i.e. everything that can write a
   status row;
2. apply the migration (the back-fill and the CHECK are in the same migration, so there is no window in
   which rows exist without a marker);
3. upgrade **every** replica that writes statuses — not just the ones serving `sync-receipt`:
   `MessageAcceptanceService` (OwnSend) and `ChatMembershipService` (HistoryShared) write Seen rows too;
4. resume traffic. Enabling `Delivery__PublishStatusChanges` remains the separate decision above.

**Rollback loses meaning, not just columns.** Dropping `SeenAcceptedSequence` leaves the surviving Seen
rows orderable only by their instants, which is exactly the rule part 4a exists to replace: any public
mark accepted after a later-delivered earlier observation would move backwards on the first read after
the rollback. Dropping `SeenClientReportedAtUtc`/`ObservedSeenClientReportedAtUtc` discards the
originals, so a selected time that fell back can no longer be explained at all. If a rollback is
unavoidable, stop the new writers first and accept both losses explicitly.

### Part 4d: additive PROVENANCE, no new rule

The client's local unread overlay (ChatAppClient `docs/unread-reconciliation.md`) has to decide, for one
message it read locally, whether the authoritative count it is holding still includes it. That question
is a comparison of two positions in the chat's change stream — where the message ARRIVED and where this
stint's row stopped counting it — against the position the count accounts for. Nothing in the contract
could answer it, so part 4d states those facts. None of them decides anything, all are nullable, and no
canonical Seen behaviour (first accepted mark, its instant, its reason, OwnSend, HistoryShared, frozen
archives) changes.

| Field | Where | What it is, exactly |
| --- | --- | --- |
| `UnreadState.AccountedThroughSequence` | `SyncProjection.UnreadAsync`, from `SyncUnreadStates.AccountedThroughChangeSequence` | the chat change position this count ACCOUNTS FOR — **exactly**, in both directions: every change-stream commit at or below it is in the count, and no commit above it is |
| `MessageRecipientState.ScopeSeen` | `SyncProjection.RecipientStatesAsync` (live scope, caller's own account) | `{MembershipId, Seen, CommittedSequence, Version, NeverCounted}` — this stint's own transition, independent row version, and whether its actual transition was shared history that never entered unread |
| `MessageDelivery.ScopeSeen` | `SyncProjection.DescribeMessagesAsync` (history + delta) and `LiveDeliveryService.DeliverMessageAsync`, per RECIPIENT | the same statement, carried BY the message, because a brand-new incoming message has no recipient row and therefore no `RecipientState` change of its own. Null for the sender's own copy and for a frozen scope. No new journal entry: it rides on the message change that already exists |
| `ReceiptResult.UnreadVersion` | `MessageStatusService.AcceptSyncReceiptAsync` | the accepting transaction's own read of `SyncUnreadStates.Version` for the named stint, stated only for a `Seen` receipt whose stint row really carries a Seen at the end of it |
| *(no field)* the message's ARRIVAL position | `SyncMessage.Version` | already published: the message's own `ChangeSequence`, allocated by the transaction that also incremented every eligible recipient's counter |

`AccountedThroughChangeSequence` is written by every writer of the counter row, inside its own
transaction, while it already holds the chat's `SyncChatSequenceCounters` row — so `NextChangeSequence - 1`
there is exact in both directions. A live read taken *after* the row (the earlier draft of this feature)
is only an UPPER bound, and the position a change is DELIVERED at is only a LOWER one; each leaves an
interval in which the reader can decide neither "still counted" nor "already excluded", and guessing
inside that interval is precisely how a read message reappears as unread, or a count drops twice. A write
that changes only the LEGACY half of the count raises it too, and legitimately: legacy messages have no
change-stream position at all, so the statement stays true.

`AccountedThroughUnreadVersion` binds the marker to the counter version written in the same transaction.
The projection exposes `AccountedThroughSequence` only when that binding equals the current `Version`.
An old replica may retain an already non-null marker while updating the counter, but it increments the
counter version and therefore makes the marker unknown to new readers. A subsequent upgraded writer
records a fresh marker and binding together. Null is not silently replaced with a stream position.

`ScopeSeen` exists because the fold in `Seen` is one fact per (message, person) and a rejoined person
holds several per-stint rows: a mark on an archive's row says nothing about whether the LIVE stint's
counter still counts the message. It is three-valued on purpose — absent (this page says nothing about
any one stint), `Seen: false` (that row carries no mark, a positive statement the fold cannot make), and
`Seen: true` with the transition position. `CommittedSequence` is deliberately **not**
`SeenAcceptedSequence`: that column is the person's canonical first mark and `ApplyFirstSyncSeenAsync`
copies it forward onto later stints' rows, so for a copied mark it names a transaction that never touched
this stint and always sits below the real transition — a reader using it would retire a local effect
before the count had actually dropped. `Seen: true` with a null position (a row written before this
provenance existed) means "cannot be proved" and must not be read as either answer.

`ScopeSeen.Version` is the own stint row's version, **not** the sum used by the public fold. Store this
provenance independently by membership and message; another stint's public fold must not replace it.
An incoming permitted message with no own recipient row gets explicit `Seen:false, Version:"0"`.
`NeverCounted` comes from `SeenScopeNeverCounted`, recorded from the actual transition reason before
any canonical reason is copied. Thus a rejoin may publicly show the original OwnSend/Observed reason
while correctly stating `NeverCounted:true` for the newly shared stint. Historical unknown transitions
retain null. No sender is synthesized as its own recipient.

`MessageDelivery.ScopeSeen` closes the arrival gap the recipient-state carrier structurally cannot:
until someone reports something about a message there is no recipient row to describe, so a device that
reads a just-arrived message would have no statement to decide its own contribution against. It is
resolved per recipient from the same projection, so a live event, a history page and a delta page make
the identical statement, and it is never emitted for the sender's own copy (no own recipient row exists,
and inventing one would describe the sender as its own recipient) or for a frozen scope. It is server
metadata delivered BESIDE the signed package, never inside it — a client stores it even when the body
fails verification, decryption or key storage, because a fact about the counter does not depend on being
able to read the text.

Full history emits these authorized status changes even if the corresponding encrypted body cannot
be delivered because its author/protected key is missing or corrupt. The message payload is omitted,
but its status group still participates in the existing bounded page assembly. Delta resolution already
delivers status independently; a delta message whose body cannot be delivered carries no delivery-borne
proof. A cached body may still exist. Later Seen transitions have separate RecipientState journal
entries unaffected by body delivery, and missing own-stint proof remains undecidable on the client.
A client must also track the actual reconstruction epoch/completion; an old numeric applied-through position
alone does not establish current metadata coverage.

**Migration**: `20261211120000_AddUnreadReconciliationProvenance` adds four nullable columns and has a
matching target-model designer and model snapshot. Apply schema before new application replicas.
No backfill invents historic transition positions. Mixed writers are conservative through the explicit
counter-version binding above, not through an assumption that old writers clear unknown columns.
An unknown marker or transition cannot prove a new local subtraction; previously coherent client
state must be preserved while coverage/provenance is recovered. These changes and their regression
tests were reviewed as source only; no migration or executable checks were run for this portion.

## Known consequence: the chat stream has private holes

**Stated explicitly so it is a recorded decision, not a surprise.** `SyncChatChanges` is ONE sequence
per chat, shared by every member and every device, but a status change is not visible to everyone in it:

- a `DeviceState` position belongs to one SQLite copy. Nobody else may resolve it — `SyncPageService`
  answers an **empty group** at that position for every other caller (now filtered on the journal row's
  own `SecondaryId`, so even another local instance of the same account gets the empty group), and live
  delivery addresses only that one instance (and, per the previous section, nobody for a frozen stint);
- a `RecipientState` position is resolvable by everyone still entitled to the message, but with the gate
  **off** — the production default — no status change is delivered live at all.

So a device's `appliedThroughSequence` sits below the chat's head after any status change it cannot see,
and the next live `Message` event arrives at a position `> applied + 1`. The client treats that as a gap:
it stops applying live events and runs an HTTP catch-up pass, which coalesces the skipped positions
(empty groups included) and then resumes live. Correctness is unaffected — the page is the authority and
empty groups advance the cursor without revealing anything — but with receipts flowing, "live delivery
degenerates into a catch-up round per message" is the steady state rather than the exception, multiplied
by devices × messages.

This is **pre-existing architecture, not something this part introduces**: `MessageAcceptanceService`
already journals `Unread` and OwnSend `RecipientState` positions that most members cannot resolve. The
receipt surface makes it common. Narrowing the hole properly means separating the private/per-person
streams from the chat stream (or giving the catch-up a cheaper "nothing for you here" answer), which is
a stream-model change and is deliberately **not** attempted here.

## Not in this part

- **Real per-message visibility.** 50 % of the message for 500 ms, the covering-screen rule, invisible
  mode and persistent offline observations are the CLIENT half of stage 17 and depend on local decrypted
  history (part 5). This part accepts a Seen a device reports; it does not decide when a device should
  report one, and no client production Seen ships with it.
- **Client-side unread.** A device must not naively decrement the authoritative unread, nor clear it on a
  receipt ACK alone: Seen and unread can arrive on different sync pages.
- **Legacy-message receipts** over the v1 surface: `sync-receipt` answers about `SyncMessages` only.
- **The client queue.** Draining, backoff and the "drop on `NotApplicable`" rule belong to the client
  side of stage 16; this part owes it a final, terminal answer and gives one.
- **Unread/`Membership` outbox kinds.** Only `RecipientState` and `DeviceState` are produced; any other
  kind on an outbox row is answered `Unprocessable` with its reason rather than guessed at.
