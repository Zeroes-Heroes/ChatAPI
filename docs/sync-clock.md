# The clock: server-authenticated probes and the Seen time selection (part 3)

`plan/continuation-03-clock.md`, the server half. Part 2 (`docs/sync-receipts.md`) stopped at exactly two
receipt kinds and refused `Seen`, because fixing a logical Seen time needs clock rules that did not exist
and a column for the client's original instant that `SyncMessageRecipientStates` still does not have.

This part builds the clock rules and the evidence they run on: a wired probe exchange whose rows are real
from day one, plus a pure selector. Part 3 itself accepted no `Seen` and moved no unread counter.

**Part 4a has since wired the selector** into the one place it belongs — the Seen acceptance in
`MessageStatusService`, under the locks it already holds, with the hub's own `ConnectionId`. The
sections below describe the decision; `docs/sync-receipts.md` describes what is then done with it.

## The exchange

```
ClockProbeRequest  { protocolVersion, device{accountContextId,deviceRegistrationId,localInstanceId}, clientSentAtUtc }
ClockProbeResult   { device, sampleId, clientSentAtUtc, serverReceivedAtUtc, serverSentAtUtc }
```

`BaseHub.sync-clock-probe` takes **one** JSON-string request and answers **one** JSON-string result — or a
`SyncFailure`. Same encoding (`SyncProtocol.CreateJsonOptions()`), same byte cap
(`SyncProtocol.MaxHubMessageBytes`, checked on the real UTF-8 wire bytes before anything is parsed), same
identity conventions as every other v1 method. The existing `ClockSample` and `SeenObservation` contracts
are untouched: the device fills `clientReceivedAtUtc` in **locally** to turn a result into a sample.

Four things make the answer evidence rather than an echo:

1. **The server's instants are the server's.** `serverReceivedAtUtc` is taken when the invocation starts,
   `serverSentAtUtc` immediately before the write. Commit and transport latency land *after*
   `serverSentAtUtc`, so they widen the client's own round trip and therefore widen the conservative
   interval below — they can never make an uncertain sample look precise.
2. **The row is committed before the answer leaves.** `ClockProbeService` writes inside `TrustedMutation`,
   so a concurrent revocation serializes against the probe instead of racing it, and a device that holds a
   `sampleId` holds a row the server can re-read.
3. **The owner is the authenticated one.** The tuple comes from `SyncCallerIdentity.ResolveAsync`; a
   supplied `device` that is not exactly that tuple is `InvalidRequest`, never re-attributed — not even to
   another registration of the same account.
4. **The connection is the physical one.** `ConnectionId` is the hub's own `Context.ConnectionId`, never a
   request field. That is what later distinguishes a real reconnect from a rights refresh on one unbroken
   transport.

The `sampleId` is a fresh 256-bit random token in canonical unpadded base64url (43 characters, inside the
contract's `[A-Za-z0-9_-]{1,128}` id rule). It is never reused: a new exchange always mints a new row,
because reusing an older one would pair a stored `clientSentAtUtc`/connection with a different exchange's
provenance.

All three stored instants are truncated to **canonical UTC milliseconds** before persistence. The wire
carries exactly three fractional digits, so an untruncated row could never compare equal to its own later
echo and every sample would read as tampered with.

## What is stored

`SyncClockSamples` (migration `20261129120000_AddSyncClockSamples`, purely additive, no backfill):

| Column | Meaning |
| --- | --- |
| `Id` | the wire `sampleId`, the primary key |
| `AccountId`, `DeviceRegistrationId`, `LocalInstanceId` | composite FKs chaining instance → registration → account, so one account's device can never launder another's clock |
| `ConnectionId` | the physical SignalR connection the probe was answered on |
| `ClientSentAtUtc` | stored **as claimed, at issuance** — the commitment the device cannot revise later |
| `ServerReceivedAtUtc`, `ServerSentAtUtc` | the server's own, with `CK_SyncClockSamples_ServerOrder` refusing a reversed pair |

Deliberately **not** present:

- **No TTL, no age column, no pruning sweep, no "keep the latest N" ring.** An offline observation may
  cite a sample taken arbitrarily long ago — "age alone does not invalidate offline Seen" — and a
  retention rule that discards valid old evidence would re-introduce an age rule through the back door.
- **No `ConsumedAtUtc`.** A sample is read-only evidence, not a challenge: one offline episode produces
  many observations that all cite the same bracket.
- **No session binding.** A device session ends at every token refresh, while the interval a sample has to
  bracket spans refreshes, reconnects and restarts. The binding is (account, registration, local
  instance).

The growth this accepts is one row per probe. It is bounded by how often the client probes, which is the
client half's concern (one on becoming live, then a slow refresh), and the table is write-once:
no updates, no reads except by primary key.

## When a sample is reliable

Write the four instants as `t1 = clientSentAtUtc`, `t2 = serverReceivedAtUtc`, `t3 = serverSentAtUtc`,
`t4 = clientReceivedAtUtc`, and let `θ` be the server clock minus the client clock. With non-negative
one-way delays, `t3 − t4 ≤ θ ≤ t2 − t1`. `SeenClockPolicy` requires, over the **row's** values (the echo is
only compared against them, never used):

