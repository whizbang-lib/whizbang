# Central service, minimal 1.0 version: the shared subject key store

Status: **complete** (2026-12-15). C1 #2983, C2 #3094 and C3 #3092 shipped; archived. The rest of #1474 stays post-1.0.
Prerequisite S0 of `plans/archive/subject-data-protection.md`.
Issues: #2852 (this work), #2850 (subject-scoped data protection), #1474 (the central service in general).

## Goal

One optional Whizbang service that every other service in a deployment calls to obtain, create and destroy
subject keys. It is the only component that talks to the key backend, so services hold no backend credentials,
and authorization, audit and erasure each have one place. Later, still optional, the same host carries central
operating mode, feature flags and configuration (#1474, owner 2026-12-05).

## Decisions already made (2026-12-05)

- Every service reaches keys through the central service. `ISubjectKeyStore` stays open for a non-Whizbang
  provider, but that is not the designed topology.
- The key backend is a seam inside the central service: a separate key database (DEKs wrapped by a KEK through
  `IMessageBodyKeyWrapper`) or a backend such as Azure Key Vault.
- Keys never live in a service's own database. A separate-database provider is also usable directly, without
  the central service, and refuses to start against the service's own database.
- Optional: a deployment without the central service (or the separate-database provider) does not use
  `[Protected]`; nothing else in Whizbang depends on it.

## What exists today (survey, develop 2026-12-05)

- **No standalone host, no service-to-service HTTP client, no gRPC, no service-to-service authentication, no
  Key Vault package.** All of it is new.
- **Hosting:** `AddWhizbang()` (`Core/ServiceCollectionExtensions.cs:64`), `AddWhizbangAspNet()` and opt-in
  endpoint mappers in `Whizbang.Hosting.AspNet` (`MapWhizbangOperatingState`, dead-letter, locks, startup
  status). Operator endpoints are unauthenticated by default; the application adds `.RequireAuthorization()`.
- **Credentials precedent:** `Whizbang.Storage.AzureBlob` uses whatever `Azure.Core.TokenCredential` is in DI
  (managed or workload identity).
- **Outbound HTTP:** `OperatingModeHttpMessageHandlerBuilderFilter` gates every `IHttpClientFactory` client by
  operating capability (#2714). The key client must be classified deliberately (see Operating mode).
- **Cross-service messaging:** only the operating-mode control topic on the broker
  (`OperatingModeControlTopic`, one subscription per service). `ISignalBus` (NOTIFY plus `wh_signals`) reaches
  only instances that share a database.
- **Presence:** every roster (`wh_service_instances`, roles, capabilities) is per database; nothing detects a
  central service.
- **Key wrapping:** `IMessageBodyKeyWrapper`, `LocalAesKeyWrapper`, `RotatingAesKeyWrapper`, configured by
  `AddWhizbangBodyCipherFromConfiguration`.

## Design

### Packages
- **`Whizbang.Central`** (server, a library): `AddWhizbangCentral(...)` and `MapWhizbangCentral()`. The
  deployment hosts it in its own ASP.NET app, like every Whizbang service; Whizbang ships a library, not an
  application. A sample host shows the dedicated shape.
- **Any service can BE the central service (owner, 2026-12-06).** `AddWhizbangCentral()` composes into an
  existing Whizbang service, which then takes on the central role and endpoints alongside its own work. Rules:
  - That service's own protected data goes through the key store **in process** (no HTTP call to itself); its
    `ISubjectKeyStore` resolves to the local implementation, and it follows the erasure log in process.
  - Keys still live in the separate key database or backend, never in that service's own database (the same
    refusal as the separate-database provider).
  - Exactly one service in a deployment holds the role; other services point their client at its address. A
    service that registers both `AddWhizbangCentral()` and a client pointing elsewhere fails at startup.
  - Its instances share the role (stateless over the key database), so scaling it scales the central service.
  - Tests cover both shapes: a dedicated host and an application service that also hosts the role.
- **`Whizbang.Central.Client`**: `AddWhizbangCentralClient(...)` registers the `ISubjectKeyStore` the
  data-protection pipeline uses, plus its cache, health check and erasure-feed follower.
- **`Whizbang.DataProtection.KeyDatabase`** (name open): the separate-database key backend. The central
  service uses it as its default backend; a deployment without the central service registers it directly as
  its `ISubjectKeyStore`. One implementation, two placements.

### Protocol
- HTTP/2 with JSON (source-generated, AOT-safe), minimal API endpoints under `/whizbang/central/keys`.
  Recommended over gRPC: nothing in Whizbang uses gRPC, and JSON keeps one serializer and AOT story.
- Every call is **batched**: `get-or-create` and `get` take a set of `(subject, class, purpose)` refs and
  return what exists, matching the drain-time prefetch. `describe` and `destroy` take a selector; `destroy`
  supports dry run and returns the removed set as its audit record; a fully open selector is refused.
- DEKs return to authorized callers over TLS, unwrapped (callers encrypt and decrypt locally; crypto as a
  remote call would put a round trip on every field). The cache, sliding expiry and in-use leases live in the
  client, as in the data-protection plan.

### Authentication and authorization (owner, 2026-12-06: Whizbang-issued service tokens)
- **The central service is the token issuer.** It signs short-lived access tokens (JWT, ES256, about 15
  minutes) naming the calling service, and publishes its public keys at a well-known endpoint so tokens can
  be verified without a call back. The signing key is wrapped by the backend's KEK like any other key and
  rotates with an overlap window (old keys stay published until their last token expires).
- **Enrollment:** each service gets a **service credential**: a key pair whose private half stays with the
  service (decided 2026-12-06) that an operator registers through a Whizbang CLI command and an
  operator endpoint. The client exchanges the credential for an access token at `/whizbang/central/token`
  by presenting a short-lived assertion signed with its private key, and refreshes before expiry. Only public
  keys are stored, and a credential can be revoked, which stops new tokens immediately; access tokens die within their lifetime.
- **Pluggable token source:** the client gets tokens through `ICentralTokenSource`. The default is the
  Whizbang credential exchange above. **Cloud identity tokens are accepted too** (decided 2026-12-06): the
  server is configured with trusted external issuers (for example Entra workload identity, used through a
  `TokenCredential` source on the client), and each external identity is mapped to an enrolled service and
  its grants. An external token for an identity with no mapping is refused.
- **Transport:** TLS required; mTLS works underneath without code from us.
- **Authorization per operation:** each service credential carries grants (`keys:read`, `keys:create`,
  `keys:destroy`, `keys:describe`), set at enrollment and carried in the token. Destroy is expected to be granted narrowly (the service
  that handles erasure requests), read and create broadly.
- **Safe default:** no grant, no access; a credential is enrolled with read and create unless destroy or
  describe is asked for explicitly, and the endpoints never run without a validated token. This differs on purpose from the operator endpoints,
  which are open by default: these endpoints hand out keys.
- **Audit:** every destroy, with caller identity and the removed set, in the central database; key access
  counted per caller identity (metrics, not a row per call).

### Erasure reaching every service
No cross-service signal channel exists, so the central service owns the record of erasures:
- **Erasure feed (source of truth):** each destroy appends to an ordered erasure log with a sequence number.
  Every key response carries the current sequence. A client that sees a sequence above its own pulls the
  feed from its cursor, evicts the named keys and starts its local cascade (rebuild-redact, purge, hashed
  index clearing). A service that was down catches up on its next call; nothing is lost when a notification
  is missed.
- **Push for speed (later slice):** an optional notification on the broker, like the operating-mode control
  topic, so idle services learn promptly. It only triggers the pull; the feed stays authoritative.
- Within a service, the instance that pulls the feed fans out to its own instances over the existing
  per-database signal bus (`SubjectErased`, durable).

### Unavailable is not erased
The client distinguishes an **erased** key (the central service answered: destroyed) from an **unavailable**
one (no answer). Only erased redacts.
- **Write** of a protected event while unavailable: the dispatch fails with a clear error. Never plaintext.
- **Read** while unavailable: cached keys keep working within their TTL and leases; beyond that, the drain of
  a stream that needs a missing key stops and retries (the stream is held, like any transient failure), and
  never writes a redacted projection.
- Startup: a service whose message types declare `[Protected]` fields does not become ready until a key store
  is registered and reachable (a startup stage; a test fails when a protected type exists with no key store).

### Operating mode (decided 2026-12-06)
Key fetches are needed to read and write protected data in every mode in which a service still processes
messages, so the key client is classified as infrastructure, not as an outbound call that the messaging hold
blocks (exempt from `OperatingModeHttpMessageHandlerBuilderFilter`, with a test that fails if it is gated).
Destroy follows the mode's rules for writes.

### Availability
The server is stateless over its database: run more than one instance behind a load balancer. The central
database's own backups hold wrapped DEKs only (the KEK lives in the backend), and a destroyed key is
physically deleted so it does not survive in later backups beyond their retention, which is documented.

### Presence
The client is configured with the central service's address; there is no discovery. Its health check reports
reachability and the erasure-feed lag. "Is the central service present" for later capabilities is answered by
whether the client is registered.

## Slices

- **C1.** Server and client packages (dedicated host and hosted inside an application service), the separate-database backend (with its own-database refusal), batched
  key API, service-token issuer (enrollment CLI and endpoint, token exchange, signing-key rotation, revocation,
  per-operation grants), destroy audit, erasure feed with sequence
  piggybacking and client catch-up, unavailable-versus-erased handling, startup readiness gate, sample host.
  Integration tests run two services and a central service against real Postgres, including a service that
  was down during an erasure.
### C1 status (2026-12-09, `feat/2852-central-service`)

Complete. The erasure feed came with #2980 (`SubjectErasure`, `GetErasureSequenceAsync`, `ReadErasuresAsync`, the
follower and the cascade); C1 serves it through the central service: `GET /whizbang/central/keys/erasures/sequence` and
`GET /whizbang/central/keys/erasures?after=&max=`, the client's two members over them, and the feed's head on every key
response, which the client hands to the service's follower (`SubjectErasureFollower.SequenceSeen`). Integration tests run
two services and a central service against real Postgres, including a service that was down during an erasure, in both
hosting shapes.

