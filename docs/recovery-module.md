# Recovery and device approval, server side (stage 06)

Stage 06 only (plan/06-recovery.md). Adds `Services/Recovery/` (recovery envelope storage + the
bootstrap recovery route), extends `Services/Sessions/` with approval grants, author-key handoff and the
fresh-start boundary, and adds `Turbo/Controllers/Recovery/`. Message acceptance, sync and membership
remain out of scope.

## Two ways back in, one trust decision

`MESSAGE_SYNC_ANALYSIS.md:153` offers the recovery secret **or** an approval from another trusted device.
Both end at the same owner of the rule, `DeviceTrustService.TryTrustPendingDeviceAsync`:

| account state | approval | recovery proof |
| --- | --- | --- |
| no trusted device, no revocation | not needed (first device) | not needed |
| trusted device exists, no revocation | sufficient | sufficient |
| sticky barrier active (after any explicit revocation) | **required** | never sufficient |

`IsRecoverySufficientAsync` is that same rule, exposed for one earlier enforcement point: the sealed
envelope is **not released at all** to a device the barrier blocks (the plaintext is the account's author
private keys, so refusing only the session afterwards would already have handed them over). The decision
is then re-made under the commit locks for revocation races.

## Recovery envelope

`SyncRecoveryEnvelopes` keeps one row per (account context, recovery version):

- the client envelope (its own nonce/ciphertext/tag, sealed on-device under the Argon2id-derived key with
  the pinned `chat-recovery-v1` AAD) is wrapped a second time under the mounted master secret
  (`IMessageKeyProtector`, purpose `recovery-envelope`), so a PostgreSQL dump alone cannot even start an
  offline guess;
- the KDF metadata is stored in the exact canonical form the AAD is built from, and
  `RecoveryKdfMetadata.FromWire` enforces the pinned algorithm/salt/bounds (`SyncProtocol.RecoveryKdf*`,
  shared with the client) before anything is stored. Tampering with it fails the client's own open,
  because the AAD covers it;
- `VerificationSpki` is public key material held in clear: the private half lives inside the envelope, so
  a `chat-recovery-proof-v1` signature over the server's own challenge is proof that the secret was
  actually used - the server never sees the secret or the derived key.

`StoreAsync` takes account → device → session locks and re-runs the shared `ISessionTrustChecker` rule
under them, so authority granted at HTTP entry cannot be used after a revocation or fresh start commits.
Versions are monotonic and never renumbered server-side (the version is inside the client's AAD).

**One recovery password per account context.** The system password manager holds a single entry per
(domain, phone), and the server cannot observe what it ended up holding, so rotation would be a guess:

- every stored version stays a recovery candidate forever — nothing is ever deleted, because any attempt
  whose confirmation was lost may be exactly the password that was saved;
- `ConfirmAsync` only records the save (idempotent for the same version, `RecoveryAlreadySetUpException`
  for a different one); it retires nothing;
- once a version is confirmed, `StoreAsync` refuses further setups with `RecoveryAlreadySetUpException`
  (HTTP 409) and the client hides the setup entry point;
- at most five unconfirmed uploads per account count in a rolling 24-hour window. An older version
  can still be recovered or confirmed. Versions keep their original numbers.

Envelope and escrow reads return HTTP 503 with the retryable `Unavailable` failure if a known master
secret version is unavailable or its secret cannot be confirmed after an integrity failure. This applies
to both the recovery challenge and `GET /recovery/author-keys`. A version is known if it is well formed
and appears in `SyncMasterKeyChecks` or on another protected record. Reads skip records with malformed
or unknown versions and damaged records under a confirmed secret. Stored rows and the version counter
are preserved.

### Author-key escrow (the update path a frozen envelope cannot have)

The envelope's plaintext can only be re-sealed by someone holding the secret, and the secret lives in
the user's password manager - so an account whose recovery was set up last month would otherwise
recover none of the authorship created since. `SyncAuthorKeyEscrows` closes that gap:

- one row per (account context, recovery version, author key), sealed on-device to the
  version's PUBLIC `VerificationSpki` (ephemeral ECDH P-256 + HKDF-SHA256 + AES-256-GCM, AAD
  `chat-authorkey-escrow-v1` binding account/version/author key/chat/author key version) and wrapped
  again at rest under the master secret (purpose `authorkey-escrow`);
- every candidate publishes its own key (`RecoveryPackage.VerificationKeySpki`), because a device must
  escrow to **every accepted version**, not only the confirmed one: an upload whose confirmation was
  lost may be the password the system manager actually kept, and the recovery routes accept it. Sealing
  only to the confirmed version would silently lose post-setup authorship for exactly that user.
  The number of recipients can grow across upload windows;
- sealing needs no secret, so any trusted device keeps the set complete; opening needs the recovery
  key from inside the envelope, so the server still cannot read a single author key;
