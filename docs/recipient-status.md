# Recipient statuses and unread, server side

`Services/Statuses/` is the one owner of what a message's status means, and every reachable surface goes
through it. Two message spaces exist: the legacy `Messages` table, which holds older messages and gets no new
ones, and `SyncMessages` (v1). This document describes the legacy status model and what both spaces share; the
v1 receipts are in `docs/sync-receipts.md`.

## Separate facts, separate rows

| Fact | Row | Who writes it |
| --- | --- | --- |
| this SQLite copy stored the package | `SyncLegacyMessageDeviceStates.CiphertextStoredAtUtc` | the device's own receipt |
| this SQLite copy holds a readable copy | `…DeviceStates.ReceivedAtUtc` | the device's own receipt |
| this SQLite copy really observed it | `…DeviceStates.ObservedSeenAtUtc` | the device's own receipt |
| the PERSON received it | `SyncLegacyMessageRecipientStates.ReceivedAtUtc` | the first device that proved it |
| the PERSON saw it, and why | `…RecipientStates.SeenAtUtc` + `SeenReason` | the first accepted transition |
| how much is unread for one stint | `SyncUnreadStates.Count` (+ the legacy pointers) | the status service |
| the server stored the message | the result of `sync-send-message` | the message acceptance |

Stored ciphertext never produces a public mark.
`Received` requires a completed durable write and, for a v1 message, an available key and a successful
verify/decrypt, which is why the receipt is a device assertion rather than something the server infers.
The logical rows are keyed by **MembershipId**, so a rejoin starts a clean logical state while the old
stint's rows stand as the archive's own value. One person can therefore hold several rows for one
message. What a surface SHOWS is one state per person all the same: the legacy reader takes the furthest
state that person ever reached (`DescribeAsync`), and the sequence-space reader folds the rows through
`PublicRecipientState` (earliest Received, the Seen with the lowest `SeenAcceptedSequence` together with
its reason, summed version — see `docs/sync-receipts.md`). Neither picks a row arbitrarily, because a
status must not go backwards because a newer stint has not repeated an older mark.

## What a device reports

`BaseHub.message-receipt` (`MessageReceiptBatch`) carries only a chat id and up to 50 (message, kind)
pairs; the account, the device registration and the local instance come from the authenticated session,
so a device can only ever report about itself. `IMessageStatusService.AcceptReceiptsAsync` answers one
`ReceiptDisposition` per message:

- **Applied / AlreadyApplied** — with the row's `Version` as `StateVersion`. A retry after a lost
  response is `AlreadyApplied` with the same version: no second unread decrement, no moved Seen time,
  no duplicate legacy status row and nothing published twice.
- **NotApplicable** (`StateVersion` null, terminal) — an unknown message, a message of another chat, or
  one this caller holds no window for. The device drops it instead of retrying forever.
- A message held only through a **frozen** window updates the private device row and nothing else:
  the public marks and unread of a frozen chat do not change.
- A receipt about the caller's **own** message updates its device row only: an author is not its own
  recipient and is excluded from every proportion.

An unknown `Kind` is skipped rather than guessed, and only a `Seen` receipt may carry an observation.

The hub method **returns** those outcomes to the device that sent the batch (a refused batch answers
null), so a stale receipt really terminates for its sender instead of the server computing a final
answer and dropping it. For legacy messages the client is fire-and-forget and simply re-reports, which the
server answers `AlreadyApplied` for; v1 receipts have a durable client queue (ChatAppClient
`docs/receipt-queue.md`).

