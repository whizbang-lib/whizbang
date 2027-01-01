// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pgvector;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Health;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.RunControl;
using Whizbang.Core.Startup;
using Whizbang.Data.EFCore.Postgres.Dispatch;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.Observability;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Extension property for selecting Postgres as the EF Core driver for Whizbang perspectives.
/// Uses C# 14 extension blocks to add .Postgres property to IDriverOptions.
/// Only visible when Whizbang.Data.EFCore.Postgres package is referenced.
/// </summary>
public static class PostgresDriverExtensions {
  /// <summary>
  /// Extension block for IDriverOptions.
  /// Adds .Postgres property for selecting PostgreSQL as the database driver.
  /// </summary>
  extension(IDriverOptions options) {
    /// <summary>
    /// Configures PostgreSQL as the database driver for EF Core perspectives.
    /// Registers IPerspectiveStore&lt;T&gt;, ILensQuery&lt;T&gt;, IInbox, IOutbox, and IEventStore
    /// for all discovered perspective models via source-generated AOT-compatible code.
    /// Uses PostgresUpsertStrategy for native PostgreSQL ON CONFLICT support.
    /// </summary>
    /// <returns>A WhizbangPerspectiveBuilder for further configuration.</returns>
    /// <exception cref="InvalidOperationException">Thrown if Postgres driver is used with non-EF Core storage.</exception>
    /// <example>
    /// <code>
    /// services
    ///     .AddWhizbangPerspectives()
    ///     .WithEFCore&lt;MyDbContext&gt;()
    ///     .WithDriver.Postgres;
    /// </code>
    /// </example>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresDriverExtensionsTests.cs:Postgres_WithValidEFCoreSelector_ReturnsWhizbangPerspectiveBuilderAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresDriverExtensionsTests.cs:Postgres_ReturnedBuilder_HasSameServicesAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresDriverExtensionsTests.cs:Postgres_WithNonEFCoreDriverOptions_ThrowsInvalidOperationExceptionAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresDriverExtensionsTests.cs:Postgres_RegistersIClaimedEmissionStore_ScopedAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresDriverExtensionsTests.cs:Postgres_DoesNotOverrideExistingClaimedEmissionStore_Async</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LibraryVersionRegistrationTests.cs:Postgres_WhenTheConsumerRegisteredItsOwnDbContext_StillRegistersTheLibraryVersionAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DutyElectionByoDataSourceE2ETests.cs:Elector_UnderUseNpgsqlDataSource_WithNoNotificationConfiguration_AcquiresTheDutyAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresDriverRegistrationTests.cs:Postgres_CarriesMaxInFlightCommandsIntoTheWorkCoordinatorGateAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresGatePrecedenceTests.cs:ASectionValue_WinsOverMaxInFlightCommandsAsync</tests>
    /// <docs>data/drivers#bring-your-own-dbcontext</docs>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2325:Methods and properties that don't access instance data should be static", Justification = "C# 14 extension property - cannot be static. SonarCloud doesn't recognize extension member syntax.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Startup logging doesn't need high performance optimization")]
    public WhizbangPerspectiveBuilder Postgres {
      get {
        if (options is not EFCoreDriverSelector selector) {
          throw new InvalidOperationException(
              "Postgres driver can only be used with EF Core storage. " +
              "Call .WithEFCore<TDbContext>() before .WithDriver.Postgres");
        }

        // TURNKEY: Register DbContext and NpgsqlDataSource via generated callback
        // This is registered by source-generated module initializer in consumer assembly
        // Handles connection string resolution, JSON config, EnableDynamicJson(), and UseVector() if needed
        // The connection string name can be overridden via WithEFCore<T>("connection-string-name")
        DbContextRegistrationRegistry.InvokeRegistration(selector.Services, selector.DbContextType, selector.ConnectionStringName);

        // TURNKEY: the library version as a value, whoever owns the DbContext (issue #619). The
        // generated callback above registers it too, but that callback is skipped when the consumer
        // already registered the DbContext — a supported shape that then had no version at all, and
        // an assessor with no version stands down, which is a host that never reports ready.
        // TryAdd: the generated registration (same value) or an explicit consumer registration wins.
        selector.Services.TryAddSingleton<Whizbang.Core.Observability.ILibraryVersionProvider>(
            new Whizbang.Core.Observability.LibraryVersionProvider(LibraryVersionInfo.Value));

        // TURNKEY (#2076): the context's open transaction, read by the application signal channel resolved in the same
        // scope, so a signal published inside it is delivered on commit and never on rollback.
        EFCoreAppSignalTransactionSource.Register(selector.Services, selector.DbContextType);

        // Invoke model registration callback (infrastructure + perspectives)
        // This is registered by source-generated module initializer in consumer assembly
        // The generated code contains AOT-safe registration using concrete types
        ModelRegistrationRegistry.InvokeRegistration(
            selector.Services,
            selector.DbContextType,
            new PostgresUpsertStrategy()
        );

        // TURNKEY (#2620): a host that declares a perspective fan-out gets the collective dispatcher that applies it, with
        // each fan-out model's executor made for it, so a declared fan-out has nothing more to register.
        if (selector.Services.DeclaresPerspectiveFanOuts()) {
          selector.Services.AddCollectiveEventsEFCore(selector.DbContextType);
        }

        // TURNKEY: Wrap IEventStore with sync tracking decorator
        // This enables perspective synchronization by tracking emitted events
        // before they reach the database (cross-scope sync support)
        selector.Services.DecorateEventStoreWithSyncTracking();

        // TURNKEY: Register IPerspectiveCheckpointCompleter so PerspectiveRebuilder can
        // persist cursor checkpoints after rebuild. Without this, rebuild would still update
        // projection tables but wh_perspective_cursors would stay at whatever live processing
        // last wrote. Resolves the consumer's DbContext via the captured DbContextType.
        var dbContextType = selector.DbContextType;
        selector.Services.TryAddScoped<IPerspectiveCheckpointCompleter>(sp =>
            new EFCorePostgresPerspectiveCheckpointCompleter(
                (Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(dbContextType),
                sp.GetService<ILogger<EFCorePostgresPerspectiveCheckpointCompleter>>()));

        // TURNKEY: Register IPerspectiveRebuildHolds (#2788), so a rebuild in place of a perspective that never shows a
        // stale order holds the streams it rewrites. Over the core's null default, which refuses such a rebuild.
        selector.Services.TryAddScopedOverNullDefault<IPerspectiveRebuildHolds>(sp =>
            new EFCorePerspectiveRebuildHolds((Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(dbContextType)));

        // TURNKEY: Register IPerspectiveWriteSink, the write seam of set-based perspective writes (#2246): a batch's
        // prepared rows are written with one statement per table and shape over the consumer's DbContext. TryAdd,
        // so a service's own sink still wins.
        selector.Services.TryAddScoped<IPerspectiveWriteSink>(sp =>
            new EFCorePostgresPerspectiveWriteSink(
                (Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(dbContextType),
                sp.GetService<TimeProvider>()));
        // One sink per DbContext as well, under the context's type: each store keys the rows it prepares to its own
        // context (PendingPerspectiveWrite.SinkKey), so a service with several contexts writes every perspective through
        // its own. A second context registered through this driver gets its own keyed sink.
        selector.Services.TryAddKeyedScoped<IPerspectiveWriteSink>(dbContextType, (sp, _) =>
            new EFCorePostgresPerspectiveWriteSink(
                (Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(dbContextType),
                sp.GetService<TimeProvider>()));

        // TURNKEY: Register IPerspectiveStateSource, the read seam of set-based perspective writes (#2246): a batch's
        // rows are read with one statement per perspective table, no row is read for a stream known to be new, and the
        // purge-marker and history probes of missing rows are asked once per perspective. TryAdd, so a service's own
        // state source still wins. The container takes the logging constructor when logging is registered, and the
        // parameterless one when it is not.
        selector.Services.TryAddSingleton<IPerspectiveStateSource, BatchedPerspectiveStateSource>();

        // TURNKEY: Register IPerspectiveRowDigest so a rebuild of named streams can record what those rows
        // looked like before and after it ran. Without this the rebuild still happens and still reports its
        // outcome; the Completed event simply carries no digests, which reads as "not known" rather than as
        // "nothing changed".
        selector.Services.TryAddScoped<Whizbang.Core.Perspectives.IPerspectiveRowDigest>(sp =>
            new Perspectives.EFCorePostgresPerspectiveRowDigest(
                (Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(dbContextType),
                sp.GetRequiredService<Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry>(),
                sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>()));

        // TURNKEY: the apply-stack query surface — on-demand path-signature aggregation over
        // event-store pointers. The serving surfaces (minimal API / FastEndpoints / HotChocolate)
        // are opt-in; registering the query merely makes them answerable when a host mounts one.
        selector.Services.TryAddSingleton<Whizbang.Core.Lineage.IApplyStackQuery>(sp =>
            new EFCorePostgresApplyStackQuery(
                sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                dbContextType));

        // TURNKEY: the startup status surface's fleet section reads wh_service_instances through
        // this source. The surface itself is opt-in; registering the source merely makes the
        // fleet section answerable when a host mounts it.
        selector.Services.TryAddSingleton(sp =>
            new EFCorePostgresStartupFleetStatusSource(
                sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                dbContextType));
        selector.Services.TryAddSingleton<Whizbang.Core.Startup.IStartupFleetStatusSource>(sp =>
            sp.GetRequiredService<EFCorePostgresStartupFleetStatusSource>());
        // #2595: each instance's assignment as one fact, read by the same shared reader as the Dapper driver's.
        selector.Services.TryAddSingleton<Whizbang.Core.Startup.IInstanceAssignmentReader>(sp =>
            sp.GetRequiredService<EFCorePostgresStartupFleetStatusSource>());

        // TURNKEY: the Assess verdict machinery — this binary's version against every version
        // the migration ledger records, decided on every instance before the migration barrier.
        // #2022: with this instance's application version and id, so both versions are compared, and the online
        // instances' versions from the same read, for a newer instance's announcement.
        selector.Services.TryAddSingletonOverNullDefault<Whizbang.Core.Startup.IStartupAssessor>(sp => _assessor(sp, dbContextType));
        selector.Services.TryAddSingleton<Whizbang.Core.Versioning.IOnlineVersionReader>(sp => _assessor(sp, dbContextType));
        // TURNKEY: Register IClaimedEmissionStore so PublishOnceAsync (saga completion via
        // SagaCompletionGuard.EmitOnceAsync, idempotent receptor emissions, etc.) doesn't
        // throw at runtime. EFCoreClaimedEmissionStore writes ON CONFLICT DO NOTHING against
        // wh_unique_emission_claims through the consumer's DbContext. Without this, every
        // Postgres consumer had to wire it manually — observed in production where a saga
        // couldn't dispatch SagaCompletedEvent until the registration was added
        // (CompletionEventDispatched stayed false despite items being durably terminal).
        selector.Services.TryAddScoped<IClaimedEmissionStore>(sp =>
            new EFCoreClaimedEmissionStore(
                (Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(dbContextType)));
        // TURNKEY: the maintenance step that deletes claims a day past their expiry, except under the
        // prefixes their owners retain (#999). Without it the claim table grew by a row per key for good.
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<Whizbang.Core.Workers.IMaintenanceStep, Whizbang.Core.Workers.ClaimedEmissionPruneStep>(sp =>
            new Whizbang.Core.Workers.ClaimedEmissionPruneStep(
                sp.GetService<ILogger<Whizbang.Core.Workers.ClaimedEmissionPruneStep>>()
                  ?? NullLogger<Whizbang.Core.Workers.ClaimedEmissionPruneStep>.Instance,
                sp.GetService<TimeProvider>())));

        // TURNKEY: blue-green perspective rebuilds build a shadow table and swap it in (#1025). The swapper opens
        // connections of its own from the context's data source; with no way to open one it is absent, and the
        // rebuilder replays in place and says so.
        selector.Services.TryAddSingleton<Whizbang.Core.Perspectives.IPerspectiveTableSwapper>(sp =>
            EFCorePerspectiveTableSwapperFactory.Create(sp, dbContextType)!);

        // TURNKEY: the maintenance step that analyzes perspective tables whose expression indexes have no
        // statistics yet, so a selective predicate on a new index is not planned as a full scan (#1004).
        // One per DbContext; the fleet runs each once per claim window.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new IndexStatisticsMaintenanceStep(
                dbContextType,
                sp.GetService<ILogger<IndexStatisticsMaintenanceStep>>(),
                sp.GetService<TimeProvider>()));

        // TURNKEY: the step that keeps the held-without-sequence change log bounded (#2351). An integrity answer folds
        // only its own origin's changes; this folds every origin's, so an origin nobody audits never grows the log.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new UnsequencedDigestCompactionStep(dbContextType, sp.GetService<ILogger<UnsequencedDigestCompactionStep>>()));

        // TURNKEY: the strong-id stored-form rewrite carried on from where startup left it, a slice per cycle, until every
        // table is settled (#2518). One per DbContext; each batch takes the schema lock, so instances never overlap.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new Perspectives.StrongIdScalarRewriteStep(
                dbContextType,
                sp.GetService<ILogger<Perspectives.StrongIdScalarRewriteStep>>(),
                sp.GetService<TimeProvider>()));

        // TURNKEY: the document-key rewrite carried on from where startup left it (#3139): for a context whose model is aligned
        // (DocumentKeyAlignment.AlignWithModel, the default), a document written under the serializer's keys moves to the model's. One per
        // DbContext; a context with nothing to move is settled at once.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new Perspectives.DocumentKeyRewriteStep(
                dbContextType,
                sp.GetService<ILogger<Perspectives.DocumentKeyRewriteStep>>(),
                sp.GetService<TimeProvider>()));

        // TURNKEY: the partition manager (#1611). It converts wh_log, wh_signals and wh_lifecycle_completions once
        // (#1646) and keeps the framework's partitioned tables while Whizbang:Workers:Maintenance:Partitioning:Enabled
        // is true, and is idle otherwise. One per DbContext, since each context's schema has its own tables.
        selector.Services.AddFrameworkPartitionedTables();
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new PartitionMaintenanceStep(
                dbContextType,
                sp.GetService<ILogger<PartitionMaintenanceStep>>() ?? NullLogger<PartitionMaintenanceStep>.Instance,
                sp.GetRequiredService<TimeProvider>()));

