# Server data migrations (stage 02)

Schema migrations are a separate, explicitly invoked step, not something that runs implicitly on
every API startup. This document covers the deployment step itself, the additive migration
convention the sync tables follow, how to stand up an isolated PostgreSQL for `tests/ServerDataTests`,
and the sequence/snapshot identity conventions the schema relies on.

## Why migrations are a separate step

Normal `dotnet Turbo.dll` / `dotnet run` startup (`Turbo/Program.cs`, `Main`) never calls
`AppDbContext.ApplyMigrations()`. If it did, every replica of a multi-replica deployment would race
to mutate the schema concurrently on startup, and a new version's migrations could partially apply
before being verified. Instead:

- `dotnet Turbo.dll --migrate-only` is a dedicated CLI mode (checked first in `Main`) that builds a
  minimal host with **only** configuration and the database connection (`AddDatabase`) - Redis,
  Twilio, Firebase, SignalR and JWT are never initialized for this path - then calls
  `AppDbContext.ApplyMigrations()` and exits.
- Run it **once**, before the first replica of a new version starts serving traffic (e.g. as a
  Kubernetes Job/initContainer, a CI/CD deploy step, or manually for docker-compose).

### Config/connection semantics

`--migrate-only` reads the exact same configuration keys as normal startup
(`Services/Extensions/ServiceCollectionExtension.cs`, `AddDatabase`): `Host`, `Port`, `Username`,
`Password`, `Database`, `IncludeErrorDetails`, sourced from environment variables (and `../.env` via
`DotNetEnv` when not running under `DOTNET_RUNNING_IN_DOCKER_COMPOSE`) - the same `.env` file
`docker-compose.yml`'s `chatserver.api` service already uses via `env_file: .env`. There is no
separate connection-string format for the migration step; it is the application's own database
connection, just without the rest of the application wired up.

### docker-compose example

