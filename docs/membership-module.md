# Chats, membership and access, server side (stage 07)

Stage 07 only (plan/07-membership.md). Adds `Services/Membership/` - the single writer of the
chat/membership model and the single shared access check behind every reachable surface - and wires it
into the entrypoints that exist today: `POST /chat/create-chat`, the new `POST /chat/add-members`,
`POST /chat/remove-member`, `POST /chat/leave`, `GET /chat/get-chats`, the hub's
`chat-entered`, and the push fan-out.

> Stage 08 extends this module: `POST /chat/add-members` now carries the shared period, `FreezeAsync`
> captures the archive's metadata/status snapshots, and `ChatAccess.Windows` folds in the shared windows.
> See `docs/history-archives.md`.
>
> Stage 10 adds `DescribeParticipantsAsync` (every account that holds or held a stint, with its own
> rights - the denominator of a message's group proportions) and routes the add's Seen marking through
> `Services/Statuses`. The reconnect sweep that marked messages `Received` is gone: a device proves its
> own delivery now. See `docs/recipient-status.md`.

After a membership change commits, the membership and shared-history broadcasts continue even if the
request disconnects.

## Chat identity and kind

A chat's sync id is the decimal string of its legacy `Chats.Id` (docs/sync-contract-v1.md: "Existing
numeric entity IDs become decimal strings"), so no mapping table exists and a group keeps **one**
ChatId across every composition change - including down to one or zero active participants.
`SyncChats.Kind` is decided once, at creation, from the participant count (exactly two = `Direct`,
more = `Group`) and never recomputed: a group reduced to two participants is still a group, a personal
chat never becomes one. The count is taken over the **canonical** participant set - `ChatService.
CreateChat` distincts the requested ids once and uses that one array for the contacts rule, the
creation guard, the projection and the push audience. Creation locks each creator–contact pair in
ascending contact order and checks accepted friendships in the same transaction as the insert.

**Who may be put in a chat.** Everyone in a new chat besides its creator must be the creator's `Accepted`
contact, in a personal chat and in a group alike; the others may be strangers to each other. A stranger
and an id nobody has get the same 400 *"Chats can only be created with friends."* `AddMembersAsync` accepts
a person the acting participant has **met** (docs/contacts-privacy.md), which includes every former member
of the chat; for a stranger and for an id nobody has the answer is the same 404 *"Unknown participant."*,
given before any check that says something about the target.

`GET /chat/get-chats` now returns that kind (`isGroup`) and whether the caller
holds the chat only as a read-only archive (`isArchived`), so no client has to guess from the
participant list.

Chats created **before** this stage have no projection. The first membership mutation on such a chat
projects it from the legacy participant list (under a per-chat advisory lock, so two concurrent first
mutations cannot both insert it), with every existing participant getting full history of the chat.
Until then `IChatAccessAuthority` answers for them exactly as the pre-stage-07 code did: a legacy
participant is an unrestricted active member, a stranger has nothing.

## The one shared access check

`IChatAccessAuthority` is what HTTP, socket and deferred delivery all ask. It composes the stage-06
`IAccountContextBoundary`, so one call answers both "is this chat part of this account context at all"
and "what does this context's membership permit":

- `Active` - may read current content and publish (including the single remaining member of a group).
- `Frozen` - read-only archive of what each ended stint permitted; also what every participant of a
  group with zero active members has.
- `None` - no stint ever, or a chat belonging to a superseded account context.

The permitted history is the **union** of what each stint permits, which is how a rejoin is represented:
the old frozen archive plus the newly shared period, with the gap in between covered by nothing. It is
stated twice, once per message space, and each message is asked about only in its own:

| Messages | Permitted by | Gate |
| --- | --- | --- |
| v1 (`SyncMessages`) | `ChatAccess.Ranges`: the `SyncMembershipHistoryGrants` of the stints, in MessageSequence | `PermitsSequence` / `RangeAt` |
| legacy (`Messages`, which carry `CreatedAt` and nothing else) | `ChatAccess.Windows`: `LegacyHistoryFromUtc`..`EndedAtUtc` plus the shared windows, in time | `PermitsMessageAt` / `WindowAt` |

A v1 message is never ordered against a membership change by time: replicas have their own clocks, and two
changes can carry the same time. Acceptance, addition, removal and departure all take their positions under
the chat's counter row, so a message accepted after a removal lies beyond the removed member's range
whatever either was stamped with. Live delivery, push, unread, recipient sets, shared history and the freeze
all ask `PermitsSequence`/`RangeAt`. A fresh start locks chat counters in chat ID order and records the last
accepted message sequence on every membership of the account, including closed ones. Recipient counts
use that sequence to cap the superseded context's ranges. Only when the sequence is null do they use
the last message dated at or before the context ended.

Every write that orders a legacy message or a membership change by time reads the clock after taking the
chat's counter row, so waiting for a competing write cannot leave the later one with the earlier time.

**Message keys.** Live delivery and sync pages use the permitted message ranges when delivering
keys through `IMessageKeyProvisioningService.UnwrapForAuthorizedDelivery`.

## Why a removed participant keeps its legacy row

Removing or leaving does **not** delete the legacy `ChatsUsers` row: that row is what keeps the
archive readable at every legacy surface (`GET /chat/get-chats`, the message/status queries). The
consequence is that the legacy participant list means "ever a participant", so nothing may use it as a
rights list any more - which is exactly why every surface now goes through the authority:

| Surface | Before | Now |
| --- | --- | --- |
| `GET /chat/get-chats` | legacy participants | membership: active set, or the composition as of this caller's own removal |
| `sync-send-message` | - | active stint, re-checked **inside** the write transaction under the chat lock |
| live recipients | legacy participants | `ActiveLegacyRecipientsAsync` (current contexts with an active stint) |
| push | legacy participants | the participants whose open stint covers the message, decided when the push task is due (docs/push.md) |
| `chat-entered` | marks everything Seen | registers presence only, and none in a frozen archive |
| `message-status-update-received` | every status row of any chat | the status updates of the caller's own messages, and only with an active stint |

## Locks and serialization

One order everywhere: **account → device → session** (stage 05 `TrustedMutation` /
`CheckAndLockDeviceForMutationAsync`) **→ chat** (`SyncChatSequenceCounters` row) **→ the touched
accounts' `SyncAccountCatalogCounters` rows, in ascending legacy user id**. Every stage-07 mutation runs
inside `TrustedMutation`, so a concurrent revoke of the caller serializes against the write and the
broadcast only ever runs after a successful commit.

- **Memberships and fresh starts.** Creation, addition and first projection lock participants' existing
  active accounts with `FOR SHARE` in account ID order before the device, session and chat counter.
  An addition also locks each target's active account after provisioning to cover accounts created
  since the initial locks. A fresh start takes `FOR NO KEY UPDATE` on the account, so it waits for
  the membership and legacy chat link to commit before recording positions and exclusions. This lock
  still allows a writer holding a chat counter to check its foreign keys.

- **Several accounts in one transaction.** This is the first module that locks more than one
  account-scoped counter at a time (an add with several targets, and the projection of a chat with
  several participants). Taking them in the order the request happened to list them deadlocks two
  mutations on *different* chats - the chat row does not serialize those - whose target lists overlap in
  the opposite order. Both multi-account loops therefore iterate a `Distinct().Order()` set:
  `AddMembersAsync`'s targets and `ProjectAsync`'s members. When an add also projects a legacy chat,
  it provisions accounts and locks catalog counters in ascending legacy user order over the combined
  set. This prevents a lower-numbered addition from taking its lock after a higher-numbered founder.

- **Rights vs chat writes.** A membership mutation allocates its change sequence with
  `SyncSequenceAllocator.AllocateChangeSequenceAsync`, which holds the chat's counter row until commit.
  A message acceptance takes the same row inside its own write transaction and re-evaluates the publish
  right under it. A concurrent send and removal therefore have exactly one serialization point, in either arrival order, with no lock-order inversion
  (verified in SQL against a real PostgreSQL: both orders block and then proceed, zero deadlocks).
- **Duplicate exact participant set.** Creation takes `pg_advisory_xact_lock` over a key derived from
  the canonically sorted participant list and only then looks for a chat whose **current active** set
  equals it. Two concurrent creations of the same set cannot both pass; a key collision costs extra
  serialization, never correctness; advisory locks are cluster-wide, so this holds across API replicas.
  There is deliberately **no** unique index over the composition: a group keeps its ChatId through
  composition changes, so a durable constraint on a mutable set would reject legitimate removals. The
  durable constraint that does exist is the one that must never be violated:
  `IX_SyncMemberships_ChatId_AccountId_Active` (unique, `WHERE "State" = 0`) - an active participant can
  never be added again to widen its history, not even under a concurrent double add.
- **Refusals roll back.** The inner, transactional part of a mutation refuses by throwing
  (`ChatMembershipRefusedException`), so a refused attempt cannot leave half a projection or a journal
  entry behind.

New chat names are limited to 200 Unicode characters. Projection takes the first 200 characters
of a longer legacy name and leaves the original intact. Add, remove and leave return the same
404 for a caller who has never held a membership as for a missing chat.

## Idempotence and recovery

- Adding an already-active participant is a conflict (never a second stint). Removing someone who is
  already frozen returns the current state to the active caller. A leave request from a former
  member returns an archived view with empty `ActiveUserIds` and no actor. Neither retry writes
  another change or broadcasts again.
- A crash between commit and broadcast loses only the live event; the next `get-chats` re-derives
  membership from the committed rows.
- `MembershipId` is a fresh lowercase UUID per stint: a rejoin never reopens the old one, so its frozen
  archive and its new rights stay separate records.
- A removal/leave records who ended it (`EndedByAccountId`, null for a voluntary departure) and an
  addition records who added it (`AddedByAccountId`, new in this stage), which is what lets the wire
  `MembershipEvent`'s actor be derived per recipient - and withheld from a removed subject - without a
  second copy on the change journal.

## Blocking

> Stage 09 took over the model behind this section: the blocker is now explicit on
> `SyncPersonalBlocks`, a block can exist with no friendship row at all, and `PersonalBlockDirectory` is
> a thin adapter over `Services/Contacts`'s `IPersonalRelationDirectory`. The rule this module applies is
> unchanged. See `docs/contacts-privacy.md`.

`IPersonalBlockDirectory` answers one question: which of these participants have blocked the actor.
Direction comes from the legacy `Friendships` row, which has no blocker column: a row can only reach
`Blocked` through `POST /friends/request-respond`, whose caller is always the row's `TargetUserId`, so
the blocker is `TargetUserId` and the blocked party is `SenderUserId` (the client's blocked-contacts
list reads the same relation the same way). Only the specified direction is enforced - the blocked party
cannot add its blocker, while any other participant still can. Stage 09 owns the full personal-block
model and is the one place this derivation would change.

## Fresh start (stage 06) interaction

Membership decisions always key on the caller's own `AccountContextId` claim, never on the legacy user
id. Two further rules keep a superseded context's membership from reattaching to its successor:

- projecting a pre-stage-07 legacy chat **skips** any participant whose current context is excluded
  from that chat (the legacy row belongs to the context it replaced);
- adding such a participant is refused rather than silently granted-and-ignored.

The cost is explicit: a phone that started over cannot be re-added to a chat it took part in before,
because the exclusion snapshot still names that chat. Re-admitting such a context requires revisiting
the exclusion itself, which belongs to the stage that owns it, not to an ordinary add.

## Migration

`20261113120000_AddChatMembershipModel` is additive and touches one existing table
(`SyncMemberships`, created by stage 02 and never written to before this stage): two nullable columns
(`AddedByAccountId`, `LegacyHistoryFromUtc`) and the filtered unique index above. No backfill is
required - null means exactly what a pre-stage-07 row means. Apply it with the usual dedicated step
(`dotnet Turbo.dll --migrate-only`, see docs/server-data-migrations.md).

Verified against a real PostgreSQL 17 with hand-transcribed DDL: the filtered unique index rejects a second
active stint while allowing any number of frozen ones, an empty permitted range is not representable
(which is why freezing a stint that was granted no committed message deletes its range row instead of
storing an impossible one), and the frozen-at position must be a real change sequence.
