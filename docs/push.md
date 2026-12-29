# Private push

plan/19-push.md, MESSAGE_SYNC_ANALYSIS.md "Push известия". Every event writes one durable delayed task; the
task is checked right before sending; the body is always `Private`.

## Binding (`/notification`)

One `SyncPushRegistrations` row per device registration, i.e. per account–device pair (a registration
belongs to exactly one account context). All calls need an app-session token and run as a trusted
mutation (`IDeviceNotificationConfig`).

| Call | Body | Result |
| --- | --- | --- |
| `POST /notification` | `{ "token": string, "os": "ios" \| "android" }` (case-insensitive) | `200`. Binds or re-binds the token, clears an ended binding. A new binding starts enabled; an existing one keeps its setting. The same token active on another registration is ended there. `400` for a missing token (max 512 chars) or unknown `os`. |
| `PUT /notification` | `{ "isNotificationEnabled": bool }` | `200`, idempotent. The only call that changes the setting. `404` when the registration has no active binding. |
| `GET /notification` | – | `200 { "isNotificationEnabled": bool }`, or `404` when the registration has no active binding. |

Authentication failure returns `401`. An authenticated token for an ended session fails authorization
with `403` and `X-Session-Trust-Rejected: revoked`, including on a repeated logout. Logout (`POST /device-session/logout`, see
[recovery-module.md](recovery-module.md#logout)) ends the binding together with the device's sessions in one
transaction; the setting is kept. A `POST /notification` in flight at that moment either commits first and
is ended by the logout, or loses trust after authorization and gets `401` at the write check. The binding also stops receiving pushes when the device
is revoked, no session has a valid refresh token, its account context is superseded, or the
provider reports the token as unregistered (APNs `410` / `BadDeviceToken`, FCM `Unregistered` / `SenderIdMismatch`; the binding is ended).

The legacy `DeviceNotifications` table is neither read nor written.

## Tasks

`INotificationDispatch` writes a `SyncPushTasks` row due `Push:DelaySeconds` after the event:

| Kind | Written | Recipients |
| --- | --- | --- |
| `Message` (v1) | in the acceptance transaction, beside the outbox row | derived at dispatch from rights |
| `LegacyMessage` | no longer written; tasks already queued are still sent | derived at dispatch from rights |
| `NewChat` | in the chat creation transaction | the participants except the creator |
| `FriendRequest`, `FriendAccepted`, `FriendRejected`, `Blocked` | in the relation transaction | the one addressed person |

A duplicate or refused v1 send writes nothing; one task per message is enforced by unique indexes.

`PushDispatchHostedService` (every replica) claims due tasks with `FOR UPDATE SKIP LOCKED` and a lease, and
dispatches each in its own scope. The lease is renewed before every provider call and, under the task's row
lock, before the outcomes are recorded; a dispatcher that lost it stops without sending or recording anything
more. Each provider call is bounded by `SendTimeoutSeconds`. For every undecided person, right before sending:

1. message kinds: an open (not frozen) stint that covers the message (a v1 message by its sequence, a
   legacy one by its time), and no suspended personal correspondence; otherwise `NoRights`. The author is never a recipient;
2. chat kinds: the fresh-start boundary (`NotifiableLegacyUserIdsAsync`); otherwise `NoRights`. Contact kinds:
   the request, acceptance, rejection or block that the push announces still holds; otherwise `NoRights`;
3. message kinds: a Seen state of any of the person's contexts; then `Seen`;
4. At each person's turn, the dispatcher lists enabled bindings for trusted devices in the current
   account context with a live session. If there are none, the outcome is `NoEnabledDevice`.
5. Before each subsequent device, the dispatcher checks rights, Seen and presence again. If a check
   stops delivery, an earlier successful send to that person still counts as `Sent`.
   Presence that is `Unavailable` between two devices does not stop the sends already started.
   For an `Offline` person, the dispatcher reads the current token and platform for the same device
   registration and account immediately before each send. It skips devices that no longer have an
   enabled binding. `Unavailable` leaves the person undecided and the task is
   checked again after `Push:PresenceRetrySeconds`, without limit. `Online` also defers the decision
   until `Presence:TtlSeconds` has passed since the event. An online connection then must have opened
   or renewed since the event and suppresses the push for every device.

A decided person (`SyncPushTaskRecipients.Outcome`) is never sent to again. A provider failure leaves the
person undecided (`SentToSome` when another of their devices was reached) and the task is retried with backoff (`RetryBaseSeconds` doubling to `RetryMaxSeconds`)
until `MaxAttempts` failures, then kept as `Failed`. While another recipient awaits a presence check,
the task stays pending past that limit. A retry may reach a device an earlier attempt already reached.
The collapse id replaces that notification.

`POST /operations/push/release` (docs/replicas-rollout.md) gives `Failed` tasks a fresh set of attempts. The
checks above run again, so a message read meanwhile is not shown. A `SentToSome` person is closed as `Sent`:
an old push they may have dismissed would appear a second time. A provider call that timed out counts as
not sent, although the provider may have delivered it.

## Payload

| Field | iOS (APNs) | Android (FCM) |
| --- | --- | --- |
| title | `aps.alert.title` | `notification.title` |
| body | `aps.alert.body` = `Private` | `notification.body` = `Private` |
| `route` | root key | `data.route` |
| `chatId` | root key | `data.chatId` |
| `accountContextId` | root key | `data.accountContextId` |
| collapse | `apns-collapse-id: push-<taskId>`, `apns-push-type: alert` | `android.collapse_key` and `android.notification.tag` = `push-<taskId>` |

`chatId` is the legacy (= v1) chat id for chat pushes and an empty string otherwise. `accountContextId` is
the recipient's account context; a client signed into another context ignores the push. No message id and
no message content is sent.

| Kind | Title | `route` |
| --- | --- | --- |
| `Message`, `LegacyMessage` | `<name> send you a message`, `<name>` by the unknown rule for this recipient | `Chats` |
| `NewChat` | `New Created chat` | `Chats` |
| `FriendRequest` | `New Request` | `Requests` |
| `FriendAccepted` | `Accepted request` | `Contacts` |
| `FriendRejected` | `Rejected request` | `RejectedRequests` |
| `Blocked` | `Blocker request` | `BlockedContacts` |

## Configuration

Section `Push` (env `Push__<Key>`): `DelaySeconds` (5), `PollSeconds` (2), `ClaimBatchSize` (50),
`LeaseSeconds` (60), `SendTimeoutSeconds` (10), `PresenceRetrySeconds` (10), `RetryBaseSeconds` (5), `RetryMaxSeconds` (300),
`MaxAttempts` (8).

Provider credentials are flat keys, supplied by the deployment environment only:

```
ApplePrivateKeyPath=<path to the APNs .p8 key>
AppleKeyId=<APNs key id>
AppleTeamId=<Apple team id>
AppleBundleId=<iOS bundle id>
ApplePushNotificationUrl=<https://api.push.apple.com/3/device/ or the sandbox URL>
AndroidPrivateKeyPath=<path to the Firebase service-account JSON>
```

Without them every send to that platform fails and its tasks end as `Failed` after `MaxAttempts`.