- `StoreAuthorKeyEscrowsAsync` takes the same account -> device -> session locks and the same
  commit-time trust rule as the envelope writes, validates every entry before the transaction, and is
  idempotent per author key. A retry replaces an unreadable row if its master key version is unknown
  or malformed. For a known version, a retry replaces an unreadable row only when `IMasterSecretCheck`
  confirms the secret. Readable rows stay unchanged. Reusing the same recovery version and author key
  id with a different chat or author key version refuses the upload.
- `GetRecoveryCandidatesAsync`'s callers hand the entries to the recovering device alongside the
  envelope (`RecoveryBootstrapChallenge.Escrows`, `GET /recovery/author-keys`).

## Approval, bound to the exact request

The approving and requesting devices have no channel between them, so the server carries the approval:
`SyncDeviceApprovalGrants` (PK = the challenge id). The signature itself binds challenge, purpose,
account, requesting device, its key id and SPKI, nonce and expiry; the requesting **local instance** is
bound through the challenge row (`SyncDeviceChallenges.LocalInstanceId`, new in this stage) because the
pinned v1 array has no field for it. Registration re-compares the grant against the challenge it actually
consumed, re-verifies the signature against the approver's *current* key, and claims the grant with a
single conditional `UPDATE` (replay-safe). Approval locks the account and then the challenge until the
grant commits, so cleanup cannot remove the request in between. The approver's device trust **and**
that exact session's liveness are re-read under row locks inside the commit - `ApprovingSession` from
the request body is never authority.

`SyncAuthorKeyHandoffs` carries the author keys the approver sealed to the requesting device's own public
key (ephemeral ECDH P-256 + HKDF-SHA256 + AES-256-GCM, AAD binding the exact pending request), so
approval alone restores the original authorship identity without the recovery secret. Delivery is
**repeatable until acknowledged**: `GET /recovery/handoff` does not consume anything, and
`POST /recovery/handoff/ack` marks it delivered only after the device has imported the keys locally, so a
lost response or a crash cannot destroy the only copy.

### Withdrawing an approval

`POST /device-session/revoke` with the id of a device of the caller's account ends every approval that device
has not used: the grant, its request and the author keys sealed for it. This holds for a trusted device too,
where it is part of the revocation. For a device that is not trusted it is the whole effect: 204, its trust
state and the revocation barrier stay as they are. Without an unused approval the answer is 404, the same as
for an unknown id or one of another account, so a repeated withdrawal answers 404 and changes nothing.

The device's next registration attempt answers 401, and it can ask for a new approval, which works as the first
one did. Registration locks the account before it uses the request and the grant, as approval and revocation
do, so one of a concurrent register and revoke completes first: either the approval is gone, or the device is
trusted and is then revoked with its session. Withdrawal locks the challenges by expiry time and then ID
before updating the grants. It continues if clean-up deletes a challenge while it waits.

## Fresh start and the legacy boundary

`StartNewAccountContextAsync` ends the current context and creates a new `AccountContextId`
(`PreviousAccountId` recorded). Before ending it, it takes the old context's device and session locks in
the module's account → device → session order, so an in-flight legacy write (which holds exactly those
rows through `TrustedMutation`) either commits first - and is then captured by the exclusion snapshot -
or blocks and fails its own commit-time trust check against the now-ended context.

The legacy chat/message tables have no account context and no creation timestamp, so the boundary is
recorded as data: `SyncLegacyContextExclusions` lists the legacy chats that existed for that phone at the
moment of the fresh start. `IAccountContextBoundary` applies it at the surfaces that actually serve them:
`ChatService.GetChats`, `ChatEntered`, v1 message acceptance, and -
because SignalR addresses users by legacy id - recipient-side delivery (`ResolveLegacyRecipientsAsync`
switches an affected phone to per-connection targeting). Push is the same problem without a connection
to target: the push dispatcher addresses a person's CURRENT context only, and `NotifiableLegacyUserIdsAsync`
drops any phone whose current context excludes the chat (docs/push.md). An ended context has no live
session left either way, so nothing legitimate is lost. For every account that never started over, all of this is empty and behaviour is
unchanged.

`POST /recovery/new-context` is **idempotent per the caller's own operation id**. The device mints and
durably stores that id before it sends the request (`Services/Recovery/PendingFreshStart.ts`), and the
successor records it (`SyncAccounts.FreshStartOperationId`, unique per LegacyUserId). A retry after a
lost response or a process death therefore resolves - under the same account row lock - to the context
that operation already created, instead of ending it and chaining another destructive restart; it works
even once the successor has devices and data of its own. An operation whose own context has since been
superseded is **not** resurrected and not disclosed (409): the caller must start a new operation, which
is what an explicit later "start over" is. The lookup is scoped to the authenticated LegacyUserId, so
another identity's operation id names nothing here.

