# Presence and push suppression

Presence decides whether a push is sent: a recipient with at least one online device receives no push
on any of its devices (MESSAGE_SYNC_ANALYSIS.md: "При поне едно онлайн устройство на получателя push
се потиска за всички негови устройства"). The owner is `IPresenceService`
(`Services/PresenceService`), stored in Redis through its own `IConnectionMultiplexer`.

## Model

- One entry per legacy user, device registration and SignalR connection: per user a sorted set
  `{prefix}u:{<legacyUserId>}` (the user id in braces is the cluster hash tag) with members
  `{deviceRegistrationId}|{connectionId}` scored by their expiry (unix ms). A user is online while at
  least one member's expiry is in the future. Expiry scores and the comparison with "now" use the
  Redis server clock (`TIME` inside the scripts), never a replica's own clock.
- The legacy chat a connection has open (`chat-entered`/`chat-exited`) is a field of the hash
  `{prefix}u:{<legacyUserId>}:chat`, keyed by the same member. `chat-exited` clears it only when it still
  names that chat; it counts only while its connection's member is unexpired.
- Both keys also carry a Redis EXPIRE of the TTL, so a user whose every connection stopped being renewed
  disappears on its own.
- Configuration section `Presence`: `KeyPrefix` (default `presence:`), `TtlSeconds` (default 60).

## Lifecycle

- **Connect:** the entry is written only after the authoritative trust recheck in
  `BaseHub.OnConnectedAsync`, which then marks the registered connection trust-confirmed, so an
  untrusted connection is never present. A store failure does not refuse the connection.
- **Renewal:** every `SessionMaintenanceHostedService` tick (15 s) renews the entry of every
  trust-confirmed connection still in this replica's `ISessionConnectionRegistry`, after that tick's
  revalidation, so an aborted connection is not renewed. The renewal step has its own 5 s deadline;
  one that does not finish is abandoned and no new one starts until it returns. The renewal also
  writes an entry whose connect-time write failed. The same renewal runs at once when the Redis
  connection is restored after a failure. A replica that dies stops renewing; its connections expire
  after the TTL. The push dispatcher rechecks online recipients until a full TTL has passed since
  the event, so an entry left by a dead replica cannot by itself suppress the push.
- **Disconnect:** removes only its own member and its own open-chat field; the user's other connections
  and devices stay. `OnDisconnectedAsync` unregisters the connection before removing it, and the renewal
  re-checks the registry after writing and removes any connection that left meanwhile, so a renewal
  racing a disconnect leaves no entry behind.

## Redis unavailable

- Writes never throw into connect, disconnect or the hub methods; the failure is logged and the next
  renewal repairs the entry.
- Reads answer per recipient `Online`, `Offline` or `Unavailable`. `Unavailable` is never treated as
  offline: the push dispatcher sends nothing to that recipient yet and re-checks the task later, without
  limit (docs/push.md).
- Presence is not an input of LiveReady or sync.

## Legacy keys

The previous per-user keys `{userId}_connection_established`, `{userId}_chat_entered_{chatId}` and
`{userId}_current_chat` are no longer read or written. Existing ones are not deleted; they expire by their
own TTL (at most 1 hour and 1 day).
