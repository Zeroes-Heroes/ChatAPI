# Outbox, RabbitMQ and live delivery (stage 12)

`plan/12-outbox-delivery.md`. What happens AFTER the acceptance transaction of stage 11 commits: the
outbox row it wrote is claimed under a lease, published to RabbitMQ, consumed by any replica, and
turned into the v1 live event that carries the whole encrypted message, its key grant and the author's
verification key to every device that may have it.

## Who owns what

| Module | Owns |
| --- | --- |
| `Services/Delivery` | the whole post-commit path: the outbox queue, the broker, and building/publishing the live event |
| `Services/Membership` | who may receive it (`DescribeParticipantsAsync` + `ChatAccess.RangeAt`) |
| `Services/Keys` | unwrapping the protected content key for one authorized delivery (first production caller of `UnwrapForAuthorizedDelivery`) |
| `Services/Authorship` | the `AuthorVerificationKey` that travels with every delivery |
| `BaseHub` | a connection joins its own session group on connect |

## The path

```
acceptance commit (stage 11)  ->  SyncOutbox row (Pending)
  -> IOutboxPublishSignal.Notify()        (same replica; latency only, never correctness)
  -> OutboxPublisherHostedService          claim under lease -> IDeliveryBroker.PublishAsync
  -> RabbitMQ  chat.delivery (direct, durable) -> chat.delivery.live (durable, persistent messages)
  -> DeliveryConsumerHostedService (any replica) -> ILiveDeliveryService.DeliverAsync
  -> IHubContext<BaseHub>.Clients.Group("session:{sessionId}")  -> SignalR Redis backplane
  -> every live session on a trusted device of an account whose rights permit the message
```

The broker payload is identifiers only - `outboxId`, `chatId`, `messageId`, `changeSequence`,
`eventId`, `leaseOwner` and `attemptCount`. The transient message key stays out of SQLite, the outbox,
the broker and logs. The consumer reads the committed message and checks current authorization.

## Claiming

`IOutboxStore.ClaimAsync` is one short transaction:

```
SELECT * FROM "SyncOutbox"
WHERE (Status = Pending AND (NextAttemptAtUtc IS NULL OR NextAttemptAtUtc <= now))
   OR (Status = Leased  AND LeasedUntilUtc IS NOT NULL AND LeasedUntilUtc <= now)
ORDER BY "Id" LIMIT n FOR UPDATE SKIP LOCKED
```

then stamps `Status=Leased`, `LeaseOwner`, `LeasedUntilUtc` and `AttemptCount + 1`, and commits -
before anything is published, so no row lock is ever held across a network call. `SKIP LOCKED` is what
makes two replicas polling at the same instant take disjoint rows without waiting for each other.

## States

| Transition | When |
| --- | --- |
| `Pending -> Leased` | claimed; the attempt is counted here, so a publisher that dies silently still consumes one |
| `Leased -> Published` | ONLY after the broker confirmed the publish and the message really routed |
| `Leased -> Pending` (with backoff) | transient failure: `NextAttemptAtUtc = now + min(max, base * 2^(attempt-1))`, with the reason on the row |
| `-> Failed` | attempts exhausted, or the record can never be delivered (no message, no key, no author key): `NextAttemptAtUtc = NULL`, never claimed again, kept for diagnostics until it is released |
| `Failed -> Pending` | `POST /operations/outbox/release` (docs/replicas-rollout.md): the oldest rows first, `AttemptCount = 0` |
| expired lease | treated as claimable again - the crash-recovery case |

Each batch has a fresh owner. Publishing clears the lease deadline and retains the owner to identify
the attempt. Every settlement checks the owner, attempt and current status in one statement. A consumer
may return the matching leased or published row for retry even if it runs before the publisher records
the confirmation. An earlier attempt cannot overwrite the result.

RabbitMQ also carries the event id and owner as message properties. If the body is unreadable, the
consumer rebuilds the task from the matching outbox row. If neither source identifies a row, the
consumer waits for a confirmed, persistent copy in the durable `<LiveQueue>.invalid` queue before
acknowledging the original. A database or quarantine failure delays redelivery by
`Delivery:RetryBaseSeconds`. The broker message stays unacknowledged during the delay.

## Delivery authorization

Before any key material is materialized, for every participant account of the chat:

1. the account's context is current (a superseded fresh-start context is not a participant at all);
2. `ChatAccess.PermitsSequence(message.MessageSequence)` - the applicable **historical** rights by the
   message's position in the chat, not by its time, so a member added later never reaches back before its
   own range and a removed member keeps exactly its archive;
3. the stint whose range covers the message (`RangeAt`) supplies the delivered `MembershipScope`
   (`membershipId` + `rightsVersion`);
4. the device registration is `Trusted`, the session has no end time and its refresh token has not expired.

Only then is the content key unwrapped - once per task - and zeroed in a `finally`.

## Addressing

`BaseHub.OnConnectedAsync` joins `session:{sessionId}` using the connection's own claims. Messages,
key grants and public statuses go to live session groups through the SignalR Redis backplane. A session
that has ended when the consumer checks the audience is excluded even if its connection is still open
on another replica. A connection also joins `sync-device:{deviceRegistrationId}`, because a replica of the
previous version still sends there during a rolling update.

The event name is `sync-change`, and its payload is one `LiveEvent` as a JSON string encoded with
`SyncProtocol.CreateJsonOptions()` - the same v1 encoding the hub's own v1 methods use.

## Repetition is safe

`EventId` is `{chatId}:{changeSequence}` - derived from the chat change, not minted per attempt - so a
republished task (lost confirm, expired lease) and a redelivered one (missing ack) carry the same id,
which is what the contract's "EventId deduplicates delivery" needs. Delivery itself writes nothing, so
a duplicate costs one extra live event and changes no state.

A released `Failed` row is safe for the same reason, and for one more: it keeps its old position, so a
device that has read past it ignores the event and any other device treats it as a gap. It never creates a
push. A row whose record can never be delivered fails again.

## Unread and positions that carry nothing

An `Unread` change has no task of its own. The transaction that writes a message or a Seen journals the
unread changes it caused directly behind that change, so the task that delivers the change sends each
recipient's own counter right after it, to the same live sessions of that recipient (`SendUnreadBehindAsync`).

Every live event states `ContinuesFromSequence`: the last earlier position of the chat stream that carries
something for the recipient's stint (`SyncStreamContinuity`). Other people's `Unread` and `Membership`
entries and every `DeviceState` entry are not counted, so a device goes over them without an HTTP read;
the periodic `Check` uses the same rule and does not report a difference that holds only such entries.
Positions retention has pruned always count.

Changes that still have no live event, and so leave a gap for the devices they concern: `Chat`,
`Membership` and `MembershipEvent`. A `SyncOutbox` row must name a message, and a rights change needs a
new handshake anyway. Tasks two replicas deliver out of order also look like a gap once.

## More than one kind of task

The v1 receipt surface (`docs/sync-receipts.md`) queues outbox rows for STATUS changes too. A row
therefore carries its own `ChangeKind`/`SecondaryId` and `DeliverAsync` switches on them after
re-reading the row by `task.OutboxId` and checking that the task describes it. Older rows
default to `Message`.

The Seen marks of a send (OwnSend) and of shared history are queued the same way,
but one transaction can mark a whole history: above `LiveStatusRun.MaxLive` (25) marks only the last one is
queued, and the gap in front of it makes a device read the rest in HTTP pages.

A status task may also be a deliberate no-op: a change produced under a FROZEN stint is answered
`Delivered(0)` and addressed to nobody, because an archive's stream ends at its own fixed bound. The
task is finished and acknowledged exactly like any other - the "no audience" outcome this stage already
had for a message nobody is entitled to.

## What this stage does not do

- **No v1 receipts.** `SyncMessageDeviceStates` stays unwritten: a device reports `Received` only
  after its own durable write and successful verify/decrypt, and that surface is a later stage (now
  `docs/sync-receipts.md`). The server's part - handing over the package, the key and the author key so
  the device CAN verify - is what this stage adds.
- **No push.** Push has its own durable queue in PostgreSQL (`SyncPushTasks`, docs/push.md).
  The broker handles live delivery and its invalid messages.
- **No readiness of its own.** The consumer's connection is one input of the replica's live-path
  health; readiness, drain and rebalance are in docs/replicas-rollout.md. With no broker configured,
  both workers log once and stay idle; accepted messages stay in the outbox.