- every timestamp parses as a canonical `…fffZ` UTC instant, and the three server-held ones equal the row;
- `t3 ≥ t2` and `t4 ≥ t1` — no negative elapsed time on either clock;
- `t3 − t2 ≤ t4 − t1` — the round trip cannot be shorter than the server's own share of it;
- the interval is ordered and **both** endpoints lie inside `[−60000, +60000]` ms, **inclusive**.

Requiring the whole interval, rather than a midpoint or an arbitrary RTT cap, is what makes a delayed or
uncertain exchange fall back on its own: a slow probe has a wide interval, and a wide interval leaves the
bound. Lying about `t4` can only shrink the interval around the server-held endpoint `t2 − t1`, which the
device cannot move.

## Selecting the Seen time

`ISeenTimestampSelector` reads at most two rows, scoped to the caller's own tuple, and hands them to the
pure `SeenClockPolicy`. The answer is a `SeenTimestampDecision`: the selected instant, the parsed original
client instant **separately**, and the fallback reason when the original was not selected.

| Case | Result |
| --- | --- |
| no observation, or not a canonical UTC instant | server receipt time; **no original** |
| observation before the message was created, or after the server received the receipt | server receipt time — **replaced, never clamped** |
| cited sample missing, unknown, another device's, echo mismatched, or unreliable | server receipt time |
| **online** (`wasOffline: false`): a reliable probe from **this receipt's own connection**, taken before the observation | the client's observation |
| **offline**: two reliable probes from **two different physical connections**, with `before.clientReceivedAtUtc ≤ observed ≤ after.clientSentAtUtc` and a server timeline that runs `before → after → receipt` | the client's observation |
| anything else | server receipt time |

In every branch after the value parsed, the original client instant is preserved in the decision — part
4a persists it next to the accepted Seen (`SeenClientReportedAtUtc`, `ObservedSeenClientReportedAtUtc`),
so a disputed time can always be explained.

Two consequences worth stating as decisions rather than leaving to be discovered:

- **The later probe is not required to be today's connection.** A queued offline observation is commonly
  delivered after several further reconnects; demanding that the `after` probe match the current transport
  would silently degrade exactly the case this feature exists for. The *stored* pair must differ from each
  other; neither has to equal the receipt's connection.
- **A raw chronological reversal is refused even when both samples pass the skew test.** If the device's
  wall clock jumps between the two probes, each sample can still show an offset well inside 60 s while the
  episode as a whole runs backwards on the server timeline. Each endpoint being individually plausible
  says nothing about an interval that is inverted, so such an episode takes the server's receipt time.
  `SeenClockPolicyTests.Offline_WithAReversedServerTimeline_FallsBackEvenThoughBothSamplesPassTheSkewTest`
  pins that exact shape.

## Known limits, accepted explicitly

- **A wall-clock jump entirely inside the offline window, with no surviving process, is undetectable
  here.** Both probes then read within 60 s and the observation between them is simply wrong. The
  containment check catches the cases where the jump pushed the observation out of the bracket; the rest
  fall through. The blast radius is a wrong Seen *display* time — never a wrong unread count and never an
  access decision. The client's monotonic-vs-wall comparison is a one-way invalidation signal: it can
  prove that a jump happened, never that none did, and it does not survive a restart.
- **The selector's one production caller is the Seen acceptance** (part 4a). It decides a TIME and
  nothing else: a fallback changes what instant is recorded, never whether the receipt applies, whether
  unread moves, or what a device may read.
- **`SyncMessageRecipientStates` has its original-client-time column as of part 4a**
  (`20261130120000_AddObservedSeen`), alongside the acceptance marker that orders first acceptance; the
  device rows gained `ObservedSeenClientReportedAtUtc` in the same migration. Its legacy twin
  (`SyncLegacyMessageRecipientStateEntity.SeenClientReportedAtUtc`) already had one.
- The additive probe contract is recorded in both repositories' `docs/sync-contract-v1.md`.
  Client types live in `src/Types/Sync/Statuses.ts`.

## Deployment

Apply the additive `SyncClockSamples` migration before serving the new `sync-clock-probe`
method: probe issuance already inserts rows in part 3, even though Seen acceptance is deferred.
An older replica may reject the unknown hub method; missing evidence safely falls back to server
receipt time. No status-delivery gate is needed for this separate method.

Before rolling back the migration, stop or roll back every replica serving probe writes.
Dropping the table while those writers are active breaks probe issuance. Dropping saved evidence
also makes observations referencing it fall back to server receipt time; preserve the rows when
retaining the original offline-time evidence is required.

## Tests

- `tests/MembershipTests/SeenClockPolicyTests.cs` — the pure decision, no database: the inclusive 60 s
  boundary at both endpoints and 60001 ms outside it, missing/unknown/foreign/tampered/non-canonical
  samples, negative elapsed time, server processing longer than the round trip, an observation outside the
  message's lifetime being replaced rather than clamped, online wrong-connection, offline same-connection
  (a rights refresh is not an episode), offline one-sample and out-of-bracket cases, a 45-day-old bracket
  still being accepted, and the reversed-timeline refusal above.
- `tests/MembershipTests/ClockProbeTests.cs` — the exchange against a real PostgreSQL: the row is bound to
  the authenticated tuple and the physical connection, the client's claimed time is stored as claimed, the
  server's instants are canonical milliseconds, every refusal (version, non-canonical timestamp, another
  device's tuple, a revoked device) writes nothing, and the selector accepts this device's own probe while
  refusing another copy's.