Decisions made while building C1:
- **The separate-database backend stays where it is** (`Whizbang.Data.Postgres.DataProtection.PostgresSubjectKeyStore`);
  no `Whizbang.DataProtection.KeyDatabase` package. One implementation, two placements, as planned.
- **The central tables live in the key database**, beside `wh_subjects` and in its schema (`wh_central_services`,
  `wh_central_credentials`, `wh_central_external_identities`, `wh_central_signing_keys`, `wh_central_assertions`,
  `wh_central_destroy_audit`), created on first use like the key store's tables. So a dedicated host needs no startup
  pipeline, and the hosted shape never puts them in the application's own database. No numbered migration.
- **Wire contracts, routes and the token format live in the client package**, internal and shared with the server
  (`InternalsVisibleTo`, as Core shares with the drivers): no third contracts package, and no public DTO surface.
- **JWTs are written by hand** over `Utf8JsonWriter`/`JsonDocument` with `System.Security.Cryptography` (ES256 for what
  Whizbang signs; RS256 or ES256 to verify an external issuer): no JWT library dependency, AOT-safe.
- **Cloud identity tokens are exchanged at the token endpoint**, not presented on key calls, so every key endpoint
  validates one kind of token (the central service's own, carrying the mapped service's grants).
- **Grants per operation:** get-or-create needs read and create (it returns existing keys); index keys need read.
- **A fully open selector is refused for a get by selector as well as a destroy**, at the server and before any call in
  the client: handing out every key over the network is never a warm-up.
