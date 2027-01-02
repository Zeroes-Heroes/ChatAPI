# Personal contacts and profile visibility, server side

`Services/Contacts/` is the single owner of what is between two people, and
`Services/Authorship/IMessageAuthorshipAuthority` answers which messages their author could revise. They
apply to `GET /friends`, `POST /friends/add/{targetPhone}`,
`POST /friends/resend`, `POST /friends/request-respond`, `POST /friends/block|unblock|remove`,
`GET /chat/get-chats`, `GET /chat/history`, the hub's `sync-send-message`, and the push fan-out.

The membership module asks about blocks through `IPersonalBlockDirectory`, a thin adapter over
`IPersonalRelationDirectory`.

## The durable model

`SyncPersonalBlocks(BlockerUserId, SubjectUserId, CreatedAtUtc, LiftedAtUtc?)`, primary key on the
**ordered pair**. The legacy `Friendships` row has no blocker column — a row could only reach
`Blocked` through `POST /friends/request-respond`, whose caller is always the row's `TargetUserId` — so
it can express neither "the request's SENDER blocked the other party" nor a mutual block. This table
does both.

- Keyed by **legacy user ids**, like the friendship it overlays, so a fresh start (`docs/recovery-module.md`: a new
  `AccountContextId` on the same phone and the same `Users` row) keeps a block exactly as it keeps a
  friendship. Starting over is not a way to shed a block, in either direction.
- One row per ordered pair forever: a re-block reuses it (`LiftedAtUtc` back to null). That is what
  makes block/unblock converge after a lost response and a retry.
- **No backfill.** Legacy rows that already reached `FriendshipStatus.Blocked` are unioned in by
  `PersonalRelationDirectory`, with the blocker derived as `TargetUserId`. Lifting such a
  block also restores that row to `Accepted`, or the legacy half would stay in force.

**`Friendships.Status` keeps its original meaning** (the friend-request lifecycle). A block is a
separate directional overlay, projected onto what a client sees by
`PersonalRelationProjection.Project`. That is what lets an unblock restore new correspondence
exactly: unblocking removes the overlay and the underlying `Accepted` relation applies
again, with no "previous status" to store and get wrong. **Removing a contact** is the legacy
`Rejected` status, writable by *either* party; adding a removed contact again
is a new request over that row. Removing is not unblocking: when the row itself is a legacy `Blocked` one,
the same transaction first records its block in `SyncPersonalBlocks` under the row's blocker, who alone can
still lift it.

## Friend requests

A pair keeps one `Friendships` row, whose `SenderUserId`/`TargetUserId` always name the sender and the
recipient of the **latest** request.

| Call | Accepted when | Otherwise |
| --- | --- | --- |
| `POST /friends/add/{targetPhone}` | the pair has no row, or a `Rejected` one, and no block; the caller becomes the row's sender | 403 for a block, 409 for `Pending`/`Accepted` |
| `POST /friends/resend?userId=` | the same, and the caller is the sender of the pair's `Rejected` row | 404 for anyone else, exactly as for an unknown id |
| `POST /friends/request-respond?userId=&status=` | the row is `Pending` and the caller is its recipient | 404 when that person has sent the caller no request, 409 when the request is no longer `Pending`; repeating the committed answer succeeds and announces nothing |

`resend` exists because a person who is no longer a contact reads `unknown`, so the client has no phone
to call `add` with. Every condition is read again under the pair's lock: of two simultaneous requests
from both sides one becomes `Pending` and the other gets 409, and an answer that waited behind a removal
does not restore the contact. A block through `request-respond` is `POST /friends/block`.

## Who can be acted on

`POST /friends/block|unblock|remove` accept a person the caller has **met**: a `Friendships` row, a block
row (also a lifted one) or a common chat, including one that either of them has left. Anyone else gets the
404 of an id that does not exist, so user ids cannot be probed through these endpoints. `POST
/chat/add-members` applies the same rule to everyone it adds (docs/membership-module.md).

