# Central service, minimal 1.0 version: the shared subject key store

Status: **draft for owner review** (2026-12-05). Prerequisite S0 of `plans/subject-data-protection.md`.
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
  application. A sample host (and later, optionally, a container image) shows the shape.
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

### Authentication and authorization
- **Caller identity:** bearer tokens. The client acquires them through a pluggable token source, default the
  registered `TokenCredential` (managed or workload identity), following the Azure Blob precedent. The server
  validates with the host's ASP.NET authentication; Whizbang adds no identity provider of its own. mTLS works
  underneath without code from us.
- **Authorization per operation:** named policies (`Whizbang.Central.Keys.Read`, `.Create`, `.Destroy`,
  `.Describe`) that the host maps to its identities. Destroy is expected to be granted narrowly (the service
  that handles erasure requests), read and create broadly.
- **Safe default:** `MapWhizbangCentral()` refuses to map when no authorization policy is configured for an
  operation (an error at startup, not an open endpoint). This differs on purpose from the operator endpoints,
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

### Operating mode
Key fetches are needed to read and write protected data in every mode in which a service still processes
messages, so the key client is classified as infrastructure, not as an outbound call that the messaging hold
blocks. Destroy follows the mode's rules for writes. To confirm in review.

### Availability
The server is stateless over its database: run more than one instance behind a load balancer. The central
database's own backups hold wrapped DEKs only (the KEK lives in the backend), and a destroyed key is
physically deleted so it does not survive in later backups beyond their retention, which is documented.

### Presence
The client is configured with the central service's address; there is no discovery. Its health check reports
reachability and the erasure-feed lag. "Is the central service present" for later capabilities is answered by
whether the client is registered.

## Slices

- **C1.** Server and client packages, the separate-database backend (with its own-database refusal), batched
  key API, authorization policies with the refuse-to-map default, destroy audit, erasure feed with sequence
  piggybacking and client catch-up, unavailable-versus-erased handling, startup readiness gate, sample host.
  Integration tests run two services and a central service against real Postgres, including a service that
  was down during an erasure.
- **C2.** Broker push for erasure notifications.
- **C3 (with data-protection S5).** Azure Key Vault backend.

Data-protection S1 depends on C1.

## Questions for review

1. HTTP/JSON rather than gRPC (recommended above).
2. Bearer tokens through `TokenCredential` by default, with named policies the host maps (recommended), versus
   shipping our own service-to-service token scheme.
3. Library only for 1.0, the deployment hosts it (recommended), versus also shipping a container image.
4. Operating mode: key access treated as infrastructure (always allowed while the service runs).