- **Assertions are one-use:** their ids are recorded until they expire (`wh_central_assertions`), and an assertion may
  live at most five minutes.
- **Signing keys rotate lazily:** the first token signed after the rotation period creates the next key (an insert that
  is a no-op when another instance already did); retired keys stay published for a token's lifetime plus the skew.
- **The destroy audit is written before the destroy and completed after it**, so a destroy that fails part-way stays on
  record. Dry runs are not audited.
- **The enrollment endpoints are a separate mapper** (`MapWhizbangCentralEnrollment`) the application puts behind its
  own authorization; `MapWhizbangCentral` never maps them. The CLI calls them (`whizbang central keygen|enroll|revoke`),
  so the CLI takes no ASP.NET Core dependency.
- **Registering both the role and the client fails at registration**, whichever is first, unconditionally: a service
  cannot tell whether a configured address is itself.
- **Operating mode:** the client's HTTP client is marked with the new `AsWhizbangInfrastructure()`, which the egress
  filter skips; a real destroy checks `whizbang.commands.accept` and is answered 503 with the mode header (dry runs,
  reads and creates go on).
- **The feed needs `keys:read`.** Every service that reads protected data must follow the feed to drop and cascade what
  was erased, and the feed holds references, never key material, so it takes the grant those services already hold.
