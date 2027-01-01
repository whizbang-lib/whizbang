# Subject-scoped data protection (G1: GDPR crypto-shred)

Status: **complete** (2026-12-15). Every slice shipped: S0 #2983, S1 #2876 and #2908, S2 #2942, S3 #2984, S4 #3064
(with the #3018 fix), S5 #3092, S6 #3111, and the central service's broker push (C2) #3094. Tracking issue #2850 closed;
archived.

Design source: docs proposal `proposals/subject-data-protection.md` (2026-07-23). This plan reconciles it with
the code on develop as of 2026-12-05 and records the owner's decisions of 2026-12-05, which override the
proposal where they differ. Tracking: #2850, board card "GDPR crypto-shredding
(G1)" (Release 1.0), ADO Feature 18936.

## Goal

A developer marks the fields that hold a subject's sensitive data. Whizbang encrypts them under a key per
(subject, class, purpose) held in a shared key store, keeps them unreadable to the database, blocks queries
the database cannot answer, and erases a subject by destroying keys, reaching the event store, every service's
projections, broker copies, WAL, replicas and backups.

## Owner decisions (2026-12-05)

1. **One shared key store across services.** Ciphertext travels on the wire as well as at rest, so a single
   key destroy erases the data in every service and in broker copies (dead-letter queues, retention). Every
   service resolves keys from the same store. Consequences:
   - The first provider is the **Whizbang central service** (decision 5). `ISubjectKeyStore` stays the seam so
     other providers (Azure Key Vault, HashiCorp Vault, AWS KMS) plug in without touching the pipeline.
   - Erasure is one destroy plus a durable broadcast `SubjectErased` signal; each service drops cached keys
     and redacts its own projections. Nothing per-service decides whether to erase.
2. **Projection storage is per field, both modes supported, with a service default.**
   `[Protected(..., Storage = ProtectedStorage.Plaintext | Ciphertext)]`, with a service-wide default
   (`Whizbang:DataProtection:DefaultProjectionStorage`, shipped default `Ciphertext`: the easiest path is the
   safe one). Plaintext fields are queryable and erased by rebuild-redact. Ciphertext fields are erased by the
   key destroy alone.
3. **Queries the database cannot answer are blocked, never silently wrong.** A filter, sort, group or join
   over a ciphertext field is a compile-time error (analyzer over lens queries) and a runtime error in lens
   query translation (for expressions the analyzer cannot see). Never an empty or misordered result.
4. **Hashed indexes for lookups.** `[Protected(..., Indexed = true)]` stores a keyed hash (HMAC) beside the
   ciphertext. Equality lookups on that field are rewritten to the hash comparison. Only equality: range,
   prefix, sort and LIKE stay blocked. The hash key is per (class, purpose), held in the key store, so a
   lookup works across subjects. The hash lives only in projection rows, never in the event store, and the
   erasure cascade clears it (a ciphertext field's hash column is nulled by the cascade even though the
   ciphertext itself needs no rewrite).

5. **The central service is a 1.0 prerequisite; the key store is its first capability.** A minimal
   Whizbang central service (#1474) moves from 2.0 into 1.0 to host the shared key store. The rest of #1474
   stays 2.0. "Optional" (2026-11-30) still holds: a deployment without the central service either plugs in
   another `ISubjectKeyStore` provider or does not use `[Protected]`; nothing else in Whizbang depends on it.
6. **Keys never live in the service's own database (owner, 2026-12-05).** A separate-database key provider is
   an allowed option: keys in a dedicated key database reached over its own connection, usable directly by a
   deployment without the central service, and the same code serves as one of the central service's backends.
   It refuses to start when its connection resolves to the database that holds the service's event store or
   perspectives (same server and database name), so the weak configuration cannot be reached by accident.

## What exists today (seams G1 plugs into)

- **Serialize:** `EnvelopeSerializer.SerializeEnvelope` (`Messaging/EnvelopeSerializer.cs:28`) and the
  runtime-typed `Dispatcher._serializeToJsonEnvelope` (`Dispatcher.cs:5208`). The event store is filled from
  the outbox in SQL, so a field encrypted at serialize is ciphertext on the wire, in the outbox and in
  `wh_event_store` with no SQL change.
- **Per-property converter precedent:** packed vectors. The generator attaches
  `properties[i].CustomConverter` (`MessageJsonContextGenerator.cs:1910`, `StoredVectors.cs:73`).
- **Event-field to column precedent:** `[SupersedingKey]`: a generated accessor registers with
  `SupersedingEvents`, it is stamped into `EnvelopeMetadata` (`Dispatcher.cs:5313`, `CompositeInboxFanout.cs:461`,
  `ReceivedInboxMessageBuilder.cs:170`), and SQL copies `metadata->>'sk'` into a column.
- **Read:** `IEventStore.DeserializeStreamEvents` (EF `EFCoreEventStore.cs:887`, Dapper
  `DapperPostgresEventStore.cs:569`), called by the perspective drain (`PerspectiveWorker.cs:2218`).
- **Key wrapping:** `IMessageBodyKeyWrapper` (`Offloads/IMessageBodyKeyWrapper.cs:17`), with
  `LocalAesKeyWrapper` and `RotatingAesKeyWrapper`, wraps any key with associated-data binding: reused as the
  KEK for subject DEKs.
- **Signals:** `ISignalBus` with durable broadcast payload signals (precedent `PartitionAssignmentPublishedSignal`).
- **Temporal engine:** `IScheduleManager` one-shot schedules. **Rebuild:** `IPerspectiveRebuilder.RebuildStreamsAsync`.
- **Projection documents:** `PerspectiveDocumentSerialization` (Persistence profile); split-mode hydration
  `SplitModeChangeTrackerHydrator`.
- **Placeholder:** `Disposition.CryptoShred`, refused everywhere (`StreamPrefixTruncator.cs:288`).
- Next migration: the next free number on develop (S4 took 1306 and 1307). Diagnostics: next free ids from `diagnostic-ids.txt`.

## Alignment with the event body locator plan (`plans/event-body-locator.md`)

That plan (2026-11-19) reserves a **Shredded** body location ("absent, key destroyed", read back as a marker; a
perspective that needs the content gets an erasure error naming the event) and records erasure as the one
origin-decided, propagated cleanup. G1 is reconciled with it as follows:

- **Field-level shredding keeps the body Inline.** Destroying a subject key redacts that key's fields; the
  body, its other fields and its locator are unchanged. Nothing is rewritten.
- **Shredded is the whole-body case.** When every protected field of a body is under destroyed keys and the
  type declares that its body is entirely the subject's (`[DataSubject]` events, or an opt-in), the erasure
  cascade may move the locator to Shredded and drop the ciphertext. That is an optimization over redaction,
  never required for erasure: the key destroy alone already erased the data.
- **Layered bodies:** layers of a protected field are encrypted under the same subject key as their base, so
  shredding the base's key shreds its layers ("erasure follows pointers"). Shared (content-addressed) bodies
  are never shared across subjects: protected ciphertext differs per key, so two subjects never collapse.
- **Transport:** that plan says other services always receive a full event. Under G1 the full event carries
  ciphertext for protected fields; a receiver decrypts through the central service like any reader.
- **Integrity:** digests hash identities, not payloads, so redaction and Shredded never change a digest.
  Erasure is origin-decided and propagated, as both plans state.

## The hard constraint: converters are synchronous, key fetches are not

System.Text.Json converters cannot await. Every crypto touchpoint therefore runs inside a **key lease**
acquired before serialization or deserialization:

- **Write:** a generated accessor (like `[SupersedingKey]`) returns the event's subject ids. Before
  serializing, the dispatcher resolves the event's refs (subject ids x the type's declared (class, purpose)
  pairs) with `GetOrCreate` and opens an ambient lease; the generated per-property converter encrypts from it.
  Subject ids are stamped into metadata (`ds`) and copied by SQL into `wh_event_store.subject_ids uuid[]` with
  a GIN index (the erasure locator).
- **Read:** the drain and every event-store read take subject ids from the row (column or metadata) and
  acquire the lease before deserializing. A ref the lease cannot resolve (erased) reads as redacted.
- **Gravity:** the lease is acquired by the pipeline, never by callers. A guard test fails if any
  serialize/deserialize entry point that can carry a protected type runs without one; a protected field
  serialized with no lease throws rather than writing plaintext.

## Slices (each one PR, code + docs, strict TDD, wired end to end)

### S0. Minimal central service hosting the key store (prerequisite)
Design plan: `plans/archive/central-service.md` (draft for owner review). Questions it answers:
- Packaging and hosting: a Whizbang host a deployment runs as its own service.
- **All services call through the central service.** It is the only component that talks to the key
  backend, so services never hold backend credentials, and authorization, audit and erasure have one place.
  Services see `ISubjectKeyStore`, implemented by the central-service client; the interface stays open so a
  non-Whizbang provider remains possible, but that is not the designed topology.
- **The backend seam is inside the central service.** It keeps keys through its own provider:
  by default its own database (`wh_subjects`, DEKs wrapped by a KEK through
  `IMessageBodyKeyWrapper`, the KEK in e.g. Azure Key Vault), or keys held in a backend such as Azure Key Vault
  itself. The service API, caching, authorization and audit stay the same whichever backend it uses.
- Protocol: key fetches are on the drain hot path, so request/response over an authenticated API (HTTP or
  gRPC), batched (`GetMany`), not request/reply over the message bus. Erasure notifications go out as a durable
  broadcast signal.
- Authentication and authorization of calling services (workload identity / mTLS, pluggable), and an audit of
  every destroy.
- Availability: what a service does when the central service is unreachable (reads redact or fail? writes of a
  protected event must fail, never fall back to plaintext); caching bounds that window.
- Presence detection, so the rest of #1474 can later layer on the same host: central management of operating
  mode, feature flags and configuration (owner, 2026-12-05), each optional over the per-service baseline.
S1 tests run against an in-process provider and the central-service provider.

### S1. Protected events, end to end
Attributes (`[DataSubject]`, `[DataSubjectId]`, `[Protected(DataClass, purpose?, Storage?, Indexed?)]`, open
`DataClass`); analyzers (protected value used as a stream id or key; `[DataSubjectId]` on a protected member;
protected member on a type with no subject id). `ISubjectKeyStore` (single and selector operations, dry run)
the central-service client provider, and the separate-database provider (with its same-database refusal);
`IFieldCipher` (AES-GCM, envelope `{dek-id, version, alg, nonce}`); `ISubjectKeyCache` with sliding expiry
and ref-counted leases; generated converters; write and read lease wiring; `subject_ids` column (migration 932).
**Locks:** the outbox, the wire and `wh_event_store` hold no plaintext for a protected field; a perspective
applies plaintext; with the key destroyed the event still materializes with that field redacted and other
keys' fields intact; a protected type serialized outside a lease throws.

### S1 status
Shipped in #2876 (S1, #2875) and #2908 (the key-store startup check over consumed and written types, #2900).

### S2. Protected projections and the query guard
**S2 decisions (owner, 2026-12-07):**
- **The projection storage default stays runtime configuration** (`Whizbang:DataProtection:DefaultProjectionStorage`,
  shipped `Ciphertext`). Consequences: the compile-time analyzer treats an unmarked member as ciphertext (querying it
  needs an explicit `Storage = Plaintext`, or `Indexed = true` for equality); the runtime guard uses the resolved storage;
  readers accept both stored forms for every protected member, so flipping the default never breaks a written row (new
  writes take the new form, a rebuild converts the rest); the key goes through the normal options and config-key
  machinery.
- Queries the database cannot answer are refused (analyzer error with a new WHIZ id, runtime translation error naming
  model, member and operator), never an empty or misordered result.
- `Indexed = true` stores a keyed HMAC beside the ciphertext, key per (class, purpose) in the key store; equality (and
  `Contains` over values if cheap) is rewritten to the hash; range, prefix, sort and LIKE stay refused; the hash lives
  only in projection rows.

**S2a shipped on `feat/2918-protected-projections` (storage and lens reads):** `ProtectedStorage` and
`ProtectedAttribute.Storage`; `DataProtectionOptions.DefaultProjectionStorage`; perspective models protected by the
generator (`ProtectedDocumentFieldConverter`, a getter that names the model so the value is sealed under its subject,
the document envelope also naming its key: `sub`, `cls`, `pur`); `ProtectedDocuments` names the flow's keys (the
perspective worker, every runner, the EF Core store and every lens query name them; the Dapper store relies on the
pipeline); Entity Framework reads each protected document member through `ProtectedJsonValueReaderWriter` and never
writes one; the analyzer treats a perspective model like a message. A protected member that is not a scalar the
document maps (`[PhysicalField]`, a split model's promoted column, a nested object) is refused when the EF model is
built.

**S2b shipped on the same branch (hashed lookups, the query guard, reads that never wait):** `Indexed = true` stores
HMAC-SHA256 of the value's persistence form under a per-(class, purpose) index key beside the sealed value (`"h"`); index
keys live in the key store (`GetOrCreateIndexKeysAsync`, the key database's `wh_index_keys`, apart from subject keys) and
are loaded by the startup step. The EF Core query compiler runs the guard and rewrite before parameter extraction:
`member == value`, `!=` and `Contains` on an indexed member become `jsonb_extract_path_text(data, 'Member', 'h') = @hash`
with the hash a client-side parameter, served by a generated expression index; every other filter, sort, group or join
over a sealed member is refused (`ProtectedDataException`, WHIZ152 at build time, WHIZ153 for unstorable members). The
drain never waits for a key: it prefetches each batch's document keys for the subjects its protected events name, and the
runner's one key seam (`_keysOfAsync`, called by each fold as it produces a model, and at the end of every replay)
resolves every folded model's keys before anything serializes it, so a save site added later is covered without a
change; snapshot reads and the drivers' raw row reads prefetch the keys their documents name before deserializing. No
existing seam gathered the dirty models before serialization (each stream's write is serialized as it is prepared), so
the seam sits where models are made rather than where they are written. Locked by the live drain tests and the guard over
every runner entry point that saves, in `Whizbang.Data.Postgres.DataProtection.Integration.Tests`, the project of their
own that protected events read by a perspective need (as #2900). An asynchronous lens query buffers its rows and
prefetches their keys before materializing; a synchronous query waits, bounded by `Whizbang:DataProtection:KeyFetchTimeout`
(documented limitation). A destroyed date or time reads as its own default (an optional one reads as its type's default
through Entity Framework, documented and locked).

Per-field projection storage (plaintext or ciphertext, service default), ciphertext through the Persistence
profile, decrypt once per drain batch on load and encrypt once on save. Hashed index columns for `Indexed`
fields. Lens query guard: analyzer error plus runtime translation error for filter/sort/group/join over a
ciphertext field; equality on an indexed field rewritten to the hash. **Locks:** every blocked operator
throws at translation and is flagged at compile time; an indexed equality lookup finds the row; a ciphertext
column holds no plaintext.

### S3. The erasure cascade
`EraseSubjectAsync` / `EraseSubjectClassAsync` / `EraseSubjectPurposeAsync` / `EraseManyAsync(selector)`, each
with dry run (preview equals effect). Destroy keys, broadcast durable `SubjectErased`, every service evicts its
cache and locates its streams via `subject_ids`: Sourced plaintext fields rebuild-redact, ephemeral rows purge,
hashed-index columns are nulled, snapshots at or below the erasure are invalidated; audit tombstone. Decide the
meaning of `Disposition.CryptoShred` for streams here and remove its refusal. **Locks:** the proposal's (a)-(e),
across two services sharing a key store.

**S3 decisions (#2980, 2026-12-09):**
- **The erasure feed is gap-free per key database.** A destroy deletes its keys and appends its entry in one statement,
  numbered from a head row (`wh_subject_erasure_head`) that the statement locks until it commits. Sequences are therefore
  gap-free and in commit order, so a follower that has applied `n` has seen every erasure at or below it and never has to
  tolerate a gap (a database sequence would let `n + 1` commit before `n`, and a follower would skip `n`). Destroys are
  rare, so serializing them on one row costs nothing that matters. A dry run, and a destroy that removed nothing, append
  nothing. The contract (`SubjectErasure(Sequence, Selector, Removed, ErasedAt)`, `GetErasureSequenceAsync`,
  `ReadErasuresAsync(afterSequence, max)`) is what the central service (#2852) serves over its API.
- **Exactly one instance per service cascades each erasure through a row lock, not a named lock.** The cascading instance
  holds the service's cursor row (`wh_subject_erasure_cursor`, migration 1176) `FOR UPDATE SKIP LOCKED` in an open
  transaction, and the tombstone and the cursor's move commit in it. The claim ends with its connection, so it cannot
  outlive a crashed instance and needs no lease renewal or lock definition; a named lock (#1390) would add both for no
  gain here. Every instance drops cached keys itself, before any cascade: the cascading instance evicts first and rings
  the others with the durable `SubjectErasedSignal`, whose payload is the feed sequence only (no subject id on the wire).
- **What the cascade clears.** Rows are found two ways: by the streams whose events name the subject
  (`wh_event_store.subject_ids`, GIN) and by the read model's own locator: each protected model's table carries a
  `subject_ids` column, GIN-indexed, filled by a trigger from the model's `[DataSubjectId]` members on every write
  (`PerspectiveSubjectIds` startup step, migration 1176), so a row keyed by any stream is found. Snapshots of those rows
  are redacted first (the erased members removed), never deleted: a snapshot may be the only copy of a truncated stream's
  early history, and what is not the subject's stays (owner directive, 2026-12-09). A Sourced projection whose model
  stores a member under an erased key as plaintext is rebuilt (`RebuildTrigger.Erasure`); a row no rebuild reaches (keyed
  by a stream whose events do not name the subject) has its erased members removed in place, its version moved; a model
  that only seals members under an erased key gets its keyed hashes removed; rows of ephemeral streams are purged. A
  restored archived stream names its subjects again (from each event's metadata `ds`, then its payload).
- **Unavailable is not erased.** A failed poll or cascade step throws, changes nothing it had not finished and leaves the
  cursor; the next poll retries. A perspective whose fold throws on a redacted value holds its service's cascade at that
  erasure until it is fixed; the key destroy has already erased the data. The follower records the failure, and the
  `subject-erasure` health component reports degraded, naming the erasure, so an operator sees it without logs.
- **`Disposition.CryptoShred` for streams:** the prefix truncate discards the range as `Delete` does once every subject
  key its protected events are sealed under is destroyed, and keeps it (`crypto_shred_keys_live`) while one is held or
  cannot be checked; an unanswered key store aborts the truncate. The ephemeral reaper (held for the retry backoff, never
  forced through its failure path) and the whole-stream disposition (deferred) give it the same meaning (owner, 2026-12-09:
  accepted). Reason: keys belong to subjects, not streams, so a
  stream cannot destroy them for itself; a stream's data is shredded by erasing its subjects, after which what is left of
  the range is unreadable and can go (the body-locator plan's "Shredded" case at range granularity, without a locator
  change).
- Next migration after S3: 1177.

### S3 status
Shipped in #2984 (#2980).

### S4. Scheduled, bulk and retention erasure; telemetry
Per-(subject, class, purpose) schedules on the temporal engine, retention sweeps as bulk selector erasures, OTel
meters (requests by level, keys destroyed, streams rebuilt, redactions, cache hit/miss).

**S4 decisions (#3009, 2026-12-09):**
- **One erase path, and the origin travels on the selector.** A scheduled erasure and a retention batch call
  `ISubjectEraser.EraseManyAsync`, as an erasure asked for directly does. Why it ran (`SubjectErasureOrigin`: on demand,
  scheduled, retention) is a member of `SubjectKeySelector`, not a parameter: the selector is what every key store
  provider already records with a destroy and serves in its feed, so the origin reaches every service's tombstone
  (migration 1306) and the meters through the path the erasure takes, with no signature of `ISubjectKeyStore` changed.
  An erasure's level (subject, class, purpose, selector) is read from the selector's shape, so it needs no channel at
  all.
- **A scheduled erasure is a keyed one-shot schedule, and nothing is stored beside it.** One pending erasure per target
  (subject, class, purpose): the schedule's key and id are derived from the target, so scheduling it again moves it.
  Pending erasures are listed from `wh_schedules` itself, so a listed erasure is exactly one the engine will fire.
  Reschedule is the engine's update (refused once the schedule has fired); cancel is its cancel. The occurrence is a
  command on a control stream of its own, handled by a receptor in the shared Postgres assembly (a receptor cannot live
  in Core), registered by both drivers.
- **A key's age is its creation.** A retention policy is (data class, purpose, period); a key is erased once it was
  created longer ago than the period. Creation is the only age true of everything the erasure removes; data written after
  the erasure gets a new key and a new period. The key database dates `created_at` on the store's clock (as it dates an
  erasure), and the bound is a new selector member, `CreatedBefore`, which the store applies and which is never an axis:
  a selector with only an age is still open and refused. No member was added to `ISubjectKeyStore`.
- **A policy covers exactly its purpose.** No purpose means the class's default key, as in `SubjectKeyRef`, not every
  purpose of the class. One policy per (class, purpose).
- **The sweep: bounded, previewed, one instance per service.** Each policy's keys are listed with `DescribeAsync` and
  erased in batches of `BatchSize` subjects, each batch a selector naming class, purpose, subjects and the age bound. The
  dry run asks the same question and takes no lock. The sweep holds a named session lock (#1390) in the service's
  database; an instance that finds it held erases nothing. The lock is per service database, not per key store: two
  services that both configure a policy for the same keys each ask, and the second finds the keys gone (a destroy is
  idempotent). A lock per key store would need a lock in the key store, which no provider has.
- **Meters are observable and need no change to the follower.** The cascade is counted by a decorator around whichever
  `ISubjectErasureCascade` is registered, when a cascade completes; the lag is read from the follower's `Polled` signal;
  cache hits and misses and blocking key fetches are read from counts the cache and the leases keep.
- **An age bound fails closed.** A provider applies `CreatedBefore` only when it says so
  (`ISubjectKeyStore.SupportsCreatedBefore`, the interface's last member, default `false`); the registered store refuses
  an age-bound selector for any other provider before the provider is asked, and the sweeper asks the same before it
  reads or locks. Chosen over a conformance test alone because forgetting then produces a refusal, not a dropped bound;
  the contract test (`SubjectKeyStoreContractTests`) holds a provider that claims support to it. The central wire
  carries the bound and the origin, on routes of their own (`/keys/aged/...`) so a central service that predates them
  answers "not found" rather than drop the bound.
- **Scheduled erasure depends on occurrence delivery (#3018), fixed in the same change.** A fired occurrence reached no
  receptor in a hosted service: its envelope was written under keys no worker reads (migration 1307), and the outbox
  drain passed over destination-less rows. The drain now receives an occurrence at `PreOutboxInline` (the stage the
  schedule receptors already registered at), asks the pre-fire hook first, applies the schedule's run-as principal, and
  leaves a failed occurrence uncompleted (bounded by the outbox attempt limit). The follower's first poll waits for the
  key database's tables.
- S4 took migrations 1306 and 1307.

### S4 status
Shipped on `feat/3009-scheduled-erasure`.

### S5. Central-service key backends (companion packages) and backend migration
Backends behind the central service: Azure Key Vault first, then HashiCorp Vault and AWS KMS. Re-wrap
migration between backends (key count bounded, data untouched, dual-read cutover); services see no change.

### S5 status (#3065, `feat/3065-key-vault-backend`)
Azure Key Vault and backend migration built; HashiCorp Vault and AWS KMS stay later companion packages behind the same
seam. Decisions (details in `plans/archive/central-service.md`, C3 status):
- **The vault holds the key encryption key, not each key.** The key database keeps the catalog, the wrapped keys, the
  erasure feed and the destroy audit for every backend, so a destroy is still one statement and the feed stays gap-free.
- **Two-level wrap:** the vault wraps one key per vault key (`wh_central_vault_keys`), unwrapped once per instance and
  `VaultKeyLifetime`; data keys are wrapped under it in process. The drain's batched reads cost no vault call.
- **Migration re-wraps in place:** a key keeps its id, version, material and age; reads try the target, then the source.
- **Pseudonymized subject ids (owner, folded into #3065), off by default:** the key database stores the first 128 bits of
  `HMAC-SHA256(pepper, subject)` in the existing `subject_id` column (every lookup keeps its index) and the id sealed
  beside it (AES-256-GCM, key derived from the pepper, random nonce; the value names its pepper). The feed keeps removed
  and selector ids sealed; the central audit keeps its selector sealed and reads removed ids from the feed. The pepper is
  configuration, code (`ISubjectPepperSource`), or the central service's vault (wrapped by the vault key, held in
  `wh_central_vault_keys`, unwrapped once per lifetime). Conversion and pepper rotation are the backend migration; a key's
  wrap binds the subject id, not its stored form, so nothing is re-wrapped for it. The subject id stays plain in event
  scope: this compartmentalizes the key database, it does not hide subjects from the event store.

### S6. Key rotation
KEK rotation (re-wrap), DEK lazy versioning, eager re-encrypt for a compromised DEK via the erasure locator.

### S6 status (2026-12-15, #3089, PR #3111)
Complete; decisions:
- **KEK rotation is the S5 re-wrap, not a second mechanism.** A configured KEK change keeps the old one under
  `RetiredKeyEncryptionKeys` (read, never wrapped under) and runs `RewrapAsync` / `migrate-keys`; what S6 added is the
  status by KEK (`ByKeyEncryptionKey`, the report's `byKeyEncryptionKey`) and the retire guard: the key database's startup
  step and the central service's readiness unwrap one key under each non-current KEK and refuse to start
  (`SubjectKeyEncryptionKeyRetiredException`) when none configured can, so a KEK is never retired with keys under it.
- **A new Key Vault key version re-wraps the vault-held keys, not every data key.** The vault already wraps one in-process
  key per vault key (S5); the migration re-wraps that key (and the vault-held pepper) under the vault key's current version
  (`ICentralKeyVault.GetCurrentKeyVersionAsync`), and the report counts those still under an earlier version, so the
  earlier version can be disabled. A per-version in-process key, which would re-wrap every data key on each vault version,
  was not built: `IMessageBodyKeyWrapper.KeyId` is synchronous, so the key id a wrap records could not be pinned to the
  version that made it without a race that could label a key under a version the status then reports retired. Owner may
  revisit.
- **Versions live on the key's row** (`previous_versions`, `previous_wrapped`, `previous_kek_ids`, `previous_created_at`,
  `version_created_at` in `wh_subjects`, added by `EnsureSchemaAsync`): a destroy removes every version with the row, a
  re-wrap and a pseudonymization conversion move them with it, and the primary key and every `ON CONFLICT` stay as they
  were. A key keeps its id across versions; the envelope pins `ver`, and the field cipher already binds both.
- **`ISubjectKeyStore` gains three last members** (`GetKeyVersionsAsync` defaulting to the current version, which is every
  version a one-version provider holds; `RotateManyAsync` and `RetireVersionsAsync` refusing), the `SupportsCreatedBefore`
  precedent: a provider that forgets them refuses rotation rather than lose a version. `SubjectKeyStoreContractTests`
  holds every provider to them.
- **Cross-process freshness is a cache maximum age** (`KeyCache:MaxAge`, default 15 minutes), not a new signal: a hot key
  is fetched again once older, so a rotation reaches every process within it, and an eager re-encryption retires only once
  that long has passed since the rotation and a pass found nothing.
- **Stored events are re-encrypted in place.** Only the body's sealed bytes change (`wh_event_body.event_data`,
  compare-and-swap on the JSON read); the event's row, position and subjects are untouched and digests hash identities,
  so integrity is unaffected, the rule S3's in-place redaction follows. The documents are found by the erasure locator
  (event `subject_ids`, each protected read model's own `subject_ids`, those rows' snapshots); a sealed value describes
  itself, so no type is consulted.
- **Each service re-encrypts its own database; retirement is explicit** (`Retire`), so in a multi-service deployment it is
  asked of the last service only. Audit: `wh_subject_key_reencryptions` (migration 1310).

## Open questions (GitHub issues labeled `question` when they block a slice)

- Subject id pseudonymization in the key store: built in S5 (#3065) as an opt-in key database setting.
- Hashed indexes reveal equality between rows that share a value within a (class, purpose). Acceptable for the
  opted-in fields; documented.