A chat with **no membership projection** (`docs/membership-module.md`) has no stint to key a logical row
by, so there the legacy `MessagesStatus` log is both the projection and the whole state. It is applied
with the same monotonicity: a `Received` arriving after a `Seen` is `AlreadyApplied` and publishes
nothing (a `Seen` already implies the person has the message, and republishing `Received` would take
the author's tick from Seen back to Delivered with nothing to restore it). Its `StateVersion` is the
number of transitions the log records for that pair — nothing → received → seen — which is monotonic
because the log is append-only and this path never appends a status below the one already recorded.

## Where a logical Seen comes from

| Reason | Trigger | Unread |
| --- | --- | --- |
| `Observed` | a Seen receipt | decremented |
| `HistoryShared` | `POST /chat/add-members` sharing older history | untouched (starts at zero) |
| `OwnSend` | the first commit of the sender's own new message, for the older incoming messages inside its **current** windows | decremented |

The first accepted transition fixes reason **and** time; a later observation on another device changes
neither. In the SEQUENCE space "first" is a
commit order — `SeenAcceptedSequence`, a chat change sequence — so a late offline observation with an
earlier clock reading does not displace it either.

**`ReceivedAtUtc` back-fill differs between the two spaces, deliberately.** The LEGACY rows back-fill
`ReceivedAtUtc ??= seenAt`. The sequence-space rows do not: there, only physical evidence — a
`Received` receipt or an `Observed` Seen, both of which come from a device that holds the copy — sets a
public Received, because Received requires a durable write, the key and a successful cryptographic check. A
`HistoryShared` or `OwnSend` mark is a logical statement about the PERSON and proves nothing about any
device, so a v1 message may legitimately read "Seen, never Received" until a real receipt arrives.

`chat-entered` registers presence and marks nothing: an open chat is not an observation. The device
decides that a message was really visible (50 % for 500 ms, no covering screen, not in invisible mode)
and reports it with a `Seen` receipt — `sync-receipt` for a v1 message, `message-receipt` for a legacy
one.

## Unread

One counter per membership stint, so leaving an old archive's unread out of the current unread is
structural rather than a special case: `UnreadCountsAsync` only reads the **active** stint's row.

- A new message is an exact **increment** for every eligible recipient, inside the sender's own write
  transaction (nothing else can be true of a message that has just been created).
- Every decrement is a **recomputation** of "permitted, not yet logically seen incoming messages of this
  stint" under the chat lock. Deriving it is what makes unread fall only once under a retried
  receipt, two devices reporting at once and a restart in between: the value cannot drift.
- The recomputation also treats a legacy `MessagesStatus` Seen row as read, so messages read before these
  tables existed do not come back as unread.
- `GET /chat/get-chats` carries `unreadCount`, and **null** (not zero) where no counter exists — a chat
  without a membership projection has no stint to key one by, and a client must keep its own local count there.

## Group proportions

`IChatAccessAuthority.DescribeParticipantsAsync` answers "every **current** account context that holds,
or ever held, a stint in this chat, with its own rights" — a superseded context (fresh start, `docs/recovery-module.md`)
is excluded, because it can never read the chat again and counting it would make one person two. The
denominator of a message's proportions is the people whose rights permit **that exact message** (a v1
message by its sequence, a legacy one by its time), author
excluded: a member added afterwards is not one of them, a removed member whose archive covers it still
is. It is counted per person on both surfaces it travels on:

- `GET /chat/history` (`recipientCount` per message), resolved at the archive's own snapshot for a
  frozen message;
- v1 `MessageDelivery.recipientAccountContextIds` (history, delta and live) and `POST sync/v1/recipients`,
  on the author's own scope only, as the set of people rather than a count. There a superseded context
  stays a recipient of the old messages its stints permitted, like a removed member, until the same
  person's current context is counted for that message (`MessageRecipients`,
  `IChatAccessAuthority.DescribeSupersededParticipantsAsync`); its v1 recipient-state rows follow the
  same rule - see docs/sync-contract-v1.md.

The numerators are the per-recipient statuses the same page already carried.

**A frozen message's denominator comes from the archive, and the archive has to carry it.** The freeze
(`ChatMembershipService.CaptureArchiveAsync`) therefore writes one `SyncMembershipLegacyStatusSnapshots`
row per person **entitled** to each permitted message at that instant — author excluded — whether or not
that person had reached any status: a row with two null timestamps means "had the right to it, never
reported anything". Anyone who had actually reached a status is kept regardless, because the archive is
evidence. Counting only the pairs the status log happens to carry would make a restored archive claim
`1/1 · 0/1` for a message three of four entitled people never received.

## What the server never infers

Reconnecting marks nothing `Received`: it proves nothing about a message, and the device whose connection it
is may never have held it. Presence is never turned into a status either ("in the chat" → Seen, "online" →
Received). Both marks come from the recipient device's own receipt.

A device can recover missed v1 messages through history or delta pages. Delivery alone does not set
`Received`. The device must report the message after storing and verifying it.

## Locks and serialization

