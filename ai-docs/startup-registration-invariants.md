# Startup and Registration Invariants

Six invariants that startup and DI registration must hold, each learned from a shipped defect
(issues #619, #620, #621, #630, #636 and the redacted-credential failure reported in the #619
thread). Read this before touching `AddWhizbangWorkers`, `DbContextInitializationRegistry`,
`PostgresDriverExtensions`, `EventSubscriptionDiscovery`, or notification connection resolution.

The common shape of all six: **the framework silently did less than the consumer asked for, and the
only visible symptom was far from the cause.** Every fix below turns a silence into either a refusal
with a reason or a log line that names the consequence.

---

## 1. `AddWhizbangWorkers` is idempotent by a marker, not by discipline

`AddWhizbang()` calls `AddWhizbangWorkers()`; the framework's own error messages tell consumers to
call it too. A second call is therefore the common case. Most registrations inside are `TryAdd`, but
the additive ones (`IStartupStep`, `IStartupStepObserver`, every hosted worker) doubled on a second
call: six startup steps, and `StartupStepOrderResolver` refused the duplicate names inside a
`BackgroundService`, where `StopHost` took the host down.

- A private marker instance is registered on the first call; a later call returns immediately.
- The six enumerable registrations also use `TryAddEnumerable` with implementation-typed descriptors,
  so a repeat of the *same* step is a no-op while two *different* steps sharing a name still reach the
  resolver's refusal (that is what the check is for).
- Test: `WorkerPipelineIdempotencyTests`. Note the hosted-service count really did double
  (measured 33 to 66); the marker is what fixes that, not the descriptor change.

## 2. Schema initialization is guarded per host, never per process

`DbContextInitializationRegistry` keys its "already initialized" guard on the `IServiceProvider` it is
given, in a `ConditionalWeakTable`. `EnsureWhizbangInitializedAsync` passes the host's **root**
provider (the registered callbacks create their own scopes), so the explicit call and the hosted
`WhizbangDatabaseInitializerService` share one key per host, and two hosts in one process each
initialize their own database.

The previous guard was a process-wide `static int`. Every host after the first was told "already
initialized" and started against an empty database; the first thing to hit it was the duty elector's
`record_capability`, surfaced as a Kestrel bind cancellation. Any test suite with a host per test
reproduced it on every test after the first. Tests: `DbContextInitializationRegistryTests`,
`WhizbangHostExtensionsTests`.

The `_initializers` list is still process-static (generated module initializers register one entry
per DbContext type); a host that does not register a given DbContext skips it inside the callback.

## 3. The library version is a build-time constant the driver always registers

`ILibraryVersionProvider` used to be registered only inside the generated turnkey callback, which
`DbContextRegistrationRegistry.InvokeRegistration` skips when the consumer already registered the
DbContext (a supported shape). No provider meant `ComputeVerdict(null, …)` read "unreadable", stood
down, and the host hung forever at `Host.StartAsync` with a narration many hosts silence.

- `Whizbang.Data.EFCore.Postgres.csproj` has an MSBuild target (`WhizbangGenerateLibraryVersionInfo`)
  that writes `LibraryVersionInfo.g.cs` with `public const string Value = "$(Version)"` before
  compile. No reflection. CI passes `-p:Version`, which is the same value the generator strips its own
  informational version to, so the ledger and the constant agree.
- `PostgresDriverExtensions` does `TryAddSingleton<ILibraryVersionProvider>` from it right after
  `InvokeRegistration`, so the generated registration (same value) or an explicit consumer
  registration wins.
- `ComputeVerdict(null, …)` now names the missing registration; unparseable is a separate message.
- Tests: `LibraryVersionRegistrationTests`, `StartupAssessorTests`.

## 4. Every coordinator query is schema-qualified from the model

`wh_service_config` is created as `__SCHEMA__.wh_service_config`. `GetLocalServiceIdAsync` was the one
query in `EFCoreWorkCoordinator` that named its table bare, so it resolved through `search_path`:
`42P01` once a minute from the integrity checkpoint worker on a non-public schema, and, worse, a
swallowed failure at publish time that stamped every envelope with an empty `SourceServiceId`. In a
database where `public` also has the table (the test database does), the bare query does not fail; it
reads the wrong row.