        // TURNKEY: the maintenance step that runs the managed-object reconcile between starts, so a drop a start held
        // back while the previous release still ran lands once it is gone, without another deploy (#1252).
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new ManagedSchemaReconcileStep(
                dbContextType,
                sp.GetService<ILogger<ManagedSchemaReconcileStep>>(),
                sp.GetService<TimeProvider>()));

        // TURNKEY: the maintenance step that fills promoted columns for rows an instance still on the
        // previous release wrote with the value only in the document, during the rolling deploy that
        // promoted the field (#1009). Idle unless the schema pass armed a column.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new PhysicalColumnFillMaintenanceStep(
                dbContextType,
                sp.GetService<ILogger<PhysicalColumnFillMaintenanceStep>>(),
                sp.GetService<TimeProvider>()));

        // TURNKEY: the maintenance step that seeds the stream lifecycle ledger for the streams the event store held
        // before migration 260 added it (#1732). Idle once the backfill is recorded as done, which a new database is.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new StreamLifecycleBackfillMaintenanceStep(
                dbContextType,
                sp.GetService<ILogger<StreamLifecycleBackfillMaintenanceStep>>()));

        // TURNKEY: the maintenance step that fills the id lanes of stream digests stored before migration 336 (#2106),
        // reporting any drift it corrects. Idle once the backfill is recorded as done, which a new database is.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new StreamDigestIdLaneBackfillMaintenanceStep(
                dbContextType,
                sp.GetService<ILogger<StreamDigestIdLaneBackfillMaintenanceStep>>()));
        // TURNKEY: the maintenance step that builds the framework indexes a migration must not build, concurrently and
        // outside any transaction, so writes to the indexed table go on during the build (#2092). Idle once each is valid.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new FrameworkIndexBuildMaintenanceStep(
                dbContextType,
                sp.GetService<ILogger<FrameworkIndexBuildMaintenanceStep>>()));
        // TURNKEY: the maintenance step that repairs digest buckets a restore before migration 1255 counted twice (#3072):
        // it carries on the walk the upgrade started and repairs what it marked, bounded per cycle, with no operator step.
        selector.Services.AddScoped<Whizbang.Core.Workers.IMaintenanceStep>(sp =>
            new DoubledDigestBucketRepairMaintenanceStep(
                dbContextType,
                sp.GetService<ILogger<DoubledDigestBucketRepairMaintenanceStep>>()));

        // TURNKEY: Hosted service that runtime-registers RebuildPerspectiveCommandReceptor
        // with IReceptorRegistry at startup. Without this, dispatching RebuildPerspectiveCommand
        // has no effect — source-gen receptor discovery only sees the consumer's own syntax,
        // so a built-in receptor needs runtime registration. #1353: a whole-perspective blue-green rebuild runs on the
        // background rebuild worker, off the inbox handler's budget. Shared with the Dapper driver.
        selector.Services.AddRebuildCommandHandling();

        // TURNKEY: the offloaded-body key re-wrap command (#2792): runtime-register its receptor so a dispatched or
        // received RewrapOffloadedBodyKeysCommand re-wraps the named store's keys. Same rationale as above; shared with the
        // Dapper driver.
        selector.Services.AddOffloadedBodyKeyRewrap();

        // TURNKEY: scheduled prefix truncate (#1760): runtime-register ScheduledPrefixTruncateReceptor so a fired
        // schedule occurrence drives IStreamPrefixTruncator.TruncateAsync. Same rationale as above. Shared with the
        // Dapper driver (#2043).
        selector.Services.AddScheduledPrefixTruncate();

        // TURNKEY: stream-integrity R1b — runtime-register RedeliveryRequestReceptor so a received
        // RequestRedeliveryCommand drives the selection + targeted re-delivery pump. Same rationale as above.
        selector.Services.AddHostedService<RedeliveryRequestReceptorRegistrar>();
        // One repair build at a time per service: the gate its redelivery builds pass, and report through.
        selector.Services.TryAddSingleton<RedeliveryBuildGate>();

        // TURNKEY: #80-D scheduled integrity sweep — the receptor reacts to the idle-time cron's
        // occurrences, and the scheduler registers that cron on the temporal engine (standing the
        // audit worker's every-Nth-cycle counter down). Same rationale as above.
        selector.Services.AddHostedService<ScheduledIntegritySweepReceptorRegistrar>();
        // Hosted to start at Accept commands (#1636): it registers a schedule in the temporal engine's tables.
        selector.Services.AddWhizbangWorker<IntegritySweepScheduler>();

        // TURNKEY: stream-integrity B2/B3 — runtime-register IntegrityCheckpointReceptor so received
        // checkpoints drive windowed gap detection (and ladder-gated auto-repair). Same rationale as above.
        selector.Services.AddHostedService<IntegrityCheckpointReceptorRegistrar>();

        // TURNKEY: stream-integrity Phase A — runtime-register the manifest receptors so the deep
        // audit's request/response exchange works out of the box. Same rationale as above.
        selector.Services.AddHostedService<IntegrityManifestReceptorRegistrar>();
        // TURNKEY: #2544: runtime-register the origin-position receptors, so a service can answer for the positions its
        // consumers lack and fill the ones it lacks itself. Same rationale as above.
        selector.Services.AddHostedService<OriginPositionReceptorRegistrar>();

        // TURNKEY: Auto-initialize database schema. Workers are hosted with the point they start at
        // (#1636), the schema-ready gate the initializer opens at the end of migrations or a later
        // stage, so the initializer's registration order in the IHostedService chain doesn't matter.
        // The driver's share of the shared schema initializer: every DbContext registered for initialization.
        selector.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ISchemaInitializationRunner, DbContextSchemaInitializationRunner>(sp =>
            new DbContextSchemaInitializationRunner(sp, sp.GetRequiredService<ILogger<DbContextSchemaInitializationRunner>>())));
        // PostgresOptions.MaxInFlightCommands is the documented cap on concurrent coordinator calls; carry
        // it into the gate the worker pipeline builds (it used to reach nothing: the gate was a literal 50).
        // Fill the gap only: a cap the Whizbang:WorkCoordinatorGate section set is the operator's word.
        selector.Services.AddOptions<WorkCoordinatorGateOptions>()
          .PostConfigure<Microsoft.Extensions.Options.IOptions<PostgresOptions>>(
            (gate, postgres) => gate.MaxConcurrent ??= postgres.Value.MaxInFlightCommands);
        // The identity the initializer registers and the managed-object reconcile records its declarations under;
        // a host composed without the core registration still has one.
        selector.Services.AddWhizbangInstanceIdentity();
        selector.Services.AddWhizbangSchemaInitialization();

        // Message type registry populator — reconciles wh_message_type_registry against the
        // compile-time IMessageTypeCatalog at startup. Uses NpgsqlDataSource directly so it
        // works without the Dapper driver being installed. WhizbangDatabaseInitializerService
        // invokes it after schema init.
        selector.Services.TryAddSingleton<IMessageTypeRegistryPopulator>(sp => {
          var catalog = sp.GetRequiredService<IMessageTypeCatalog>();
          var dataSource = sp.GetRequiredService<NpgsqlDataSource>();
          var populatorLogger = sp.GetService<ILogger<EFCoreMessageTypeRegistryPopulator>>();
          return new EFCoreMessageTypeRegistryPopulator(catalog, dataSource, populatorLogger);
        });

        // TURNKEY: Invoke perspective runner registration callbacks
        // This is registered by source-generated module initializer in consumer assembly
        // Automatically registers IPerspectiveRunnerRegistry, all runners, and PerspectiveWorker
        PerspectiveRunnerCallbackRegistry.InvokeRegistration(selector.Services);

        // TURNKEY: Register perspective snapshot and rewind options
        selector.Services.AddOptions<PerspectiveSnapshotOptions>();
        selector.Services.AddOptions<PerspectiveRewindOptions>();

        // TURNKEY: Register perspective snapshot store for efficient rewind
        // Uses NpgsqlDataSource for connection management (same as readiness check)
        selector.Services.TryAddSingletonOverNullDefault<IPerspectiveSnapshotStore>(sp => {
          var ds = sp.GetRequiredService<NpgsqlDataSource>();
          var snapshotLogger = sp.GetService<ILogger<EFCorePerspectiveSnapshotStore>>();
          return new EFCorePerspectiveSnapshotStore(ds, snapshotLogger);
        });

        // TURNKEY: purged perspective rows stay purged (the markers the runner consults on a missing row), and the
        // operator stream purge. Both are the shared Postgres implementations over the same NpgsqlDataSource.
        // <docs>operations/infrastructure/purging-streams</docs>
        // Schema-qualified for the same reason as the statistics provider below: the connection comes
        // from the shared data source, whose search path is not the service's schema.
        string defaultSchema(IServiceProvider services) {
          using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateScope();
          var dbContext = (Microsoft.EntityFrameworkCore.DbContext)scope.ServiceProvider.GetRequiredService(dbContextType);
          return dbContext.Model.GetDefaultSchema() ?? "public";
        }
        selector.Services.TryAddSingleton<IPerspectivePurgeMarkerStore>(sp =>
          new PostgresPerspectivePurgeMarkerStore(
            sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync, defaultSchema(sp)));
        selector.Services.TryAddSingleton<IStreamPurger>(sp =>
          new PostgresStreamPurger(
            sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync,
            defaultSchema(sp),
            logger: sp.GetService<ILogger<PostgresStreamPurger>>(),
            integrityMetrics: sp.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>()) {
            CollectiveMetrics = sp.GetService<Whizbang.Core.Observability.PerspectiveMetrics>(),
          });
        // TURNKEY: a closed saga run's progress is reclaimed behind its bookkeeping (#2695), over the same data source,
        // so each call is a transaction of its own.
        // <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
        selector.Services.TryAddSingleton<IClosedRunReclaimer>(sp =>
          new PostgresClosedRunReclaimer(sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync, defaultSchema(sp)));
        // TURNKEY: the built-in archive store (WS-3 S7), over the same data source. The prefix truncate's archive path
        // writes through it.
        // <docs>fundamentals/events/archive-store#the-postgres-table-store</docs>
        // How an archive store reaches this database, shared by the table store and any store that keeps state here.
        selector.Services.TryAddSingleton(sp =>
          new PostgresArchiveConnection(sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync, defaultSchema(sp)));
        // TURNKEY: #2913: heavy maintenance and integrity work is admitted server-wide, through the same data source.
        // <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
        PostgresHeavyWorkAdmission.Register(selector.Services);
        // TURNKEY: the erasure cascade's work in this database (#2980), over the same data source.
        // <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
        // The schema role, when one is configured, adds the read models' subject columns, as it owns their tables.
        Whizbang.Data.Postgres.DataProtection.PostgresSubjectErasureRegistration.Register(selector.Services,
          sp => _schemaRoleOpener(SchemaInitConnection.For(sp, dbContextType)));
        // TURNKEY: what a rebuild knows of each stream's archive (#1931), read from the lifecycle ledger.
        // <docs>fundamentals/perspectives/rebuild#archived-data</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Archival.IArchivedStreamExtents>(sp =>
          new PostgresArchivedStreamExtents(sp.GetRequiredService<PostgresArchiveConnection>()));
        // TURNKEY: what a snapshot of a row with collectives reads to record how far they are complete (#1963).
        // <docs>fundamentals/perspectives/snapshots#collectives</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Perspectives.ICollectiveSnapshotFence>(sp =>
          new PostgresCollectiveSnapshotFence(sp.GetRequiredService<PostgresArchiveConnection>()));
        // #2503: the archive coordinator when a storage provider selected an object store (it moves objects only; the
        // transaction is the driver's), otherwise the table store.
        selector.Services.TryAddSingleton<global::Whizbang.Core.Archival.IArchiveStore>(PostgresArchiveStores.Create);
        // TURNKEY: #2870: the archive replicas' repair step and the backfill command's receptor; nothing without replicas.
        // <docs>fundamentals/events/archive-store#repairing-replicas</docs>
        selector.Services.AddWhizbangArchiveReplicas();
        // #3290: on-demand runs: the request store and the receptor of the run-now commands.
        Whizbang.Data.Postgres.RunRequests.RunRequestRegistration.AddWhizbangPostgresRunRequests(selector.Services);
        // TURNKEY: the maintenance step that performs the restores an AutoRestore append queued (#1738), through whichever
        // archive store is registered, under the maintainer duty.
        // <docs>fundamentals/events/archive-store#restore-requests</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, ArchiveRestoreRequestStep>(
          ArchiveRestoreRequestStep.FromServices));
        // TURNKEY: the positions of events an object store archive holds from before the archive kept them, read from the
        // objects (#2701), so their origin can still place them.
        // <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, ArchivedPositionIndexStep>(
          ArchivedPositionIndexStep.FromServices));
        // TURNKEY: the maintenance step that distills staged event metadata into routes and traces (#1726), under the
        // maintainer duty.
        // <docs>data/event-store#distillation</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, MetadataDistillationStep>(
          MetadataDistillationStep.FromServices));
        // TURNKEY: the maintenance step that converts rows written with full metadata before slim stored metadata to the
        // slim form plus their route id (#1727), under the maintainer duty.
        // <docs>data/event-store#history-conversion</docs>
        // #2323: the trim gate, ahead of the history conversion, so the cycle that opens it starts trimming history.
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, MetadataTrimGateStep>(
          MetadataTrimGateStep.FromServices));
        // TURNKEY: #2994: the stream order gate latches rule 2 (an origin's events ordered by their origin stream
        // version) once every live instance has reached it, under the maintainer duty, and every replay of this service
        // reads the rule in force from its store.
        // <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, StreamOrderGateStep>(
          StreamOrderGateStep.FromServices));
        // #3063: the perspective lives gate, the stepped key migration of tables an earlier release created, and the one-time
        // [SoftDeleteMarker] backfill.
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Data.Postgres.Perspectives.PerspectiveLivesGateStep>(
          global::Whizbang.Data.Postgres.Perspectives.PerspectiveLivesGateStep.FromServices));
        // TURNKEY: #3028: the collective stamping gate opens stamping once every live instance stamps, under the maintainer
        // duty.
        // <docs>fundamentals/messaging/collective-events</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Data.Postgres.Collective.CollectiveStampingGateStep>(
          global::Whizbang.Data.Postgres.Collective.CollectiveStampingGateStep.FromServices));
        // TURNKEY: #3028 D4: stamps below their records' replay floors are pruned, bounded per batch and per cycle.
        // <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Data.Postgres.Collective.CollectiveStampPruneStep>(
          global::Whizbang.Data.Postgres.Collective.CollectiveStampPruneStep.FromServices));
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeyMigrationStep>(
          global::Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeyMigrationStep.FromServices));
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Data.Postgres.Perspectives.PerspectiveSoftDeleteBackfillStep>());
        // #3063: deleted records of a perspective kept under DeletedLivesRetention.ArchiveSeparately move to their archive.
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Data.Postgres.Perspectives.PerspectiveDeletedLivesArchiveStep>(
          global::Whizbang.Data.Postgres.Perspectives.PerspectiveDeletedLivesArchiveStep.FromServices));
        selector.Services.TryAddSingleton<global::Whizbang.Core.Perspectives.IStreamOrderRuleSource>(PostgresStreamOrderRuleSource.FromServices);
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, MetadataHistoryConversionStep>(
          MetadataHistoryConversionStep.FromServices));
        // TURNKEY: #2625: the packing gate writes this service's event vector paths and opens packed vectors in stored
        // bodies once every live instance reads them, under the maintainer duty.
        // <docs>data/event-store#packing-gate</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, VectorPackingGateStep>(
          VectorPackingGateStep.FromServices));
        // TURNKEY: #2773: the read contract window closes once every live instance reads read contracts, under the
        // maintainer duty.
        // <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, ReadContractWindowStep>(
          ReadContractWindowStep.FromServices));
        // TURNKEY: #2627: after the gate, the step that packs the vector bodies stored before it opened, and unpacks
        // every stored body while an operator's unpack request is open (wh_request_vector_unpack), under the maintainer duty.
        // <docs>data/event-store#packing-history</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, StoredVectorConversionStep>(
          StoredVectorConversionStep.FromServices));
        // TURNKEY: #2630, #2631: the shared vector fields' maintenance: the rows of a field whose Shared was turned on or
        // off are converted in the background, a field turned off has its objects dropped once every instance has seen it
        // settle, and the vectors no row references any more are reclaimed, in batches that resume, under the maintainer duty.
        // <docs>fundamentals/perspectives/vector-fields#reclaiming-shared-vectors</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, SharedVectorMaintenanceStep>(
          SharedVectorMaintenanceStep.FromServices));
        // TURNKEY: #2625: before an instance becomes ready, it must still read every vector path its stored bodies hold
        // packed; otherwise startup stops, naming each type and property.
        // <docs>data/event-store#packed-vectors-no-longer-read</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Singleton<global::Whizbang.Core.Startup.IStartupStep, StoredVectorReadersStartupStep>(
          StoredVectorReadersStartupStep.FromServices));
        // TURNKEY: #3028: each model a collective handler names is registered when the host starts, before any eviction
        // of this build, so an eviction records an absence only for a model a collective covers.
        // <docs>fundamentals/messaging/collective-events#absences</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Singleton<global::Whizbang.Core.Startup.IStartupStep, global::Whizbang.Data.Postgres.Collective.CollectiveModelRegistrationStartupStep>(
          static sp => new global::Whizbang.Data.Postgres.Collective.CollectiveModelRegistrationStartupStep(sp)));
        // TURNKEY: #3159: before an instance becomes ready, every perspective table keeps record lives in its catalog
        // exactly where its context's model maps them; otherwise startup stops, naming each table, because a read through
        // the model and a write would disagree on which record is live.
        // <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Singleton<global::Whizbang.Core.Startup.IStartupStep, Perspectives.PerspectiveLivesAgreementStartupStep>(
          Perspectives.PerspectiveLivesAgreementStartupStep.FromServices));
        // TURNKEY: the maintenance step that converts audit records written before the pointer default (#1588) to the
        // pointer form (#2326), keeping the bodies of [AuditEvent(IncludeBody = true)] types, under the maintainer duty.
        // <docs>fundamentals/events/system-events#audit-body</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, AuditBodyConversionStep>(
          AuditBodyConversionStep.FromServices));
        // TURNKEY: the maintenance step that brings the history a superseding type stored before its declaration under the
        // superseding rule (#2110), under the maintainer duty. Whizbang:Superseding:ReconcileHistory=false turns it off.
        // <docs>fundamentals/events/superseding-events#history-stored-before-the-declaration</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, SupersedingHistoryReconcileStep>(
          SupersedingHistoryReconcileStep.FromServices));
        // TURNKEY: the maintenance step that reclassifies the history an [Ephemeral] type stored before its declaration
        // (#2206), in bounded batches under the maintainer duty, when Whizbang:Ephemeral:ReconcileHistoricalOnStartup opts in.
        // <docs>fundamentals/events/ephemeral-events#making-an-existing-type-ephemeral</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, EphemeralHistoryReclassifyStep>(
          EphemeralHistoryReclassifyStep.FromServices));
        // TURNKEY: the maintenance step that purges the stored events of the retired event types (#2329), in bounded
        // batches under the maintainer duty. Naming a type under Whizbang:EventStore:RetiredTypes is all it takes.
        // <docs>fundamentals/events/retired-event-types</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, RetiredEventTypePurgeStep>(
          RetiredEventTypePurgeStep.FromServices));
        // TURNKEY: the maintenance step that removes the cursors, queued rows and snapshots of a perspective no service
        // runs any more (#2601): not registered here and named by no association row. Opt out under
        // Whizbang:Workers:Perspective:UnregisteredPerspectiveCleanup:Enabled.
        // <docs>fundamentals/perspectives/rewind#perspectives-no-longer-registered</docs>
        // #2811: the maintenance step that queues the work carrying a rewind flag no queued work carries.
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Core.Workers.FlaggedRewindCarryStep>(
          global::Whizbang.Core.Workers.FlaggedRewindCarryStep.FromServices));
        // #2810, Transitional: remove before 1.0. The one-time replay-order catch-up (declares by default, capped per pass).
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, ReplayOrderCatchUpStep>(
          ReplayOrderCatchUpStep.FromServices));
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, UnregisteredPerspectiveCleanupStep>(
          UnregisteredPerspectiveCleanupStep.FromServices));
        // TURNKEY: the maintenance step that re-attributes stored events recorded under an origin that does not own their
        // type to their owner (#2116), under the maintainer duty, idle-gated.
        // <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, MisattributedOriginCorrectionStep>(
          MisattributedOriginCorrectionStep.FromServices));
        // TURNKEY: the one-off maintenance step that returns events this service wrote, stored under another origin
        // before migration 594, to the local lane (#2573), under the maintainer duty, idle-gated.
        // <docs>resilience/stream-integrity#events-written-here-returned</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, WrittenHereOriginRestorationStep>(
          WrittenHereOriginRestorationStep.FromServices));
        // TURNKEY: the maintenance step that names every seal this service holds for an origin it does not audit (#2544):
        // such a seal cannot advance, so the cut gate no longer waits on it, and the missing checkpoint route is reported.
        // <docs>resilience/stream-integrity#a-seal-nothing-audits</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, UnauditedSealReportStep>(
          UnauditedSealReportStep.FromServices));
        // TURNKEY: the maintenance step that names every origin whose seal a discrepancy repair gave up on pins (#2667),
        // once per origin; what it warned about is kept in a singleton, so later cycles do not warn again.
        // <docs>resilience/stream-integrity#a-seal-repair-gave-up-on</docs>
        selector.Services.TryAddSingleton<SealPinMemory>();
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, SealPinReportStep>(
          SealPinReportStep.FromServices));
        // TURNKEY: the maintenance step that asks origins for the commit sequences of the events this service received from
        // them without one (#2544), in bounded batches, idle-gated and under the maintainer turn.
        // <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, OriginPositionFillStep>(
          OriginPositionFillStep.FromServices));
        // TURNKEY (#3217): the same walk's asks on every maintenance tick, ahead of the idle gate, bounded per tick and by the
        // walk requests still waiting for their answers to be filled, which one singleton counts for the ticks, the passes
        // and the answer receptor. Applying the answers stays on the idle-gated integrity drain.
        selector.Services.TryAddSingleton<OriginPositionAskWindow>();
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceTickStep, OriginPositionFillStep>(
          OriginPositionFillStep.FromServices));
        // TURNKEY (#3067): this driver's receptors answer a position ask with the id a child placed by correspondence is held
        // under, so the addressed-delivery hello announces it, and consumers ask its placed children for their ids. #3264:
        // they also set a legacy twin aside in the correspondence (#3242), so it announces that level.
        // <docs>messaging/addressed-delivery#the-integrity-capability</docs>
        selector.Services.TryAddSingleton(new global::Whizbang.Core.Addressing.IntegrityCapabilityAnnouncement(
          global::Whizbang.Core.Addressing.IntegrityCapability.SETS_ASIDE_LEGACY_TWINS));
        // TURNKEY (#3087): the maintenance step that counts the live instances by the integrity level each heartbeat says,
        // for the whizbang.stream_integrity.instances_by_level gauge.
        // <docs>resilience/stream-integrity#integrity-instruments</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, IntegrityLevelReportStep>(
          IntegrityLevelReportStep.FromServices));
        // TURNKEY (#3070, #3084): the notices the fill gives about an origin, each once per process.
        selector.Services.TryAddSingleton<OriginNotices>();
        // TURNKEY (#3256): the fill's progress across cycles, so a count that does not move is reported as no progress.
        selector.Services.TryAddSingleton<OriginPositionFillProgress>();
        // TURNKEY: the maintenance step that settles, by verification, the received events an origin purged before it kept
        // positions (#2979): it proves their streams, asks the origin's digest of each epoch they belong to, and places them
        // only when the epoch verifies. Idle-gated and under the maintainer turn.
        // <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, VerifiedPlacementStep>(
          VerifiedPlacementStep.FromServices));
        // TURNKEY: an operator's exclusion of received events from integrity checks (#2588): the API, and the maintenance
        // step that applies its queued requests in bounded batches under the maintainer duty, idle-gated.
        // <docs>resilience/integrity-exclusions</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Messaging.IIntegrityExclusions>(PostgresIntegrityExclusions.FromServices);
        // TURNKEY: an operator's settlement of the identity-unresolved rows of an origin that will never name its
        // children's ids (#3070): the API the operator endpoint calls. Never run by the framework itself.
        selector.Services.TryAddSingleton<global::Whizbang.Core.Messaging.IIdentityUnresolvedSettlement>(PostgresIdentityUnresolvedSettlement.FromServices);
        // TURNKEY: a store's legacy composite children by state, and the operator's cleanup of the duplicates among them
        // (#3184), which queues an integrity exclusion the step below applies. Never run by the framework itself.
        // <docs>resilience/legacy-composite-children</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Messaging.ILegacyCompositeChildren>(PostgresLegacyCompositeChildren.FromServices);
        // TURNKEY: the operator's cleanup of this service's own events stored as received from another service (#3246),
        // which queues an integrity exclusion the step below applies. Never run by the framework itself.
        // <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Messaging.IReturnedOwnEventCleanup>(PostgresReturnedOwnEventCleanup.FromServices);
        // TURNKEY: the drain sends an ordinary composite with each child's origin position, read from this store (#3216).
        // <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Messaging.ICompositeChildPositions>(PostgresCompositeChildPositions.FromServices);
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, IntegrityExclusionStep>(
          IntegrityExclusionStep.FromServices));
        // TURNKEY: #3184 into #3164: each cycle states the legacy duplicates an operator can clear in the integrity health
        // report, as a health fact recorded from the identification's own count. After the exclusion step, so a
        // cleanup applied this cycle is counted at once.
        // <docs>resilience/legacy-composite-children#in-the-integrity-health-report</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, LegacyCompositeChildHealthStep>());
        // #1734: the scheduled disposition of sealed streams, on the same database as the archive store.
        selector.Services.TryAddSingleton<global::Whizbang.Core.Lifecycle.IStreamDispositionLedger>(sp =>
          new PostgresStreamDispositionLedger(
            sp.GetRequiredService<PostgresArchiveConnection>(), sp.GetService<ILogger<PostgresStreamDispositionLedger>>()));
        selector.Services.TryAddEnumerable(ServiceDescriptor.Scoped<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Core.Lifecycle.StreamDispositionStep>(
          global::Whizbang.Core.Lifecycle.StreamDispositionStep.FromServices));
        // TURNKEY: the stream finalizer (WS-3 S4), over the same data source and the host's clock. Sealing a stream is a
        // developer's call (IStreamFinalizer.FinalizeAsync); every write path then refuses the stream's appends.
        // <docs>fundamentals/events/stream-end-of-life#finalizing-a-stream</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Lifecycle.IStreamFinalizer>(sp =>
          new PostgresStreamFinalizer(
            sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync,
            defaultSchema(sp),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<PostgresStreamFinalizer>>()));
        // TURNKEY: closing the books (#1741), over the same data source and the host's clock, storing its events exactly
        // as this driver's direct append does.
        // <docs>fundamentals/events/closing-the-books</docs>
        selector.Services.TryAddSingleton<global::Whizbang.Core.Lifecycle.IBookCloser>(sp =>
          new PostgresBookCloser(
            sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync,
            defaultSchema(sp),
            new EFCoreDirectAppendRowBuilder(
              global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
              sp.GetService<global::Whizbang.Core.IEphemeralModeResolver>(),
              sp.GetService<global::Whizbang.Core.DataProtection.ProtectedPayloadLeases>()),
            sp.GetService<TimeProvider>()));
        // The operator repair for composite children filed under the composite's stream (#1798), over the same data source.
        // <docs>operations/infrastructure/purging-streams#refiling-composite-children</docs>
        selector.Services.TryAddSingleton<IFanoutChildRefiler>(sp =>
          new PostgresFanoutChildRefiler(
            sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync,
            sp.GetService<global::Whizbang.Core.IStreamIdExtractor>(),
            jsonOptions: global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
            schema: defaultSchema(sp),
            logger: sp.GetService<ILogger<PostgresFanoutChildRefiler>>()));
        // The operator repair for received streams stored out of their origin's order (#1629), over the same data source.
        // <docs>operations/infrastructure/resequencing-received-streams</docs>
        selector.Services.TryAddSingleton<IReceivedStreamResequencer>(sp =>
          new PostgresReceivedStreamResequencer(
            sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync,
            schema: defaultSchema(sp),
            logger: sp.GetService<ILogger<PostgresReceivedStreamResequencer>>()));
        // TURNKEY: the same repair on a schedule (#1627): a singleton maintenance step, so the lap's position and the time
        // the next lap is due last as long as the host. Bounded per cycle, idle-gated, off with
        // Whizbang:ReceivedStreamResequence:Enabled=false.
        // <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
        selector.Services.TryAddEnumerable(ServiceDescriptor.Singleton<global::Whizbang.Core.Workers.IMaintenanceStep, global::Whizbang.Core.Workers.ReceivedStreamResequenceStep>(
          global::Whizbang.Core.Workers.ReceivedStreamResequenceStep.FromServices));

        // TURNKEY: managed-resource health for the event-store DB. AlwaysRequired — a DB fault is a
        // real fault even during a migration (the migration needs it), so this replaces a consumer's
        // naive readiness check (no SELECT count(*) that a migration would make time out). The probe
        // is a lightweight SELECT 1 via the same NpgsqlDataSource; ConnectivityHealthSource combines
        // it with the lifecycle phase (Starting => not probed, Connecting => still warming, else probe).
        selector.Services.AddSingleton<IWhizbangHealthSource>(sp =>
          ConnectivityHealthSource.AlwaysRequired(
            "event-store",
            ct => EventStoreAnswersAsync(sp, ct),
            sp.GetRequiredService<IWhizbangLifecycleState>(),
            "event-store database unreachable"));
        // #2988: the same question, asked by the instance itself: while the database does not answer it pulls no message
        // from the transport, and after the fault window it is Disconnected. A host that registers no data source of its
        // own has nothing to ask, and is not watched.
        selector.Services.AddWhizbangDatastoreProbe(static sp => sp.GetService<NpgsqlDataSource>() is { } source ? source.CreateConnection : null);

        // TURNKEY: table statistics for OTel metrics, the same provider and collector the Dapper driver
        // registers. The provider schema-qualifies its queries: pass the model's default schema so
        // multi-schema services report THEIR tables instead of probing a bare public schema.
        // The name the context's connection string is found under (the name passed to WithEFCore<T>(...), else "db"),
        // which also names this database's capability scope, its PostgresOptions section and its notification key.
        var connectionStringName = selector.ConnectionStringName
          ?? Whizbang.Core.Naming.WhizbangNamingConvention.DEFAULT_CONNECTION_STRING_NAME;
        // Statement statistics are read only while the probe found pg_stat_statements Ready on this database, the
        // scope registered below under the connection string's name (#1754).
        selector.Services.AddWhizbangTableStatistics((sp, options) => new PostgresTableStatisticsProvider(
          sp.GetRequiredService<NpgsqlDataSource>(), defaultSchema(sp), options.MaxTrackedTables,
          sp.GetRequiredService<Whizbang.Core.Capabilities.ICapabilityRegistry>(), connectionStringName));

        // Durable suppression for the findings that cycle raises. Without it the advisory remembers
        // in process memory, so every replica reports the same table independently and every
        // restart starts the count again -- advice on a cadence, which is how advice stops being
        // read. Schema-qualified for the same reason as the provider above.
        selector.Services.TryAddSingleton<IAdvisoryLedger>(sp => {
          var ds = sp.GetRequiredService<NpgsqlDataSource>();
          var schema = defaultSchema(sp);
          // The logger is asked for directly rather than built from a factory: AddLogging registers
          // the open generic, so this resolves when logging is configured and is null when it is
          // not, which is the same answer with no conditional to leave half-tested.
          return new PostgresAdvisoryLedger(ds, schema, sp.GetService<ILogger<PostgresAdvisoryLedger>>());
        });

        // Durable stream-integrity convergence state. The in-memory ledger is per-process and
        // dies on restart, which is sound only while restarts are rare — but a report storm is
        // what causes the restarts, so every boot cleared the state that would have suppressed
        // it, and each replica reported the same divergence independently.
        selector.Services.TryAddSingleton<Whizbang.Core.Messaging.IIntegrityRepairLedger,
          CoordinatorIntegrityRepairLedger>();
        // The repair-decision policy the checkpoint receptor consults (issue #582). Singleton
        // because its window state IS the protection: per-window attempts and the global
        // under-repair budget only bound anything if they persist across checkpoints. TryAdd so a
        // host can supply its own tuning by registering first.
        selector.Services.TryAddSingleton(
          new Whizbang.Core.Messaging.IntegrityRepairPolicy(
            new Whizbang.Core.Messaging.IntegrityRepairPolicy.Settings()));

        // TURNKEY: adaptive notify-debounce (137) observability — the provider reads the regime and
        // fired/suppressed volumes from wh_notify_state, the collector refreshes the gauges. Schema-
        // qualified the same way as the table-stats provider so multi-schema services report THEIR
        // controller, not a bare public schema.
        selector.Services.TryAddSingleton<INotifyDebounceStatsProvider>(sp => {
          var ds = sp.GetRequiredService<NpgsqlDataSource>();
          var schema = defaultSchema(sp);
          return new PostgresNotifyDebounceStatsProvider(ds, schema);
        });
        selector.Services.TryAddSingleton<NotifyDebounceMetrics>();
        // Hosted to start when the schema-ready gate opens (#1636): it reads wh_notify_state, which the migration creates.
        selector.Services.AddWhizbangWorkerAtSchemaReady<NotifyDebounceStatsCollector>();

        // v0.502 DLQ — register IDeadLetterStore + IDeadLetterRecoveryService so the
        // dispatch worker can move failed inbox rows into wh_dead_letters and the
        // recovery worker can drain them back out. Without these the dispatch path's
        // _deadLetterStore field is null and the DLQ branch silently falls back to
        // mark-Published (observed in production: wh_dead_letters empty even with
        // WRN dead-letter logs firing).
        //
        // IDeadLetterStore is a SINGLETON (dispatch worker is singleton, can't inject
        // a scoped service). The adapter opens a fresh scope per MoveAsync so the
        // underlying EF Core path uses a properly-scoped DbContext / connection.
        //
        // IDeadLetterRecoveryService is SCOPED — DeadLetterRecoveryWorker explicitly
        // creates a scope per scan and resolves from it (see DeadLetterRecoveryWorker.cs).
        selector.Services.TryAddSingletonOverNullDefault<IDeadLetterStore>(sp =>
          new ScopedEFCoreDeadLetterStore(
            sp.GetRequiredService<IServiceScopeFactory>(),
            dbContextType,
            sp.GetService<WorkCoordinatorGate>()));
        // The partition count every arrival is stored with: ClaimWorkerOptions is its one source, and a recovered
        // outbox or perspective row re-enters its store with it (#1722).
        selector.Services.TryAddScoped<IDeadLetterRecoveryService>(sp => {
          var recovery = new EFCoreDeadLetterRecoveryService<Microsoft.EntityFrameworkCore.DbContext>(
            (Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(dbContextType),
            sp.GetService<WorkCoordinatorGate>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Workers.ClaimWorkerOptions>>().Value.PartitionCount);
          // #2832: a recovery refused again as a derived-id collision is counted and logged like any other refusal.
          recovery.ReportCollisionsTo(sp.GetService<WorkCoordinatorMetrics>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<Whizbang.Data.Postgres.DerivedIdCollisionNotices.RefusalScope>>());
          return recovery;
        });

        // TURNKEY: DbContext-backed fallback so the LISTEN/NOTIFY listener + commit-order
        // stamper + app-signal channel use the same connection string EF Core already has,
        // when neither Whizbang:Database:DirectConnectionString nor ConnectionStringKey is
        // configured. Operators only need the explicit notification config when they want a
        // bypass-pgbouncer "-direct" variant.
        // One instance answers both questions: the connection STRING (for string-configured
        // contexts) and the DATA SOURCE (for UseNpgsql(NpgsqlDataSource) contexts, where Npgsql
        // redacts the password from every string surface and the data source is the only object in
        // the host that can still open an authenticated connection). Notification auto-discovery
        // borrows the data source when configuration carries no credential of its own.
        selector.Services.TryAddSingleton<DbContextNotificationConnectionStringFallback>(sp =>
          new DbContextNotificationConnectionStringFallback(sp, dbContextType));
        selector.Services.TryAddSingleton<INotificationConnectionStringFallback>(sp =>
          sp.GetRequiredService<DbContextNotificationConnectionStringFallback>());
        selector.Services.TryAddSingleton<Whizbang.Data.Postgres.Notifications.INotificationDataSourceFallback>(sp =>
          sp.GetRequiredService<DbContextNotificationConnectionStringFallback>());

        // TURNKEY (#2910): the maintenance lane. On the maintainer-role holder, the role-gated workers and every
        // maintenance step run on its unpooled slots (whizbang-<instance>-maintenance-<n>), recycled after heavy work,
        // instead of on the pooled connections the hot path uses; the binder puts this context on the slot. Each slot's
        // data source is configured as the service's own (JSON, dynamic JSON, vector). With no credential-bearing
        // maintenance string the lane is absent and the work stays on the pooled path.
        // #2939: every registered context gets a binder, each bound to the lane of its own database; a context on a
        // database no maintenance string reaches stays on the pooled path. One lane per database, all the holder's.
        selector.Services.TryAddScoped<Whizbang.Core.Workers.MaintenanceLaneConnection>();
        selector.Services.TryAddSingleton(sp => DbContextMaintenanceLanes.Build(sp, ConfigureMaintenanceLaneSlot));
        selector.Services.TryAddSingleton<Whizbang.Core.Workers.IMaintenanceLane>(sp =>
          sp.GetRequiredService<DbContextMaintenanceLanes>().Registered);
        // The type is checked first: a keyed descriptor throws on ImplementationInstance, and this one is never keyed.
        if (!selector.Services.Any(d => d.ServiceType == typeof(MaintenanceLaneContext)
            && ((MaintenanceLaneContext)d.ImplementationInstance!).DbContextType == dbContextType)) {
          selector.Services.AddSingleton(new MaintenanceLaneContext(dbContextType, connectionStringName,
            selector.ConnectionStringName is null
              ? Whizbang.Core.Naming.WhizbangNamingConvention.LegacyConnectionStringName(TypeNameFormatter.SimpleName(selector.DbContextType))
              : null));
          selector.Services.AddSingleton<Whizbang.Core.Workers.IMaintenanceLaneBinder>(sp =>
            new DbContextMaintenanceLaneBinder(dbContextType, sp.GetRequiredService<DbContextMaintenanceLanes>()));
        }

        // TURNKEY: Register Postgres LISTEN/NOTIFY listener. Binds WhizbangNotificationOptions
        // from "Whizbang:Database" so users only need to set ConnectionStringKey +
        // SignalingMode in appsettings; the listener resolves <key>-direct → <key> at startup.
        // SignalingMode.Polling makes the listener a no-op; SignalingMode.ListenNotify throws
        // at startup if no connection string can be resolved.
        selector.Services.AddWhizbangPostgresNotifications();

        // TURNKEY: Apply the same connection-string-name convention to the
        // notification options that .WithDriver.Postgres already uses for EF
        // Core (the name passed to WithEFCore<T>(...), else "db"). The resolver will then try
        // ConnectionStrings:{name}-direct first (the bypass-pgbouncer variant
        // that some deployments already configure) and fall back to
        // ConnectionStrings:{name}. Operators only need to override this in
        // config when they want a different key per-environment.
        //
        // Late-binding via PostConfigure so an explicit
        // Whizbang:Database:ConnectionStringKey in appsettings still wins. The name itself is connectionStringName,
        // declared with the table statistics above.
        // An unnamed context still configured under the name earlier releases derived from its class
        // keeps working until its keys are renamed (see ResolveConnectionStringName).
        var legacyConnectionStringName = selector.ConnectionStringName is null
          ? Whizbang.Core.Naming.WhizbangNamingConvention.LegacyConnectionStringName(TypeNameFormatter.SimpleName(selector.DbContextType))
          : null;
        // #1012: the same name keys this database's PostgresOptions section,
        // Whizbang:Postgres:<name>, which overrides the code values per key.
        selector.Services.AddWhizbangPostgresOptionsBinding(connectionStringName, legacyConnectionStringName);
        // TURNKEY: which Postgres extensions this database can use, probed and reported at startup, under the
        // same name. The data source is resolved when the probe runs, after the schema is ready, not here.
        selector.Services.AddWhizbangPostgresCapabilities(connectionStringName,
          (sp, ct) => sp.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct));
        // What this context's schema requires (pgvector for a vector column), judged on this database only.
        selector.Services.AddWhizbangPostgresSchemaRequirements(selector.DbContextType, connectionStringName);
        selector.Services.AddOptions<WhizbangNotificationOptions>().PostConfigure<IServiceProvider>((options, sp) => {
          if (string.IsNullOrWhiteSpace(options.ConnectionStringKey)) {
            options.ConnectionStringKey = Whizbang.Core.Naming.WhizbangNamingConvention.ResolveConnectionStringName(
              sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>(), connectionStringName, legacyConnectionStringName);
          }
        });

        return new WhizbangPerspectiveBuilder(selector.Services);
      }
    }
  }

  /// <summary>
  /// Lightweight event-store DB reachability probe: opens a pooled connection and runs <c>SELECT 1</c>.
  /// Throwing (connection refused, auth, timeout) is caught by <see cref="ConnectivityHealthSource"/>
  /// and read as unreachable. Deliberately trivial so it never queries a mid-migration table.
  /// </summary>
  /// <remarks>
  /// Internal rather than private so the health-source tests can drive the REAL probe. They
  /// previously kept a local copy of this body, which meant a change here would not fail them.
  /// </remarks>
  /// <summary>
  /// Configures a maintenance lane slot's data source as the service's own is: the combined, source-generated JSON
  /// options and the vector mapping, so a step that reads or writes a document or a vector on the slot reads it as the
  /// pooled path would. The vector mapping is inert on a database without the extension. Dynamic JSON is left off: it
  /// is reflection-based, and the coordinator and the steps pass JSON as text or through the registered contexts.
  /// </summary>
  /// <param name="builder">The slot's data source builder.</param>
  internal static void ConfigureMaintenanceLaneSlot(NpgsqlDataSourceBuilder builder) {
    builder.ConfigureJsonOptions(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    builder.UseVector();
  }

  /// <summary>
  /// Whether the event store answers, for readiness (#2988). While the instance watches its datastore this is what the
  /// watch last found, so a busy service is never taken out of traffic for having every pooled connection at work.
  /// Before the watch starts, the datastore's probe is asked; a host with nothing to probe pings through its data source.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DatastoreUnderPressureTests.cs</tests>
  internal static async ValueTask<bool> EventStoreAnswersAsync(IServiceProvider services, CancellationToken cancellationToken) {
    if (services.GetService<Whizbang.Core.OperatingMode.DatastoreConnectionMonitor>() is { IsWatching: true } monitor) {
      return monitor.Condition.Reachable;
    }
    if (services.GetService<Whizbang.Core.OperatingMode.IDatastoreProbe>() is { } probe) {
      await probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
      return true;
    }
    return await PingEventStoreAsync(services.GetRequiredService<NpgsqlDataSource>(), cancellationToken).ConfigureAwait(false);
  }

  internal static async ValueTask<bool> PingEventStoreAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken) {
    await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    await using var command = connection.CreateWhizbangCommand();
    command.CommandText = "SELECT 1";
    await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    return true;
  }

  /// <summary>The driver's assessor (#1992), comparing both versions and skipping the instance's own row (#2022).</summary>
  private static EFCorePostgresStartupAssessor _assessor(IServiceProvider sp, Type dbContextType) => new(
    sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
    dbContextType,
    sp.GetService<Whizbang.Core.Observability.ILibraryVersionProvider>(),
    sp.GetService<Whizbang.Core.Versioning.IApplicationVersionProvider>(),
    sp.GetService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
    Whizbang.Core.Versioning.UpgradeOrder.ReadOverrides(sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()));

  // #2980: opens the schema role's connection, when one is configured, for the step that adds the read models' subject
  // columns to tables that role owns; null uses the service's own connection.
  private static Func<CancellationToken, ValueTask<Npgsql.NpgsqlConnection>>? _schemaRoleOpener(string? initConnectionString) =>
    initConnectionString is null ? null : async ct => {
      var connection = new Npgsql.NpgsqlConnection(initConnectionString);
      await connection.OpenAsync(ct).ConfigureAwait(false);
      return connection;
    };
}
