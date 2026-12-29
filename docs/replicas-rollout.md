# Replicas, readiness and rollout

How one API replica reports its health, leaves a rolling update without dropping its clients, and
gives up part of its connections when replicas are added (MESSAGE_SYNC_ANALYSIS.md, plan/21).

## Dependency health

`DependencyHealthMonitor` probes every `Health:ProbeIntervalSeconds` (default 5), each probe bounded by
`Health:ProbeTimeoutSeconds` (default 3):

| Dependency | Probe | Required when |
| --- | --- | --- |
| PostgreSQL | `CanConnectAsync` in its own scope | always |
| Redis (presence, SignalR backplane) | `PING` on the multiplexer both share | `RedisConnection` is set |
| RabbitMQ delivery consumer | the consumer is registered and consuming over an open connection and channel | `Delivery:ConnectionUri` is set |

Nothing counts as healthy before the first probe.

- **Readiness** = PostgreSQL reachable and the replica not draining. Redis and RabbitMQ are shared by
  every replica, so failing readiness on them would take every replica out of the balancer and stop
  HTTP sync too, which keeps working while the socket path is down.
- **Live path** = every configured live dependency (Redis, broker consumer) healthy and the replica
  not draining. While it is unavailable:
  - `SyncReadiness.LiveReady` is false. The durable initial-restore marker does not depend on it.
  - `sync-handshake` and `sync-exchange-positions` with `Kind=Check` answer
    `SyncFailure(Unavailable, retryAfterMs)`. Resume and Acknowledge still record restoration progress.
  - When it becomes unavailable, every local connection gets a `session-control` notice with reason
    `DependencyUnavailable`. The connection stays open.

## Endpoints

Anonymous. They return the status only.

| Path | Answer |
| --- | --- |
| `GET /health/live` | 200 while the process serves requests |
| `GET /health/ready` | 200 when ready, 503 otherwise |

HTTPS redirection does not apply under `/health`, because many probes count a redirect as success.

## Connection limits

| Limit of `/chatHub` | Value | Client side |
| --- | --- | --- |
| from the WebSocket upgrade to the hub handshake request | 45 s (`HandshakeTimeout` in `AddServices`) | one start is given 45 s, 90 s after one that ran out of time; its library waits 30 s for the handshake answer |
| silence of the client | 30 s (SignalR default) | it pings every 15 s |
| silence of the server | it pings every 15 s (SignalR default) | the connection is given up after 30 s |

The first limit is one network round trip, so a network with answers of 26 s still connects. The upgrade
already needs a valid access token, so only signed-in callers can hold a connection open that long.
Anything in front of the replicas must let the connection stay silent for at least 45 s.

## Draining

A stop signal (SIGTERM, SIGINT, SIGQUIT) is handled by `ReplicaHostLifetime`, which replaces the
console lifetime:

1. readiness turns off (503) before the stop request returns;
2. the replica waits `Rollout:ReadinessGraceSeconds` (default 5), so the balancer stops routing to it;
3. every local connection, oldest first, gets `session-control` with reason `Draining` (bounded by
   `Rollout:NoticeTimeoutMs`, default 2000). Hub invocations already running on it may then finish for
   `Rollout:InvocationGraceMs` (default 5000); after that the connection is closed and whatever still runs
   is cut off. Invocations arriving on it after the notice are not started; they fail when it closes.
   Connections are moved in portions of `Rollout:PortionSize` (default 100) that start
   `Rollout:PortionIntervalMs` (default 500) apart, without waiting for earlier portions. Every connection
   is moved within `Rollout:DrainSeconds` (default 15): when the portions would not fit, each of them grows
   evenly (above about 1700 connections with the defaults). Connections registered during this step are
   moved right after it;
4. the replica waits until the closed connections have sent everything queued on them, including the
   notice, until `Rollout:DrainSeconds` runs out but at least `Rollout:NoticeTimeoutMs`;