A device enrolls into the successor context as a **new registration of a new local copy**:
`SyncDeviceRegistrations` and `SyncLocalInstances` are each keyed by their id alone, so a
DeviceRegistrationId belongs to exactly one account context and a LocalInstanceId to exactly one
registration. The ids an install used in the context it left can never be registered again, which is why
`DeviceChallengeService`/`LocalInstanceRegistrar` refuse them explicitly instead of letting the write
fail as a key violation, and why the client mints both anew when it starts over
(`Crypto/DeviceKeyContext.startNewDeviceRegistration`, `LocalInstanceIdentity.startNewLocalInstanceId`).
The old rows stay with the old context, trust state and all - nothing is rebound, so this is not a way to
leave a revocation barrier behind: the new registration exists only in the new, empty context. For the
same reason a challenge issued before the fresh start no longer registers at all
(`DeviceEnrollmentCoordinator` checks `EndedAtUtc`, as the recovery coordinator already did).

That refusal distinguishes **one exact case**: when the id's owner is an ENDED context of the same
verified identity (`AccountContextOwnership`), the answer is `DeviceIdentitySupersededException` → **409**,
because a sibling install that was not part of the fresh start would otherwise have no way back in. Every
other foreign owner - another phone's context, live or ended - stays the uninformative 401, so the 409
discloses nothing the caller did not authenticate as. It grants nothing either: the client's response is
to mint new ids and enroll into the CURRENT context, where that context's own first-device/approval/
barrier rules decide, and no second fresh start is performed (the active successor is never ended by it).

Known limit, stated plainly: the connection registry is per-replica, so for a phone
that has started over, a connection parked on another replica misses the live event instead of receiving
the old context's content - the fail-closed side of that limitation.

## Logout

`POST /device-session/logout` (app session, no body) logs the caller's own device out
(MESSAGE_SYNC_ANALYSIS.md:91-95). `DeviceTrustService.LogOutDeviceAsync`, in one transaction that locks
account → device → sessions:

- ends every live session of the registration and clears its refresh capability;
- ends the active push binding; the device's push setting is kept.

Logout is not revocation: the registration stays `Trusted` at the same `TrustVersion` and the sticky barrier
is not set. After commit the ended sessions' connections are aborted with a `SessionControl` notice of reason
`Expired` (the contract has no logout reason). Success returns `204`. An authenticated token for an ended session, including a repeated
logout, fails authorization with `403` and `X-Session-Trust-Rejected: revoked`. Authentication failure
or loss of trust after authorization but before the write returns `401`. A device that logs out and signs in again presents a new registration
(the client wipes its device key), so the account's trust rules apply: approval or the recovery secret while
the barrier is down, never `Blocked` because of a logout.

## Authorization

Both recovery-relevant controllers declare authorization **per action**, with no class-level
`[Authorize]`: ASP.NET Core ANDs controller and action policies, and this project's app-session and
bootstrap requirements demand mutually exclusive token purposes, so a class-level default policy made
every bootstrap endpoint unreachable. This also fixed the inherited `DeviceSessionController`.
`AllowAnonymous` is not used to work around it anywhere.

| endpoint | policy |
| --- | --- |
| `GET/POST /recovery/envelope`, `GET /recovery/approval-requests`, `POST /recovery/approvals`, `GET /recovery/handoff`, `POST /recovery/handoff/ack`, `GET /device-session/devices`, `POST /device-session/revoke`, `POST /device-session/logout` | default (currently trusted app session) |
| `POST /device-session/challenge`, `POST /device-session/register`, `POST /recovery/bootstrap-challenge`, `POST /recovery/bootstrap-register`, `POST /recovery/new-context` | `Bootstrap` (current SMS verification for this device) |

Registration commits only after the SMS send succeeds. Outside development, only Twilio's
`approved` check issues a login code. Each verification replaces the code and verification ID
for that phone and device. Login signs bootstrap tokens without Redis. Both enrollment routes
require a complete P-256 public key and link the proven registration to the verified user device.
Registration and fresh start check the verification again under the account lock. A handoff
acknowledgement rechecks the app session in its write transaction and returns 401 on loss of trust.

Revocation invalidates the linked verification. A registration without a link invalidates all
bootstrap credentials for that user because the legacy codes could be shared. Other app sessions
remain live. A failed login returns HTTP 401 with `SmsVerificationRequired`. An authenticated
bootstrap token with missing or stale verification returns HTTP 403 with
`X-SMS-Verification-Required: true`. A new SMS verification permits login and fresh start again.

Each API process allows three SMS sends per minute per phone across registration and resend, ten
checks per minute per phone across verification and login, and ten binding challenges per minute
per session. Excess requests return HTTP 429.

## Tests and what is not proven here

`tests/RecoveryTests/` (envelope storage/validation/commit-time authority, the recovery-proof route and
the barrier matrix, approval binding/expiry/replay/revoked approver/concurrency, handoff retry+ack,
fresh-start isolation and recipient boundary) and `tests/CryptoTests/CrossLanguageRecoveryFixtureTests.cs`
(AAD parity and AES-GCM interop against the real client-produced fixture) are **authored but not
executed**: this stage prohibits builds, so no `dotnet build/test` was run. Schema/DDL behaviour was
verified instead by applying the migration's own DDL to a disposable PostgreSQL and exercising the
constraints with direct SQL. Native Argon2id timing on real phones remains an on-device check.