- **The head is piggybacked, the poll is the fallback.** Every key response carries the head; a head above any the
  follower knows wakes it at once (`SequenceSeen`, new in Core), the same head on every later answer wakes nothing. The
  head is one primary-key read per key request on the central service. A service that makes no key calls still follows
  the feed on its poll interval.
- **The destroy audit and the feed cannot disagree.** The central destroy goes through the key database's store with the
  audit record's id (`PostgresSubjectKeyStore.DestroyManyAsync(selector, requestedBy)`, recorded in the feed's new
  `requested_by` column) in the same statement that removes the keys and appends the erasure. Reading the audit joins each
  record to its erasure, so a record whose completion was lost still reads what it removed, when, and the sequence.
- **The directory takes its times from its clock** (`TimeProvider`), never the database server's, like the key store.
- **The health check is not a readiness check** (tags `whizbang`, `central`): a central outage must not take every
  service out of its load balancer while cached keys still work. Readiness at startup is the `CentralKeyStore` step,
  which gets a token.

- **C2.** Broker push for erasure notifications (#3066).
### C2 status (2026-12-12, `feat/3066-erasure-push`)

Built. After a destroy commits, the central service publishes `SubjectErasureNotice` (the feed's head and nothing else)
on `whizbang.subject-erasure`; every service with the client, and the central service's own instances, subscribe once
per service and call `SubjectErasureFollower.SequenceSeen`. Decisions made while building C2:
- **Its own topic, the control topic's rules.** Not a message on the operating-mode control topic: the notice and its
  topic live in Core (`SubjectErasureTopic`), published directly on the transport in one fixed broker session, one
  subscription per service. The transport guard exempts it from the messaging Hold exactly as it exempts the control
  topic (the payload's own type must be a notice; a foreign broker closes it), because a notice only wakes the follower,
  whose key calls are infrastructure every mode allows (the 2026-12-06 operating-mode decision). The notice is
  registered as control-plane, so it is never dead-lettered.
- **The JSON is written by hand** (`{"sequence":n}`): one number, no serializer context, no message registration.
- **Published after the commit, from the endpoint and from the service's own eraser.** The endpoint publishes after the
  destroy's audit is completed, only when keys were removed, with no request token. An erasure the service holding the
  role makes in process goes through `ISubjectEraser`, which now tells an optional `ISubjectErasureAnnouncer` (the
  central service registers its notifier as one). Nothing is hooked inside the key database code.
- **A failed publish is logged and counted, never thrown**: the destroy has committed, and the feed is the safety net.
- **The follower settles on the head the feed reports after each poll** (it used to only raise it): a notice naming a
  sequence the feed does not have (a replica behind, or a stray publisher) would otherwise have silenced every later
  real head up to that number.
- **Metrics on the `Whizbang.DataProtection` meter** (notices published, publish failures, notices received), beside the
  erasure series, so a dashboard reads the whole erasure path from one meter.
- **The service name** for the subscription is the registered `IServiceInstanceProvider`'s, or `unnamed`, as the
  operating-mode control topic does.

- **C3 (with data-protection S5).** Azure Key Vault backend.

### C3 status (2026-12-12, `feat/3065-key-vault-backend`, #3065)

Built: the backend seam (`ICentralKeyBackend`, the key database its one implementation), the vault seam companion
packages implement (`ICentralKeyVault`), `Whizbang.Central.AzureKeyVault`, and backend migration
(`MapWhizbangCentralKeyMigration`, `whizbang central migrate-keys`).

Decisions made while building C3:
- **Where the feed and audit live: the key database, for every backend.** The key catalog, the wrapped keys, the erasure
  feed and the destroy audit stay in the key database; a vault holds only the key encryption key. A destroy deletes the
  key's row, appends the erasure naming its audit record and advances the head in one statement, with no vault call, so
  the feed stays gap-free whatever the backend. Locked by
  `AzureKeyVaultCentralTests.TheVaultHoldsOnlyTheKeyEncryptionKey_ADestroyNeverReachesIt_AndTheFeedAndAuditStayInTheKeyDatabaseAsync`.
- **KEK in Key Vault, wrapped keys in the key database (not a Key Vault object per key).** Reasons: Key Vault has no
  batched get, so a per-key object puts one HTTPS call per key on the drain and caps bulk reads at the vault's throttle;
  a deleted Key Vault object stays recoverable through soft delete for 7 to 90 days and, with purge protection on,
  cannot be purged early, so an erased key would stay recoverable that long; a vault delete cannot share the feed's
  transaction; and Key Vault bills per operation.
- **Two-level wrap.** The vault (RSA-OAEP-256) wraps one AES-256 key per vault key, stored in `wh_central_vault_keys`
  (created on first use, like the other central tables); data keys and signing keys are wrapped under it in process
  with AES-GCM, bound to their row as before. An instance unwraps it once and keeps it for
  `Whizbang:Central:VaultKeyLifetime` (default one hour), the bound on how long a disabled vault key goes on being used.
  Trade-off recorded: that key is in the central service's memory for its lifetime, as every data key it serves is.
- **A destroyed key** is a deleted row; it survives in the key database's WAL and backups, wrapped, until they age out.
  Recovering it needs such a backup and unwrap rights on the KEK. Soft delete and purge protection apply to the KEK only
  (purge protection recommended: losing the KEK loses every key).
- **Choosing the backend:** `Whizbang:Central:KeyBackend` (`key-database` or a vault's name; unset, the registered vault).
  Every other configured backend stays readable, read after the chosen one: that is the cutover's dual read.
- **Migration re-wraps in place**, in primary-key order with a cursor, bounded batches (default 1000, at most 10000),
  each one update that skips a row destroyed or re-wrapped meanwhile. A wrap is its own progress, so a stopped migration
  resumes; a destroy removes the key's one row (gone from both backends, one erasure); a key created meanwhile is under
  the target already. Index keys and the central signing keys move too. A key no configured backend unwraps stops the
  batch (409), never skipped. Operator endpoints mapped apart (`MapWhizbangCentralKeyMigration`), behind the
  application's authorization like enrollment.
- **Registration:** `AddWhizbangCentralAzureKeyVault()` registers the vault in either order with `AddWhizbangCentral()`;
  the vault is reached with the host's `TokenCredential`, and a missing key id or credential fails at startup.
- **Tests:** a Key Vault emulator (Lowkey Vault) in a container in `Whizbang.Central.Integration.Tests`, which runs the
  key store contract over the Key Vault backend; an in-process vault for unit tests.
- **Pseudonymized subject ids (folded into #3065):** a key database setting, so it applies directly and behind the
  central service. Behind it with a vault and no configured pepper, the vault holds the pepper: 32 random bytes wrapped
  by the vault key in `wh_central_vault_keys` (id `vault-pepper:{vault}:{key}`), unwrapped once per instance and
  `VaultKeyLifetime` (the same `VaultHeldKey` as the key that wraps data keys). Chosen over a Key Vault secret (no
  secrets permission or package, the same revocation as the KEK) and over a pepper derived from the data-key wrapping key
  (a backend migration would then force a re-hash). The destroy audit keeps its selector's ids sealed and reads removed
  ids from the erasure its destroy appended; the migration converts audit records too. A configured pepper wins.

Data-protection S1 depends on C1.

## Questions for review

1. Decided 2026-12-06: HTTP/2 with JSON.
2. Decided 2026-12-06: Whizbang-issued service tokens; credentials are **key pairs** (the service holds the
   private key and proves possession with a signed assertion; only the public key is enrolled, so nothing
   secret crosses the wire or sits in the central database); **cloud identity tokens are accepted too**
   (a configured external issuer, for example workload identity through `TokenCredential`, mapped to an
   enrolled service and its grants).
3. Decided 2026-12-06: library plus a sample host; no container image in 1.0.
4. Decided 2026-12-06: key access is infrastructure, allowed whenever the service still processes anything;
   destroy follows the mode's rules for writes.