One order, extending the one in `docs/membership-module.md`: **account → device → session (`TrustedMutation`) → the chat's
`SyncChatSequenceCounters` row (`LockChatAndAuthorizeAsync`) → status/unread rows**. Every status write
re-reads rights under that chat row, so:

- a receipt and a concurrent removal serialize in either order — the loser re-reads the post-removal
  rights and writes only the private device row;
- two devices of one person serialize, so exactly one Seen time is fixed and unread is decremented once;
- a send (several unread rows, ascending membership id) and a receipt (one row) cannot build a cycle.

The result: two simultaneous Seen receipts leave 1 logical row, 2 device rows, one Seen time and one
decrement; a retry changes nothing; a receipt losing the race to a removal writes only the device row and
leaves unread untouched; a send racing a receipt ends with the new message still unread; reads are never
blocked by a receipt in flight.

## Migration `20261116120000_AddRecipientStatusAndUnread`

Two additive tables (`SyncLegacyMessageRecipientStates`, `SyncLegacyMessageDeviceStates`) and two
nullable columns on `SyncUnreadStates` (`OldestUnreadLegacyMessageId`, `LatestUnreadLegacyMessageId`).
No existing column changes and **no backfill**: the legacy `MessagesStatus` log keeps its meaning and is
still written, as the projection the legacy surfaces and the frozen-archive snapshot read.

Unread deliberately has **no** legacy twin table, unlike the archive snapshots: a stint has
exactly one counter, and a second table would mean two. The composite foreign keys pin each row to a
membership that really belongs to both that chat and that account, and a device row to an instance that
really belongs to that registration and account. Every constraint and index name is explicit and within
PostgreSQL's 63-character limit (longest 61).

Every foreign key carries its own index, including
`(DeviceRegistrationId, LocalInstanceId) → SyncLocalInstances`, which the primary key does not cover —
declared explicitly rather than left to EF's `ForeignKeyIndexConvention`, whose conventional name here
would be 69 characters and which would otherwise put an index in the runtime model that the migration
and the model snapshot do not describe.

The legacy-message foreign key is `Restrict` for the **public** rows — `SyncLegacyMessageRecipientStates`
and the `SyncUnreadStates` pointers — so a legacy message cannot be deleted while evidence about it
exists; whatever deletes a message must clear them in the same transaction. It is `Cascade` for the
**private** `SyncLegacyMessageDeviceStates`: that row is one device's own progress on a message, and
nothing is lost by it going with the message.

## Receipts and catch-up

1. **Catch-up delivery.** See `docs/history-api.md` for the v1 history and delta surfaces.
2. **Offline Seen and the clock.** The server checks observations against the authenticated clock
   samples and falls back to server receipt time when the evidence is insufficient. It keeps the
   reported instant separately. See `docs/sync-clock.md`.
3. **Per-message visibility.** The client's `Seen` receipts carry it; see "Where a logical Seen comes from".
4. **Sequence-space rows.** Accepting a v1 message writes
   `SyncMessageRecipientStates` (the sender's `OwnSend` marks), the `SyncUnreadStates` sequence
   pointers, and `SyncChatChanges` entries of kind `Message`/`Unread`/`RecipientState` —
   see `docs/message-acceptance.md`. The v1 `sync-receipt` method accepts
   `CiphertextStored`, `Received` and `Seen`. A `Seen` receipt must include an observation. See
   `docs/sync-receipts.md`. Status changes of *legacy* messages are not written to the change journal.
5. **Operation idempotence.** The `OwnSend` boundary of a v1 send is the accepted
   message's own `MessageSequence`, which is also what the result returns as `OwnSendThroughSequence`,
   so a retry that re-answers the original result necessarily re-answers the original boundary.
6. **Chats without a membership projection.** Such a chat has no stint to key a logical row by, so
   a receipt there still writes only the legacy `MessagesStatus` projection (idempotently, monotonically
   and with a derived `StateVersion`) and `unreadCount` is null. The first membership mutation projects
   such a chat, after which the full model applies.
7. **The receipt queue.** Holding a v1 receipt until it is `Applied`, dropping it on the terminal
   `NotApplicable` and surviving a restart belong to the client (ChatAppClient `docs/receipt-queue.md`).
8. **Archives without entitled-recipient rows.** The rows above are written by the freeze, with no backfill.
   An archive frozen before they existed carries only the pairs its status log had and under-reports its
   denominator for good, because a frozen stint is never frozen again.