## The correspondence gate

`ChatAccess` carries `PersonalCorrespondenceSuspended` and `CanSendNewMessages`
(`State == Active && !PersonalCorrespondenceSuspended`). Only **creating new content** is closed:

| | before a block | after a block |
| --- | --- | --- |
| `CanRead` / history | true | **true** |
| `CanSend` (active stint: `chat-entered`, presence, Seen) | true | **true** |
| `PermitsMessageAt` for the existing messages | true | **true** |
| `CanSendNewMessages` (`sync-send-message`, the chat list's composer) | true | **false** |

That split is a requirement, not an accident: the permitted old messages stay readable and keep receiving
status changes.

`ChatAccessAuthority` consults the directory only for a **personal** chat — a projected chat whose
persisted `SyncChats.Kind` is `Direct`, or (for a chat without a membership projection, which carries no kind) a
legacy chat with exactly two participants, the same rule its creation applied. A group is never gated:
a personal block leaves participation and correspondence in common groups as they are. The counterpart is read
from the legacy participant list, which never changes for a personal chat and survives everything.

What suspends it: either side holds an active block, **or** the two are not currently accepted contacts
(a removal). A personal chat could only ever be created between accepted friends, so "no row" means the
relation was ended.

## Profile visibility

`IProfileVisibility` is the only resolver. A subject is **known** to a viewer when

1. it is the viewer itself; or
2. a `Friendships` row exists between them with status `Pending` or `Accepted` (or a legacy `Blocked`,
   which replaced a request its blocker could see), **and** the subject does not actively block the viewer.

Everyone else reads `ProfileIdentity.Unknown` — the literal name `"unknown"` and an empty phone: a
stranger sharing a group, a removed contact, a rejected request, and the blocker of the viewer. It
fails closed (an unresolvable or non-existent id answers Unknown rather than being skipped), and it is
deliberately **directional**: after A blocks its contact B, A still sees B, B sees `unknown`.

A viewer's own block neither discloses nor hides. A blocked stranger is listed in the viewer's block list
as `unknown`, with the user id the block is lifted by.

`Pending` discloses on purpose: a friend request is an explicit disclosure by whoever typed that phone
number, and its recipient needs the identity to answer it at all.

`ResolveAsync` checks many subjects for one viewer, and `ViewersWhoKnowAsync` checks many viewers for
one subject. Each reads friendships and active blocks in a single SQL statement, in one round trip.

### Where the answer is actually used

| Surface | Rule |
| --- | --- |
| `GET /friends` | names/phones resolved; the block projected over status and `isInitiator`; a block with **no** friendship behind it is listed too (otherwise it could never be lifted); the caller's status/role filters applied **after** all of that |
| `friend-request-answer` event | each party receives the other party’s id and the effective status. An active block in either direction takes precedence over the answer. |
| `friend-request` event | the sender's identity resolved from the RECIPIENT's point of view |
| `personal-relation-changed` event | both parties, each with its own copy — the same projection `GET /friends` returns |
| push (messages) | the sender's name in the title is resolved per recipient when the task is dispatched, so one group message is titled with the name for some recipients and `unknown` for the strangers in it; the body is always `Private` (docs/push.md) |
| push (new chat, friend request/accept/reject, block) | no profile data: fixed title, body `Private` |
| `POST sync/v1/profiles` | v1 identities by account context, from the caller's point of view; ids outside the caller's chats read `unknown` |
| v1 `ChatSnapshot.canSendNewMessages` | the caller's `ChatAccess.CanSendNewMessages`; a flip journals one `Chat` change per personal chat and one catalog entry per active stint |

`GET /chat/get-chats`, `GET /chat/history` and the hub's message/membership events carry **no profile
data at all** — only numeric user ids — so there is nothing to hide there. The actor of a
removal is withheld from the removed subject's copy of the membership change, and a frozen metadata snapshot
names participants by id; a surface that renders those ids must use the resolver.

## Prepared author rights (`Services/Authorship/`)

`IMessageAuthorshipAuthority.RevisableByAuthor` answers "may this caller, from this device, edit or
delete this message": the message is its own, it is still inside a window this caller holds —
**including a frozen archive** — and the caller carries its account/device claims
(`AppSessionRequirement` has already re-checked trust for this request). `GET /chat/history` returns it per message as `canAuthorRevise`. A v1 message carries the same
answer in `MessageDelivery.canAuthorRevise` on history, delta and live deliveries.

The server has no edit or delete operation. One would have to ask this authority **and**
re-validate trust at the moment of the write through `TrustedMutation`, exactly like every other
mutation here: a read-time answer is not a write-time authorization.

## Locks, concurrency and recovery

- **Lock order: account → device → session → pair → chat → catalog.** Every relation write — `POST /friends/block`,
  `unblock`, `remove`, `add/{targetPhone}`, `resend` and `request-respond` — runs inside `TrustedMutation`
  (account → device → session) and first takes the pair's advisory lock through
  `PersonalCorrespondenceJournal.LockPairAndReadSuspensionAsync`, then reads the suspension. Only when
  the suspension flips does `AppendIfFlippedAsync` take each projected Direct chat's counter (ascending
  chat id) and the catalog counters of its active stints (ascending legacy user id).