Rule: `GetSchemaWithFallback(model.FindEntityType(typeof(OutboxRecord))?.GetSchema(), DEFAULT_SCHEMA,
_logger)` + `BuildSchemaQualifiedName(schema, table)`, like every neighbor. Companion rule from
`OutboxDrainWorker`: a best-effort fallback that swallows an exception must log **what failed and what
is now untrue** (Warning, EventId 49: "every envelope this instance publishes will carry an empty
SourceServiceId, so downstream consumers will attribute those messages to themselves"). Tests:
`EFCoreWorkCoordinatorServiceIdTests` (integration, schema-scoped DbContext),
`OutboxDrainWorkerTests`.

## 5. An owned-and-subscribed namespace is refused, not discarded

`EventSubscriptionDiscovery` removes owned namespaces from the subscription set on purpose (a service
does not subscribe to what it publishes). A manual `SubscribeTo` on an owned namespace was therefore
silently dropped: no subscription, and Service Bus discards messages on a topic with no subscriptions.

- `OwnedNamespaceMatcher` holds the one hierarchical rule (exact, or child with a `.` boundary,
  case-insensitive, trailing dot tolerated). Discovery and the guard both call it.
- `RoutingOptions.ThrowIfSubscribedNamespaceIsOwned()` throws `InvalidOperationException` naming every
  offending namespace, the owned domain that claims it, and both remedies (drop the `SubscribeTo`, or
  `AbsorbNamespaces` to force the binding). Called from the `WithRouting` options factory at first
  resolution (the `ThrowIfRetirementIncomplete` seam) and from `DiscoverEventNamespaces` as defense in
  depth for hand-built options.
- Only **manual** subscriptions are checked; auto-discovered overlaps keep the silent exclusion,
  because that is the design and nothing the consumer wrote is being ignored.
- Three discovery tests that used a manual overlap to prove the exclusion were re-arranged onto
  auto-discovered namespaces with their names kept, because the docs cite those names.
- The other three private `_isOwnedNamespace` copies (`Dispatcher`, `ReceptorInvoker`,
  `TransportConsumerWorker`) were left alone: behavior-preserving to fold, but hot paths with no
  failing test to drive it. Candidate follow-up.

## 6. Notification credentials: borrow the data source when the string is redacted

Under `UseNpgsql(NpgsqlDataSource)` Npgsql redacts the password from every `ConnectionString` surface.
Auto-discovery of `INotificationDataSource` walked `IConfiguration:ConnectionStrings` for a
credential-bearing entry and stopped; a consumer with its data source in code and no
`ConnectionStrings` section got `DataSource = null`, every worker fell to the redacted string, and the
duty elector failed SASL inside the startup pipeline.

Precedence in `AddWhizbangPostgresNotifications` auto-discovery, first hit wins:

1. Explicit `Whizbang:Database` (`DirectConnectionString`, `ConnectionStringKey`) — dedicated pool.
2. The connection string a driver was registered with in code (the Dapper driver's
   `DriverConnectionStringFallback`, #3399) — dedicated pool. The driver named its database, so a lane never
   guesses another one from configuration. An EF Core context's string is not asked: it may be redacted.
3. First credential-bearing `ConnectionStrings:*` entry — dedicated pool.
4. `INotificationDataSourceFallback.GetDataSource()` — the DbContext's own data source, surfaced by
   the EF Core driver (`DbContextNotificationConnectionStringFallback` reads
   `NpgsqlOptionsExtension.DataSource`, EF1001 suppressed as the existing translator does). Borrowed.
5. A DI-registered `NpgsqlDataSource`. Borrowed.
6. Nothing: `DataSource = null`, string path, existing operator diagnostic.

Borrowed means `ownsDataSource: false` (never disposed by the notification stack) and used as-is: no
dedicated pool sizing, application-name stamping, keepalive tuning, or `search_path` application.
Logged once at Information. Multi-schema consumers that rely on a `search_path` should configure a
dedicated source. Tests: `NotificationDataSourceAutoDiscoveryTests`,
`DbContextNotificationConnectionStringFallbackTests`, `DutyElectionByoDataSourceE2ETests` (real
container, SCRAM-SHA-256), `DapperTemporalEngineRegistrationTests` (the driver's string, step 2).

Both drivers call `AddWhizbangPostgresNotifications` (#3399). The Dapper driver calls it last in each full
`AddWhizbangPostgres` overload, after what it registers over its own connection string, so those stay. A driver that
stops calling it fails `DriverCoordinationParityTests.EveryPieceOfThePostgresNotifications_IsRegisteredByTheDapperDriverAsync`,
which reads the pieces from the registration itself; `DapperHostedScheduleOccurrenceTests` fires a schedule on a
driver-only Dapper host.

## 7. A gate transition wakes the claim loop from either wait

`ClaimWorker` has two waits: a **spacing nap** (a delay after a repeat claim or an empty poll
with the gate healthy) and the **semaphore wait**. `RequestImmediatePoll` (completion feedback
from the flush workers) only releases the semaphore, deliberately, so a burst of completions
cannot turn the nap into a tight loop; `SignalNewWork` (new rows) also cancels the nap. The
NOTIFY gate's availability transition used to call `RequestImmediatePoll`, so an outage edge that
landed during a nap waited the nap out, and the "immediate catch-up poll" the handler's own comment
promised depended on which wait the worker happened to be in.

- `_wakeNow()` releases the semaphore and cancels the nap; `SignalNewWork` and
  `_onGateAvailabilityChanged` use it. `RequestImmediatePoll` is unchanged.
- Tests that prove "prompt" behavior must not race a cadence: `ClaimWorkerGateCadenceTests.
  GateFlipsToAvailable_TriggersImmediatePollAsync` uses an hour-long interval so the only way a poll
  can arrive inside the safety-net wait is the transition waking the loop. Likewise, a test that
  proves a worker does nothing before its start point waits on the wrapper's own signal
  (`GatedHostedService.Started`, the stage gate it was handed) instead of sleeping and hoping.
- Both tests failed exactly once each under the coverage-instrumented parallel suite before this
  change and never in isolation; that pattern (timing budget, passes alone) is the signature to look
  for. `ClaimWorkerReemissionBackoffTests` pins that completion feedback still cannot reach the nap.

## 8. Both drivers initialize the schema at host start, through one initializer

Registration never touches the database, on either driver. `AddWhizbangSchemaInitialization()` registers
`WhizbangDatabaseInitializerService` once (as itself, with `IHostedService` forwarding to it), and each driver adds an
`ISchemaInitializationRunner`: EF Core's delegates to `DbContextInitializationRegistry`, Dapper's waits for the
database (`PostgresOptions` retry), runs `PostgresSchemaInitializer` and probes. The service runs every runner in
registration order, then opens `ISchemaReadyGate`; with no runner (Dapper, `initializeSchema: false`) it opens at once.

- Before: the Dapper driver connected and migrated inside `AddWhizbangPostgres`, before the container existed. Its
  managed-object cleanup had no instance id, settings or logger, so a multi-instance fleet held every drop (#1253);
  nothing opened the gate, so a Dapper-only host's workers waited forever; and it took no lock.
- The Dapper pass runs under `SchemaInitializationLock`: the EF Core key (`SchemaInitializationLockKey`), held
  transaction-scoped on a connection of its own while each migration file runs in its own transaction. A held lock
  is reported to `ISchemaInitializationObserver` before the wait; the EF Core template reports it too
  (`SchemaInitializationObservers.LockContendedAsync`).
- Both drivers register the instance at start (`MigratorDutyStaging.ElectAsync` registers before it checks for an
  elector) and read `Whizbang:Schema:Reconcile` before touching the database.
- The transaction boundary still differs (one DDL transaction on EF Core, one per file on Dapper): the two
  migration engines are not yet one. `plans/dapper-efcore-startup-parity.md` lists what remains.
- Tests: `StartupParity/StartupParityTests` in the EF Core test project runs every scenario against both drivers;
  `DapperSchemaStartupTests`, `DapperManagedObjectsStartupTests`, `SchemaInitializationRunnersTests`.

---

## Verifying a change here

- Core: `cd tests/Whizbang.Core.Tests && dotnet run --no-build -- --treenode-filter "/*/*/<Class>/*"`.
- EF Core (Docker required): same in `tests/Whizbang.Data.EFCore.Postgres.Tests`.
- The plan with the RED/GREEN record: `plans/archive/startup-hardening-619-620-621-630-636.md`.
- Docs pages: `fundamentals/dispatcher/routing#owned-and-subscribed`,
  `data/turnkey-initialization#idempotency`, `operations/startup/rolling-upgrades#assess`,
  `data/drivers#bring-your-own-dbcontext`, `messaging/work-coordinator#local-service-identity`,
  `operations/deployment/troubleshooting#workers-not-wired`, `data/turnkey-initialization#both-drivers`.

---

## The startup stage record (#1636)

`IStartupStageReporter` is the one owner of the stage an instance is in. Four rules keep the row, the log and the
health surface telling the same story; each one is pinned by `StartupStageReporterTests` and, end to end, by
`StartupStageHostTests`.

- **Forward only.** Entering an earlier stage is ignored, because a second schema initialization in the same process
  (a second DbContext, or a consumer calling `EnsureWhizbangDatabaseInitializedAsync` again after start) and a retry
  pass back through stages the instance has left. The current stage with a new message is progress: same prefix,
  same entry time. A skip only applies to a stage the instance has not reached.
- **Held until the row exists.** Nothing is written before the first `InstanceRegisteredAsync`, which the migrator
  election's registration and every accepted heartbeat call. On a fresh database the stage columns arrive with
  migration 231 during Migrate, so Preflight, Elect and Migrate are in the log only and the row's first stage is
  Converge; on a restart the row records Elect from the moment the election registers it.
- **A failed write is held, never thrown.** A stage the row does not show yet is the safe direction (only 60 and 70
  are eligible for work), and the next accepted heartbeat writes it, so a lost write cannot strand an instance
  outside the fleet.
- **The stage and the phase both decide eligibility.** `wh_instance_is_eligible_for_work` requires a recorded stage
  of 60 or 70 and a recorded phase of AcceptingCommands or Running. A pause or a stand-by is a lifecycle phase, not a
  stage, so dropping the phase test would make a paused instance eligible again. `lifecycle_phase` is still written
  by its own writers; the stage write sets it from the stage too. At Draining the heartbeat can write `Running` back
  over `Stopping` until it stops, because the host's stop does not advance the lifecycle; the stage alone already
  keeps the instance out.


## Workers start where their registration says (#1636)

A worker never decides for itself when to start. It is registered with its start point and the host
starts it there; the worker holds no wait on `ISchemaReadyGate`.

- `AddWhizbangWorker<T>(stage)` hosts the worker in `StartupStageGatedService<T>`, started once the
  instance reaches the stage (Accept commands unless another is named). `AddWhizbangWorkerAtSchemaReady<T>()`
  hosts it in `SchemaReadyGatedService<T>`, started when the gate opens at the end of Coordinate. Both derive
  from `GatedHostedService`, whose `Service`, `StartPoint` and `Started` are what audits and tests read.
- The data plane and the transport consumer start at Accept commands, after the reporter has written the
  row (the gate's observer is told after the write), so none claims or receives before the row says the
  instance is eligible. The heartbeat, the lifecycle monitor, the standby watcher, the statistics collectors,
  the registry reconcilers and the shutdown deregistration start at schema ready.
- Without a stage gate (a host composed without the worker pipeline), a stage after Coordinate falls back to
  the schema-ready gate; Coordinate and earlier start with the host, as they did before they were wrapped.
- A worker whose startup others wait on implements `IStartAbandonedObserver` and settles that signal when
  the host stops before its start point (subscriptions ready, the perspective startup scan).
- The five flush workers' `BatchFlusher` is constructed unstarted and started by the worker's `StartAsync` (not
  `ExecuteAsync`, which the host runs on the thread pool and a prompt stop can preempt), so a flush cannot run
  before the worker's start point.
- Two tests keep it that way: `StartupHostedServiceAuditTests` (every hosted service of a turnkey host has a
  start point or a stated reason it needs none) and `WorkerStartGateSourceGuardTests` (no hosted service in
  `src` names `ISchemaReadyGate`, except the listed startup machinery; no sample hosts a worker with plain
  `AddHostedService`; no worker the framework stages is plain-hosted anywhere in `src` or `samples`).
- `AddHostedService<T>()` activates its own instance, so plain-hosting a worker the framework already stages (the
  perspective worker via `AddWhizbang()`, the consumer via `AddTransportConsumer()`) runs a second, unstaged copy
  that starts before migration. Drop the line; a host that builds the worker itself (a hand-named consumer, a test
  fixture's factory) uses `AddWhizbangWorker(stage, factory)`. The runtime audit sees only its own composition, so the
  samples are held by the source scan.
- `GetServices<IHostedService>().OfType<TWorker>()` finds nothing for a staged worker: the hosted service is the wrapper.
  Tests and fixtures use `Whizbang.Testing.Workers.HostedWorkers.GetHostedWorker<T>()` / `GetHostedWorkers()`; the source
  guard fails a by-type lookup of a staged worker among the wrappers, and any hosted-service enumeration in a sample. A
  registration test that filters to `GatedHostedService` to assert a worker is staged is reading the wrapper on purpose.
- The data plane's gate opens only once the row records Accept commands (the reporter tells observers `recorded`). A
  failed write is held, and the next accepted heartbeat's registration signal writes it and tells them again; a host
  whose coordinator keeps no instance rows (`RecordsInstanceTransitions` false, or no coordinator) reports every stage
  as recorded, so it starts at once.
- The database refuses such a caller as well (300): `claim_work`, `wh_claim_multi_stream_work` and the coalesce fetch
  give nothing to a caller whose own row may not claim (`wh_instance_may_claim`: eligible, or draining). A draining
  caller still claims its share (under a published assignment its partitions would otherwise sit unclaimed until the
  assigner republishes); an older build that records no phase, and a caller with no row, are served as before.
  `WorkEligibilitySqlTests.Rank_ACallerThatIsNotYetEligible_StillCountsItselfAsync` keeps 229's name, because 229 links
  to it and a shipped migration is never edited, and asserts the reversed rule.


## Assess is the first stage, and its one verdict binds startup (#1992)

`StartupAssessmentSource` reads the version record once per host; the `Assess` step, the schema initializer and each
driver's schema pass all read that one verdict (`StartupVerdictBinding.ReadAsync` in a pass). Nothing else reads the
version record at startup; the standby watcher re-reads the driver's assessor at run time on purpose.

- **First.** `WhizbangDatabaseInitializerService` asks for the verdict before any runner; a runner never starts before
  it exists (`SchemaInitializationRunnersTests.AnyOtherVerdict_RunsTheRunnersAfterTheVerdict_ThenOpensTheGateAsync`).
  The EF Core pass reads it too, so a direct `EnsureWhizbangDatabaseInitializedAsync` / `EnsureWhizbangInitializedAsync`
  on a stood-down host throws `SchemaStandDownException` and applies nothing.
- **Brand-new vs unreadable.** The assessment probes the catalog first: no `wh_schema_migrations` is a brand-new
  database (Migrate; the bootstrap that follows is safe because nothing newer can exist), no `wh_schema_versions`
  records no version (Migrate). A ledger that exists and cannot be read throws: a transient failure
  (`TransientDatabaseFailure`) is retried within Preflight, anything else is `StartupAssessmentException` and fails the
  attempt, never a blind migration. A failure is never latched.
- **Owner column.** The EF Core ledger has `owner`; the Dapper ledger does not and is read whole. The old code took a
  missing `owner` for "being created" and answered Migrate, which on Dapper would have migrated a newer schema.
- **StandDown.** No runner, no bootstrap, no election, no pass, no reconcile; the schema-ready gate stays closed (data
  plane held, readiness 503, process alive). `StartupStandDown` records Preflight + `StandingBy` with the reason through
  the stage reporter and keeps the row alive with `IWorkCoordinator.RecordHeartbeatAsync` on the heartbeat interval
  (the heartbeat worker starts at schema ready, which never comes). The bootstrap closure is keyed by hash only, so an
  older closure would otherwise be re-applied over newer definitions.
- **Current.** Nothing newer recorded and every registered DbContext's `IsWhizbangSchemaCurrentAsync` (fast-path
  hashes, duplicate overloads, stale definitions, missing declared objects, and `StoredFormSettlement`) answers true;
  Dapper: every migration at its hash *and this binary's version*, perspective and application-object hashes, declared
  keys settled, managed objects present. Current skips bootstrap, election, stored-form rewrite and pass: no schema
  lock. Converge and Coordinate run. A check that cannot answer is Serve, never Current.
- **The stored-form rewrite took the schema lock on a current schema.** `CanonicalTemporalRewritePhase.ApplyAsync`
  filters nothing: any model with a temporal path, stored-form migration or enum column opens a transaction and takes
  `pg_try_advisory_xact_lock` on the schema key every start, and only then do the DO blocks see "settled". That is why
  Current needs the settlement check and not only the hashes.
- Tests: `StartupParityTests` (both drivers: current restart under a held schema lock, stand-down applies nothing,
  turnkey call refused), `StartupAssessorTests`, `DapperStartupAssessorTests`, `StartupAssessmentSourceTests`,
  `StartupStandDownTests`, `StartupVerdictBindingTests`.