5. only then does the host stop. Hosted services stop as before and leave their work recoverable.

The drain runs before the host stop because SignalR closes every connection on `ApplicationStopping`
without sending what is still queued on it. The stop order is pinned by `ReplicaRolloutTests`
(MembershipTests) against a real Kestrel host.

Steps 2-4 take at most `ReadinessGraceSeconds + DrainSeconds + 2 × NoticeTimeoutMs` (24 s with the
defaults). The host's own stop then takes at most `HostOptions.ShutdownTimeout`, set to 30 s in
`Program.cs`. The orchestrator's grace period before it kills the process (Kubernetes
`terminationGracePeriodSeconds`, Docker `stop_grace_period`, which defaults to 10 s) must be longer than
the sum; `docker-compose.yml` sets 60 s. Raising any of these bounds means raising the grace period too.

A draining replica refuses new live sessions (`Unavailable` on the handshake). It stays draining until
it is restarted.

## Operations

`Operations__Secret=<operations secret>` enables the endpoints below. Without it they answer 404. Each
call carries the secret in the `X-Operations-Secret` header; anything else is 401. No user token is
used.

| Call | Answer |
| --- | --- |
| `GET /operations/connections` | `{ connections, movable, draining }`: this replica's hub connections, how many a rebalance may move now, whether it drains |
| `POST /operations/drain` | 202 `{ connections }`: readiness off, then every connection moved as in "Draining"; the process keeps running. 409 while another drain or rebalance runs |
| `POST /operations/rebalance` body `{ "count": n }` | 202 `{ selected }`: moves up to `n` of the oldest connections that are at least `Rollout:MinConnectionAgeSeconds` (default 300) old, as in "Draining" step 3 but always in portions of `Rollout:PortionSize`, however long that takes; readiness stays on. 400 for `n < 1`; 409 while draining or while another operation runs |
| `POST /operations/outbox/release` body `{ "count": n }` | 200 `{ released }`: up to `n` of the oldest `Failed` live deliveries (`SyncOutbox`, shared by all replicas) get a fresh set of attempts. 400 for `n < 1` |
| `POST /operations/push/release` body `{ "count": n }` | the same for `Failed` push tasks (docs/push.md) |
| `POST /operations/keys/rewrap` body `{ "masterKeyVersion": "v", "count": n }` | 200 `{ masterKeyVersion, rewrapped, failed, remaining }`: up to `n` records protected by an older master secret are moved to version `v`. 400 for `n` outside 1..1000; 409 when `v` is not this replica's current version |

The age limit keeps a connection that has just moved from being moved again.

Release after the cause of the failures is gone. Released rows are older than new ones and are claimed
first, so `count` bounds how long they hold new deliveries back. Repeat the call until it answers less than
`n`.

## The master secret folder

A replica does not start without `MasterSecret__DirectoryPath` (a folder with one `{version}.key` file of
exactly 32 raw bytes per version), `MasterSecret__CurrentVersion` and the file of that version. The files
are kept outside the repository, the image and PostgreSQL, and are mounted read-only.

`docker-compose.yml` mounts the host folder `MASTER_SECRET_HOST_DIRECTORY` and sets the path inside the
container. `.env` supplies:

```
MASTER_SECRET_HOST_DIRECTORY=<absolute host path of the folder>
MasterSecret__CurrentVersion=<version>
```

The files must be readable for the container's `app` user. Compose refuses to run while the folder variable
is not set.

## Rotating the master secret

1. Put the new secret file beside the old one on every replica. Restart nothing with it as current until
   all of them have it: a replica without the file cannot open what another one writes with it.
   The files must be identical: a replica whose current secret differs from the first one's does not start,
   and pages with records of an older version whose file is wrong answer `Unavailable` until it is corrected
   (`docs/key-module.md`, "Resolving a refused secret").
2. Make the new version current on every replica (`docs/key-module.md`) and finish that rolling update. A
   replica still on the old version keeps writing records under it.