`docker-compose.yml` defines `chatserver.api` built from `./Turbo/Dockerfile` with `env_file: .env`
(unchanged by this stage - no compose file edits were made, to keep this stage's footprint minimal).
Since compose can no longer rely on implicit auto-migration, run the migration step once before
bringing the API up:

```sh
# One-time (or per-deploy) schema migration step, using the same .env docker-compose already loads:
docker compose run --rm chatserver.api dotnet Turbo.dll --migrate-only

# Then start the API normally:
docker compose up -d chatserver.api redis
```

`docker compose run --rm` reuses the `chatserver.api` image/env/volumes without publishing its ports
or starting the long-running process, so it is safe to run repeatedly (applying migrations is
idempotent - already-applied migrations are skipped).

## Rolling, additive schema order

Every stage-02 table is new (`Sync*`); no existing legacy table (`Users`, `Chats`, `Messages`,
`MessagesStatus`, `UserDevices`, ...) is altered, and no existing column is added, dropped or
renamed. Verify this for any future migration on this model with:

```sh
dotnet-ef migrations has-pending-model-changes --project Database/Database.csproj --startup-project Turbo/Turbo.csproj
```

and by inspecting the generated migration for anything other than `CreateTable` (an `AlterColumn`,
`DropColumn` or `RenameColumn` touching a pre-existing table is a sign the change is not additive
and needs a different approach - e.g. add-then-backfill-then-switch across two deploys instead of a
single in-place alter). This additive discipline is what makes "two simultaneously running versions"
safe during a rolling deploy: an old-version replica that has never heard of the new `Sync*` tables
simply never queries them, and a new-version replica finds them already created by the
`--migrate-only` step that ran before it started.

### Rollback caveats

`dotnet-ef database update <previous-migration>` rolls back cleanly in this stage (verified: all 20
`Sync*` tables drop, 0 legacy tables/columns touched) **only while no replica has written real data
into the new tables yet**. Once any `SyncMessages`/`SyncOperationResults`/etc. row exists, rolling
back drops that data permanently (the `Down()` migration is a straight `DropTable`, not an
archive/export step). Only roll back before the first `--migrate-only` + deploy of a version that
actually writes to these tables, or after confirming the data loss is acceptable (e.g. a disposable
test database).

## Isolated PostgreSQL for `tests/ServerDataTests`

`tests/ServerDataTests` runs its full migration chain against a real PostgreSQL and must never point
at a shared/production database - tests create, mutate and drop real rows. `DatabaseFixture` reads
connection coordinates from:

| Env var | Default |
| --- | --- |
| `SERVERDATATESTS_PG_HOST` | `127.0.0.1` |
| `SERVERDATATESTS_PG_PORT` | `55432` |
| `SERVERDATATESTS_PG_USER` | `postgres` |
| `SERVERDATATESTS_PG_DB` | `chatapp_plan02_test` |

Point these at any disposable PostgreSQL 17 instance (a locally extracted binary, a throwaway
container, etc. - not the application's real database). Example:

```sh
SERVERDATATESTS_PG_HOST=127.0.0.1 SERVERDATATESTS_PG_PORT=55432 \
SERVERDATATESTS_PG_USER=postgres SERVERDATATESTS_PG_DB=chatapp_plan02_test \
  dotnet test tests/ServerDataTests/ServerDataTests.csproj
```

The fixture calls `Database.Migrate()` once per test run, so the target database only needs to exist
and be reachable with `trust`/matching credentials - the fixture applies the full migration chain
itself. Drop and recreate the database between unrelated test sessions if you want a clean slate;
nothing about the tests requires state to persist across runs.

## Sequence and snapshot identity conventions

These conventions are enforced at the database level (CHECK constraints, filtered unique indexes,
composite foreign keys), not only in application code, so they hold even if a future stage's service
layer gets them wrong:

- **0 is reserved for "nothing applied/sent in this stream yet"; the first real item is always 1.**
  `SyncChatSequenceCounterEntity.NextMessageSequence`/`NextChangeSequence` and
  `SyncAccountCatalogCounterEntity.NextCatalogSequence` seed at 1
  (`Database.Sequencing.SyncSequenceConventions.FirstSequence`), and every persisted sequence column
  (`SyncMessages.MessageSequence`/`ChangeSequence`, `SyncChatChanges.ChangeSequence`,
  `SyncCatalogEntries.CatalogSequence`, `SyncMembershipHistoryGrants.FromMessageSequence`/
  `ThroughMessageSequence`/`FrozenAtChangeSequence`) has a `> 0` CHECK constraint. This keeps the
  wire contract's "0 items applied" (a fresh Resume position for a newly authorized stream) and
  "item #1 applied" permanently distinguishable, which an inclusive "position reached" cursor
  compared with `> reportedPosition` depends on to avoid skipping the first committed item.
- **`AcceptedMessage.OwnSendThroughSequence` is the accepted message's own `MessageSequence`.**
  The first message has boundary 1. A retry returns the original boundary even after later sends
  (see `docs/message-acceptance.md` and `tests/MembershipTests/MessageAcceptanceTests.cs`).
- **`SyncAccountEntity.LegacyUserId` is unique only among currently-active contexts.** `EndedAtUtc`
  (nullable; `NULL` = current) is the lifecycle marker; the unique index
  (`IX_SyncAccounts_LegacyUserId_Active`) is filtered to `WHERE "EndedAtUtc" IS NULL`, and a CHECK
  constraint requires `EndedAtUtc >= CreatedAtUtc` when set. This allows a fresh account context for
  the same legacy phone/user while the old, blocked context and all its data are retained (never
  deleted) - see `RelationalIntegrityTests.Account_FreshContextAlongsideRetainedEndedContext_*` and
  `Account_WithTwoCurrentContexts_ForSameLegacyUser_IsRejected`. Setting `EndedAtUtc` itself is a
  later-stage (recovery/auth) responsibility; this stage only provides the schema shape.
- **`HistoryRange.StateSnapshotId` has no dedicated storage column.** `SyncMembershipHistoryGrantEntity`
  does not store a `StateSnapshotId`: for a frozen range (`FrozenAtChangeSequence` set), the
  snapshot identity on the wire IS the grant's own `MembershipId` - the exact id
  `SyncMembershipMetadataSnapshotEntity` and `SyncMembershipMessageStatusSnapshotEntity` are already
  keyed and foreign-keyed by, so the service layer that serializes `HistoryRange` for a frozen range
  should emit `StateSnapshotId = MembershipId` rather than a second, separately-stored and
  unconstrained identity for the same thing. A still-open (not yet frozen) range has no frozen
  snapshot to name. No "live fixed view" snapshot mechanism exists anywhere else in this schema yet,
  so this stage deliberately does not add a column that would claim to provide one; a later stage
  that introduces a live-view snapshot concept should define and persist that identity explicitly at
  that time, rather than this stage inventing a placeholder for it now.


## Receipt outbox discriminator (27 November 2026)

`20261127120000_AddReceiptOutboxDiscriminator` adds `SyncOutbox.ChangeKind`
(non-null integer, default `1` = `Message`) and nullable `SecondaryId` (up to 100
characters). Existing outbox rows and older message producers retain message-delivery
semantics. Receipt producers persist the status kind and recipient account/local-instance
reference in the same transaction as the status change. A delayed delivery therefore does
not depend on a chat-journal row that retention may already have removed.

`SecondaryId` holds exactly one id - the subject account context for a `RecipientState`
row, the reporting local instance for a `DeviceState` row - because one reference identifies
the row a pointer points at. The value is always copied from a row the server already
resolved. The owning device registration is read
back from `SyncMessageDeviceStates`, not stored here a second time.

Apply this migration before any replica that reads the columns. A replica older than the
columns must not run beside one that queues status rows: it treats every claimed row as a
message delivery and would re-ship the message body and its content key under a new
`EventId`. Stop such replicas before starting this version.

Do not roll back these columns while status tasks remain: that would erase their delivery
meaning. Stop the replicas that queue them first and let the queue drain.


## Observed Seen: acceptance order and original client instants (30 November 2026)

`20261130120000_AddObservedSeen` adds three nullable columns and one CHECK constraint:

- `SyncMessageRecipientStates.SeenAcceptedSequence` (`bigint`) - the chat change sequence the
  person's FIRST public Seen was accepted at. This, not `SeenAtUtc`, is what orders "first":
  a second device can deliver a genuinely earlier offline observation hours later, and a
  `min(SeenAtUtc)` rule would move a public time somebody was already shown backwards.
- `SyncMessageRecipientStates.SeenClientReportedAtUtc` (`timestamptz`) - the client's own
  claim for that first Seen, kept even when the server's receipt time was selected instead.
  Null for the logical reasons (`HistoryShared`, `OwnSend`), which have no observer.
- `SyncMessageDeviceStates.ObservedSeenClientReportedAtUtc` (`timestamptz`) - the same claim
  for the private per-copy record, which keeps its own instants independently of the public
  one.
- `CK_SyncMessageRecipientStates_SeenOrder`:
  `"SeenAtUtc" IS NULL OR ("SeenAcceptedSequence" IS NOT NULL AND "SeenAcceptedSequence" >= 0)`.

The migration back-fills `SeenAcceptedSequence = 0` onto every existing Seen row in the same
migration as the CHECK, so no window exists in which a Seen row has no marker. Zero means
"accepted before acceptance order was recorded", which is exactly what those rows are: they
sort ahead of everything accepted afterwards and keep their previous deterministic
instant/reason tie-break among themselves. **A newly established Seen uses a positive
sequence** - the allocator never hands out zero (a chat counter starts at
`SyncSequenceConventions.FirstSequence` = 1) and `ApplyFirstSyncSeenAsync` throws rather than
record a first mark below it. Copying an existing historical mark onto a later stint
preserves its zero marker; that is the same canonical fact travelling, not a new acceptance.

The CHECK is the guard against the one real corruption risk. An un-upgraded replica still
writes Seen rows - `MessageAcceptanceService` (OwnSend) and `ChatMembershipService`
(HistoryShared) do it outside the receipt surface - and such a row would arrive with a NULL
marker, be read as the historical zero, and silently outrank every properly ordered mark.
The database refuses it instead. That is a deliberate trade: a failed write is loud and
recoverable, a mis-ordered public Seen is neither.

Required order, and it is a **coordinated** one rather than a rolling upgrade:

1. pause mutating traffic - sends, membership changes and receipts, i.e. every writer that
   can produce a status row;
2. apply this migration;
3. upgrade **every** replica that writes statuses, not only the ones serving `sync-receipt`;
4. resume traffic.

Rolling back loses semantics, not just storage. Without `SeenAcceptedSequence` the surviving
rows are orderable only by their instants - the precise rule this migration exists to
replace - so a public mark accepted after a later-delivered earlier observation moves
backwards on the first read after the rollback. Without the two original-instant columns a
selected time that fell back to server receipt can no longer be explained at all. If a
rollback is unavoidable, stop the new writers first and accept both losses explicitly.


## Membership start positions and master secret checks (24 December 2026)

`20261224175256_AddMembershipStartAndMasterKeyCheck` adds:

- `SyncMemberships.StartedAtChangeSequence` (nullable `bigint`, CHECK `> 0`) - the chat change position at
  which the change that added the member began. Together with the position in the freeze snapshot it bounds
  which membership events a stint may see, independently of the clocks of the replicas.
- `SyncMasterKeyChecks` - one known text per master secret version (`docs/key-module.md`). It starts empty;
  the first upgraded replica writes the row of its current version.

The migration back-fills the position from the additions that are still in `SyncChatChanges`; members added
by one change share its first position. A stint whose addition retention has already removed keeps `NULL`, and
its start is told by time. The back-fill updates `SyncMemberships` in one statement and holds the table's row
locks until it ends.

Order: apply the migration, then upgrade the replicas one at a time. An older replica runs beside new ones: it
ignores both additions. A stint it creates has `NULL`; new replicas read its position from the journal, and
retention stores it before it removes the addition. Finish the upgrade within the 30 days the journal is kept:
retention of an older replica does not store it. Before the upgrade every replica needs its master
secret folder mounted (`docs/replicas-rollout.md`), because a new one does not start without it.

Rolling back drops both; nothing else refers to them. Stop the new replicas first, since they read the column.

## Verified devices and sync identifiers

`20261226101134_BindVerifiedDevicesAndAlignSyncIds` adds a nullable verification ID to
`UserDevices` and a nullable foreign key from `SyncDeviceRegistrations` to that device.
A filtered unique index permits one verified row per user and device ID. Existing rows start
without a verification ID. Their next bootstrap requires SMS verification. Existing app sessions
continue to use their own trust checks. The revocation guarantee applies once all replicas run
the new checks.

Author key, device registration and local instance IDs fit 128 characters throughout the sync
tables. Downgrade requires all stored values to fit the former 100-character columns.

`20261229104354_WidenOutboxSecondaryId` widens `SyncOutbox.SecondaryId` from 100 to 150 characters,
so it holds a full 128-character local instance ID. Apply it before the replicas that rely on it.
Downgrade requires all stored values to fit 100 characters.

`20261229110004_RecordMembershipPositionAtAccountEnd` adds the nullable
`SyncMemberships.LastMessageSequenceAtAccountEnd`. A fresh start fills it for each open membership of the
context it ends. Apply it before any replica that reads or writes the column. Existing rows stay null and
keep the answer by time.