- **A send racing a block** has exactly one serialization point:
  the message acceptance takes the chat's
  `SyncChatSequenceCounters` row `FOR UPDATE` inside the write transaction and then re-reads the rights
  — now including the block. Either the message commits before the block is visible, or the send waits
  and is then refused. A committing block does not delay an unrelated rights read.
- **Blocking is one conflict-tolerant statement**, not read-then-insert. `TrustedMutation` locks the
  caller's *device* row, which serializes two attempts from the same device but **not** two devices of
  one account, nor a retry overlapping its own first attempt. A read-then-insert would fail on
  `PK_SyncPersonalBlocks`, while
  `INSERT … ON CONFLICT … DO UPDATE` leaves exactly one active row. `CreatedAtUtc` is preserved while a
  block is already in force, so a retry cannot move the moment it started; only re-blocking a lifted row
  re-dates it. Only a new or reactivated block queues a push.
- **Unblocking is a conditional `UPDATE`** (`… AND "LiftedAtUtc" IS NULL`), so two concurrent lifts
  converge on one committed time and neither can fail.
- **Broadcast strictly after commit.** Request cancellation after commit cannot interrupt the reads
  or sends for either side. A crash before broadcast loses only the live event.
  The next `GET /friends` and `GET /chat/get-chats` re-derive the
  whole state from committed rows. Nothing here is keyed by session, connection or sync
  session, so a reconnect invalidates nothing.
- **Authorization.** Every endpoint is on an `[Authorize]` controller (`AppSessionRequirement`, re-checked per
  request), every write re-validates trust while holding the
  device row, and a refusal is a plain refusal.

## Migration `20261115120000_AddPersonalBlocks`

One additive table, no existing column changes, no backfill. Apply it with the usual dedicated step
(`dotnet Turbo.dll --migrate-only`, see docs/server-data-migrations.md). Every constraint and index
name here fits PostgreSQL's 63-character identifier limit.

The ordered pair is one row, the opposite
direction is a second row, a self-block and a block of a non-existent user are both refused, lifting and
re-blocking reuse the row, the "who has blocked me" direction uses the secondary index, a legacy
`Blocked` row still counts through the derivation above, a removal flips the status without touching any block row, and deleting a user leaves nothing
dangling.

## Identity on new surfaces

1. **Profile data.** `UserEntity` holds `Name` and `Phone` only. `ProfileIdentity` is the single place any
   further profile field is added.
2. **Sync-protocol surfaces.** `POST sync/v1/profiles` (docs/sync-contract-v1.md) is the v1 identity
   surface and resolves through `IProfileVisibility`; any further v1 surface that renders identities
   must do the same rather than read `Users` directly.