3. Repeat `POST /operations/keys/rewrap` with the new version until `remaining` is 0. Any replica may take
   the call, also several at once. It re-encrypts the protection only; messages, signed packages and
   rights do not change and connected clients are not affected.
4. `failed` counts records the call could not open; the log names them. They stay as they are and stay in
   `remaining`. Do not remove the old secret while any of them may still be opened with it. One call stops
   after 1000 failures.
5. Retire the old secret once all replicas have switched and no old records remain. Protected refresh
   replies are rewrapped with their original replay deadline. Purged replies have no key to move.

The call reads each of the four tables once to find and count the old records; there is no index on the
version.

## Rolling update

1. Apply migrations once with `--migrate-only` (docs/server-data-migrations.md), including any
   coordinated exception listed there.
2. Start the new replicas and wait for `/health/ready`.
3. Stop the old replicas one at a time with SIGTERM; each drains as above.

With a single replica the same stop drains it. Its clients reconnect once a replica is ready again.

## Added replicas

`ConnectionRebalancer` moves a part of the established connections to replicas added later. Every
`Rollout:RebalanceIntervalSeconds` (default 30; 0 turns it off) each ready replica publishes its
connection count in the shared Redis, in the hash `{Presence:KeyPrefix}replicas`, and reads the others'. An
entry expires after three missed passes and is withdrawn when the replica drains or stops.

- A replica acts only on its own excess over the average of the replicas it counts, and only when the
  excess is at least `Rollout:RebalanceMinExcess` (default 10) and a tenth of the average.
- One pass moves at most `Rollout:PortionSize` connections or a tenth of its own, whichever is more, and
  never more than the excess. They move like those of `POST /operations/rebalance`: oldest first, in
  portions, with the `Draining` notice, and only when at least `Rollout:MinConnectionAgeSeconds` old. So one
  connection moves at most once in that time.
- A single replica moves nothing. Neither does a replica without a configured or reachable Redis.
- A replica of an older version publishes nothing and is not part of the average.
- A ready replica the balancer does not route to stops counting: each replica that moves connections leaves
  one below the average out after three own moves during which its published count did not rise. It counts
  again at the first rise, whoever connects, or when it leaves the hash and returns.

The moved clients reconnect through the balancer, which decides where they go; it must balance by active
connections.

`POST /operations/rebalance` moves connections at once, also below these limits.

## Client obligations

The client reads the `session-control` reason:

- `Expired`, `Revoked`: the session is over.
- `Draining`: reconnect with a randomised delay and keep the session. Do not sign out.
- `DependencyUnavailable`: treat the socket as unavailable (no sending) and retry the handshake/Check
  with backoff. Do not sign out.

## Outside this repository, not verified here

- The production ingress or balancer is not configured in this repository. It must route WebSockets,
  balance by active connections, and use `/health/ready` for readiness. Without sticky sessions every
  client must connect with WebSockets and `skipNegotiation`.
- The Docker `HEALTHCHECK` is still a TCP probe.
- The real connection distribution behind a balancer has not been measured.

The client repository's `scripts/end-to-end-sync.sh` (its `docs/end-to-end-sync.md`) runs two local
replicas against the shared PostgreSQL, Redis and RabbitMQ. It checks cross-replica delivery, a
`SIGKILL` after commit before the answer, a crashed publisher's lease taken over by the other replica,
a rolling stop with `Draining`, a 10/0 to 5/5 rebalance, a single replica, and a Redis outage. During
the outage `DependencyUnavailable` reaches the connections on both replicas and readiness stays 200;
after the restore `LiveReady` returns and a Check finds the change missed during the outage. Revoke and
logout on one replica send a best-effort notice to the connection on the other replica (the harness
requires it within 10 s). The other replica closes the connection when a session check detects the
ended session. The timer ticks every 15 seconds, but checks run sequentially and can be delayed by
earlier work or a slow database. There is no 15-second closure guarantee.
