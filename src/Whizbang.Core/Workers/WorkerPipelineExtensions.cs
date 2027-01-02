// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Health;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Routing;
using Whizbang.Core.RunControl;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Workers;

/// <summary>
/// DI registration helpers for the Phase C worker pipeline. Invoked automatically by
/// <see cref="ServiceCollectionExtensions.AddWhizbang(IServiceCollection)"/>; consumers
/// don't need to call this directly. Exposed publicly so advanced scenarios can register
/// just the worker pipeline (e.g., to host workers in a separate process).
/// </summary>
/// <docs>fundamentals/work-coordinator/configuration-reference</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Startup/StartupWiringAuditTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Startup/StartupPipelineWiringTests.cs</tests>
public static class WorkerPipelineExtensions {
  /// <summary>
  /// The ONE construction recipe for the turnkey <see cref="HousekeepingCoordinator"/> and its
  /// meter. Every registration site must call this instead of an open
  /// <c>TryAddSingleton&lt;HousekeepingCoordinator&gt;()</c>: TryAdd means whichever site runs
  /// first wins, and an open registration winning resolves the parameterless test constructor —
  /// which arbitrates fine and counts nothing. Found in production as a decisions metric that
  /// existed in code and never once reached telemetry, fleet-wide.
  /// </summary>
  /// <docs>operations/workers/housekeeping-arbitration</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/RecoveryLifecycleHardeningTests.cs:TurnkeyBootstrap_CoordinatorRecordsDecisions_OnTheHousekeepingMeterAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/WorkerOptionsBindingTests.cs:HousekeepingDeferralLimit_ReachesTheArbitrationMechanismAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingDeferralCeilingTests.cs:ConfiguredMaxDeferral_ReachesTheCoordinator_OnTheRegisteredClockAsync</tests>
  internal static void AddHousekeepingCoordinatorCore(IServiceCollection services) {
    services.TryAddSingleton<Whizbang.Core.Observability.HousekeepingMetrics>(sp =>
      new Whizbang.Core.Observability.HousekeepingMetrics(
        sp.GetRequiredService<Whizbang.Core.Observability.WhizbangMetrics>(),
        sp.GetService<IIdleActivityTracker>()));
    // Tuning binds from Whizbang:Housekeeping (same turnkey contract as the dead-letter
    // options: the section reaches the mechanism with no host code, hosts without
    // IConfiguration keep code defaults, and the binder source generator keeps it
    // reflection-free).
    // #1491: a zero or negative MaxDeferral would force every deferred pass through, so the
    // section is validated at host start rather than discovered as a gate that defers nothing.
    services.AddOptions<HousekeepingCoordinator.Settings>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HousekeepingCoordinator.Settings>, HousekeepingSettingsValidator>());
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<HousekeepingCoordinator.Settings>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<HousekeepingCoordinator.Settings>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: binder source generator compiles this to typed assignments
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Housekeeping"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.TryAddSingleton(sp =>
      new HousekeepingCoordinator(
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<HousekeepingCoordinator.Settings>>().Value,
        sp.GetService<Whizbang.Core.Observability.HousekeepingMetrics>(),
        sp.GetService<TimeProvider>()));
  }

  /// <summary>
  /// Registers the new work-pump worker pipeline (HeartbeatWorker, ClaimWorker, InboxHandlerWorker,
  /// and the four batched-flush workers + their channel interfaces). Idempotent — calling
  /// multiple times has no additional effect: <c>AddWhizbang()</c> calls it, and an explicit second
  /// call registers nothing (issue #621).
  /// </summary>
  /// <param name="services">DI service collection.</param>
  /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
  /// <docs>operations/deployment/troubleshooting#workers-not-wired</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/WorkerPipelineIdempotencyTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S3776:Cognitive Complexity of methods should not be too high", Justification = "A registration list: each branch registers one worker, and the order is the wiring the documentation describes.")]
  public static IServiceCollection AddWhizbangWorkers(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);

    // Idempotent by contract, enforced once here rather than once per registration (issue #621):
    // AddWhizbang() calls this, and the framework's own error messages tell consumers to call it
    // too, so a second call is the common case, not a mistake. Most registrations below are TryAdd,
    // but the additive ones — IStartupStep, IStartupStepObserver, the hosted workers — would each
    // double, and the order resolver then refuses the duplicate step names inside a
    // BackgroundService, where the default StopHost behavior takes the host down.
    if (_isAlreadyRegistered(services)) {
      return services;
    }
    services.AddSingleton(WorkerPipelineRegistrationMarker.Instance);
    // #1738: Whizbang:Archive (read-through) and Whizbang:StreamLifecycle (the append-to-archived policy per stream type),
    // bound by hand and validated at host start.
    Whizbang.Core.Archival.ArchiveOptionsBinder.AddWhizbangArchiveOptions(services);
    // Every worker below takes its collaborators as required constructor parameters; the defaults
    // make a pipeline composed without AddWhizbang constructible (TryAdd, so AddWhizbang's own
    // call and the host's registrations are unaffected).
    services.TryAddWhizbangDefaults();

    // Establish the thread-pool reserve BEFORE registering the workers that will compete for it.
    // These workers run on the host's pool, so their burst of async database completions is what
    // starves the host's own request pipeline — including a liveness endpoint that does no I/O,
    // whose probe timeout then kills a pod that is merely busy, discarding the progress that
    // would have ended the burst. Raises only; never lowers.
    WorkerThreadPoolFloor.Apply();
    // #2251: the floor, the perspective drain width and the inbox dispatch fan-out are reported with their inputs.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Configuration.IDerivedSettingSource, WorkerDerivedSettings>(
      sp => new WorkerDerivedSettings(
        sp.GetRequiredService<IOptions<PerspectiveWorkerOptions>>(),
        sp.GetRequiredService<IOptions<InboxDispatchWorkerOptions>>(),
        sp.GetRequiredService<WorkCoordinatorGate>())));

    // Schema-ready gate — workers await this before issuing any SQL. The driver's
    // initializer (e.g., WhizbangDatabaseInitializerService) calls MarkReady after migrations
    // complete. Singleton because all workers + the initializer must observe the same instance.
    services.TryAddSingleton<ISchemaReadyGate, SchemaReadyGate>();

    // The read-model barrier (increment 6, option A): released when Migrate completes AND the
    // perspective startup scan has run — later than Migrate, earlier than Ready. Lens reads
    // refuse while it is closed; dispatch refuses on the schema gate alone.
    services.TryAddSingleton<IReadModelsReadyGate, ReadModelsReadyGate>();
    services.AddHostedService<ReadModelsReadyDriver>();

    // Managed-resource health: register the aggregator + the "schema" source over the gate. When a
    // consumer wires AddWhizbangManagedHealthChecks() the schema reports "migrating" (ready under the
    // default Lenient policy) during a startup migration instead of failing readiness.
    services.AddWhizbangManagedHealth();
    services.AddWhizbangHealthSource<Health.SchemaHealthSource>();
    services.AddWhizbangHealthSource<Health.WorkerHealthSource>();
    // A row a perspective could not read is remembered per perspective and stream: the worker
    // records into the registry, the source counts it. The rows themselves are parked in the
    // database, so this is what the process knows, not the state of the queue.
    services.TryAddSingleton<Whizbang.Core.Perspectives.StoredFormFailureRegistry>();
    services.AddWhizbangHealthSource<Health.StoredFormHealthSource>();
    // #3375: what waits for a version this service doesn't have, as the recovery worker last found it.
    services.TryAddSingleton<Health.WaitingForAVersionState>();
    services.AddWhizbangHealthSource<Health.WaitingForAVersionHealthSource>();

    // Transport managed-resource health: a REAL probe when a transport is registered — the driver's
    // ITransport.CheckConnectivityAsync (RabbitMQ IConnection.IsOpen / Service Bus !IsClosed) detects a
    // broker connection that dropped after init; RequiredWhenRunning, so a disconnected transport during a
    // migration is by-design. When there is no transport (single-service apps) it reports assumed-healthy.
    // One source either way — no duplication.
    services.AddSingleton<Health.IWhizbangHealthSource>(sp => {
      var lifecycle = sp.GetRequiredService<IWhizbangLifecycleState>();
      var transport = sp.GetService<Whizbang.Core.Transports.ITransport>();
      return transport is null
        ? Health.ConnectivityHealthSource.AssumedHealthy("transport", lifecycle)
        : Health.ConnectivityHealthSource.RequiredWhenRunning(
            "transport", transport.CheckConnectivityAsync, lifecycle, "transport broker unreachable");
    });

    // Offload managed-resource health: a REAL probe when an offload store is registered — the store's
    // IMessageBodyStore.CheckConnectivityAsync (a blob service round-trip, in-memory is always reachable) —
    // assumed-healthy when no offload is configured. RequiredWhenRunning, one source either way.
    services.AddSingleton<Health.IWhizbangHealthSource>(sp => {
      var lifecycle = sp.GetRequiredService<IWhizbangLifecycleState>();
      var store = sp.GetService<Whizbang.Core.Offloads.IMessageBodyStore>();
      return store is null
        ? Health.ConnectivityHealthSource.AssumedHealthy("offload", lifecycle)
        : Health.ConnectivityHealthSource.RequiredWhenRunning(
            "offload", store.CheckConnectivityAsync, lifecycle, "offload store unreachable");
    });

    // signal-bus: a REAL source over SignalBusLivenessState — the wire-route self-test verdict plus
    // the doorbell-liveness accounting. A failed loopback probe or a streak of work discovered by
    // poll with no doorbell reports Degraded (still serves, but every hop pays the poll interval).
    // Replaces the assumed-healthy placeholder that could never degrade (issue #505). The state is
    // TryAdd'd here too so this wiring works regardless of registration order with AddWhizbangSignalBus.
    services.TryAddSingleton<Signals.SignalBusLivenessState>();
    services.AddSingleton<Health.IWhizbangHealthSource>(sp =>
      new Health.SignalBusHealthSource(
        sp.GetRequiredService<Signals.SignalBusLivenessState>(),
        sp.GetRequiredService<IWhizbangLifecycleState>()));

    // Run-control (killswitch) plane + the driver that advances the lifecycle phase from the schema
    // gate (Migrating at startup, Ready once migrations complete), so any registered run-control
    // adapter is paused/resumed automatically. Inert when no adapters are registered.
    services.AddWhizbangRunControl();
    services.AddHostedService<LifecyclePhaseWorker>();
    // Each lifecycle transition is recorded on this instance's own row so peers and the status
    // surface can observe it: the standby handshake turns on states a peer can actually see. One
    // participant writes it (#1636), the startup stage one below, through the stage reporter.
    // The instance identity it records against. TryAdd keeps AddWhizbang's own
    // registration authoritative when both run, and makes this extension self-contained: a
    // pipeline composed without AddWhizbang used to leave the identity silently null rather
    // than failing, so instance state was recorded against no instance at all.
    services.TryAddSingleton<Observability.IServiceInstanceProvider>(sp =>
      new Observability.ServiceInstanceProvider(
        sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()));
    // The startup stage (#1636): one reporter owns it, logs each stage as "Stage X of 7" and records it on this
    // instance's row. The lifecycle moves it into Accept commands and Running (and Draining and Stopped on a
    // killswitch stop); the host's own lifecycle marks Preflight before anything starts, Draining before anything
    // stops, and Stopped after everything has; schema initialization reports Elect, Migrate, Converge and Coordinate.
    services.TryAddSingleton<Whizbang.Core.Startup.IStartupStageReporter>(sp => new Whizbang.Core.Startup.StartupStageReporter(
      sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetRequiredService<Observability.IServiceInstanceProvider>(),
      sp.GetServices<Whizbang.Core.Startup.IStartupStageObserver>(),
      sp.GetRequiredService<ILogger<Whizbang.Core.Startup.StartupStageReporter>>(),
      // Required, with the TryAdd default below: every write records the version this instance runs.
      sp.GetRequiredService<Observability.ILibraryVersionProvider>(),
      sp.GetService<TimeProvider>()));
    // The stage gate (#1636): what a worker registered to start at a stage waits on. It hears every stage the reporter
    // enters, and reads the schema-ready gate for every stage up to Coordinate, which that gate opening implies.
    services.TryAddSingleton(sp => new Whizbang.Core.Startup.StartupStageGate(sp.GetRequiredService<ISchemaReadyGate>()));
    services.TryAddSingleton<Whizbang.Core.Startup.IStartupStageGate>(sp => sp.GetRequiredService<Whizbang.Core.Startup.StartupStageGate>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStageObserver, Whizbang.Core.Startup.StartupStageGate>(
      sp => sp.GetRequiredService<Whizbang.Core.Startup.StartupStageGate>()));
    services.AddSingleton<IWhizbangRunControl>(sp =>
      new Whizbang.Core.Startup.StartupStageRunControl(sp.GetRequiredService<Whizbang.Core.Startup.IStartupStageReporter>()));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, Whizbang.Core.Startup.StartupStageHostLifecycle>());

    // Startup pipeline (increment 3 of the startup-pipeline proposal): declared steps, an order
    // resolved from their dependencies, and per-step outcome/duration/reason. The state is
    // registered as BOTH the queryable surface (IStartupPipelineState) and an observer — it
    // derives its answers from the same notifications every other observer gets, never
    // privileged. Migrate is the first framework behaviour to become a declared step: the
    // schema-ready gate is demoted from THE global barrier to that one step's completion
    // signal, and workers adopt WaitForAsync("Migrate") one declared dependency at a time.
    services.TryAddSingleton<Whizbang.Core.Startup.StartupPipelineState>();
    services.TryAddSingleton<Whizbang.Core.Startup.IStartupPipelineState>(
      sp => sp.GetRequiredService<Whizbang.Core.Startup.StartupPipelineState>());
    // Observers and steps are enumerable registrations: TryAddEnumerable keys them by
    // implementation type, so a repeat of the SAME observer or step is a no-op while two DIFFERENT
    // steps that share a name still reach the resolver's refusal, which is the case that check is for.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStepObserver, Whizbang.Core.Startup.StartupPipelineState>(
      sp => sp.GetRequiredService<Whizbang.Core.Startup.StartupPipelineState>()));
    services.TryAddSingleton<Whizbang.Core.Observability.StartupPipelineMetrics>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStepObserver, Whizbang.Core.Startup.LoggingStartupStepObserver>(sp =>
      new Whizbang.Core.Startup.LoggingStartupStepObserver(
        sp.GetLoggerOrNullLogger("Whizbang.Core.Startup.Pipeline"))));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStepObserver, Whizbang.Core.Startup.MetricsStartupStepObserver>(sp =>
      new Whizbang.Core.Startup.MetricsStartupStepObserver(
        sp.GetRequiredService<Whizbang.Core.Observability.StartupPipelineMetrics>())));
    // Assess (increment 9): where this instance stands — Migrate/Serve/StandDown — decided on
    // every instance before the migration barrier. StandDown reports as a failed blocking step:
    // fail-closed readiness IS not-ready-while-alive.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStep, Whizbang.Core.Startup.AssessStartupStep>(sp =>
      new Whizbang.Core.Startup.AssessStartupStep(
        // #1992: the step reports the one verdict the schema initializer acts on, read through the shared source.
        sp.GetRequiredService<Whizbang.Core.Startup.StartupAssessmentSource>(),
        sp.GetRequiredService<ILogger<Whizbang.Core.Startup.AssessStartupStep>>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStep, Whizbang.Core.Startup.MigrateStartupStep>(sp =>
      new Whizbang.Core.Startup.MigrateStartupStep(sp.GetRequiredService<ISchemaReadyGate>())));
    // #3375: before anything reads a message, the names other services gave this one's messages.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStep, Whizbang.Core.Startup.LearnedMessageNamesStartupStep>(sp =>
      new Whizbang.Core.Startup.LearnedMessageNamesStartupStep(sp.GetRequiredService<IServiceScopeFactory>())));
    // #3375: before it serves, which message contracts it has, for an older instance to compare with its own.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStep, Whizbang.Core.Startup.MessageContractsStartupStep>(sp =>
      new Whizbang.Core.Startup.MessageContractsStartupStep(sp.GetRequiredService<IServiceScopeFactory>())));
    // The post-ready table-rewrite step (increment 8): fleet-exclusive under the maintainer duty,
    // non-blocking with respect to Ready, deliberately unbounded. The runtime maintenance cycle
    // now only detects and records; this is where recorded rewrites actually run.
    // The rewrite itself sits behind ITableRewriter; the step runs the one of the selected strategy.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<ITableRewriter, VacuumFullTableRewriter>(sp =>
      new VacuumFullTableRewriter(sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>())));
    // pg_repack (#1753): run in process by the maintainer-duty holder, or left to an external job. In process its
    // client is a probed prerequisite; a host that does not use it starts no process, not even to probe.
    services.TryAddSingleton<Whizbang.Core.Processes.IExternalProcessRunner, Whizbang.Core.Processes.ExternalProcessRunner>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<ITableRewriter, PgRepackTableRewriter>(sp =>
      new PgRepackTableRewriter(
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetRequiredService<Whizbang.Core.Processes.IExternalProcessRunner>(),
        sp.GetService<Whizbang.Core.Capabilities.ICapabilityRegistry>(),
        sp.GetRequiredService<ILogger<PgRepackTableRewriter>>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Capabilities.ICapabilityProvider, PgRepackClientCapabilityProvider>(sp =>
      new PgRepackClientCapabilityProvider(
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetRequiredService<Whizbang.Core.Processes.IExternalProcessRunner>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Capabilities.ICapabilityRequirementSource, PgRepackClientRequirementSource>(sp =>
      new PgRepackClientRequirementSource(sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>())));
    // The online strategy: pg_squeeze, run from the maintenance cycle within a byte budget when TableRewriteStrategy is
    // PgSqueeze (the step does nothing, not even a scan, for any other strategy).
    services.TryAddEnumerable(ServiceDescriptor.Singleton<ITableRewriter, PgSqueezeTableRewriter>(sp =>
      new PgSqueezeTableRewriter(sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>())));
    // #2301: the last online choice under TableRewriteStrategy = Online, a blue-green rebuild of a perspective table.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<ITableRewriter, BlueGreenTableRewriter>(sp =>
      new BlueGreenTableRewriter(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<ILogger<BlueGreenTableRewriter>>())));
    // #3442: the indexes an earlier squeeze left with blank entries are repaired, ahead of the online rewrite.
    // <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IMaintenanceStep, DamagedIndexRepairStep>(sp =>
      new DamagedIndexRepairStep(
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetRequiredService<ILogger<DamagedIndexRepairStep>>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IMaintenanceStep, OnlineTableRewriteStep>(sp =>
      new OnlineTableRewriteStep(
        sp.GetServices<ITableRewriter>(),
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetService<Whizbang.Core.Capabilities.ICapabilityRegistry>(),
        sp.GetRequiredService<ILogger<OnlineTableRewriteStep>>())));
    // #3358: the table a blue-green rebuild replaced is dropped once its retention has passed.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IMaintenanceStep, KeptPerspectiveTableStep>(sp =>
      new KeptPerspectiveTableStep(
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetRequiredService<ILogger<KeptPerspectiveTableStep>>())));
    // #2314: rows purged before purge markers existed get their marker where the generator proves the purge.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IMaintenanceStep, PurgeMarkerBackfillStep>(sp =>
      new PurgeMarkerBackfillStep(sp.GetRequiredService<ILogger<PurgeMarkerBackfillStep>>())));
    // #1746: bloated indexes on the queue tables that churn to empty are rebuilt concurrently, one per cycle, fleet-once.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IMaintenanceStep, QueueIndexReindexStep>(sp =>
      new QueueIndexReindexStep(
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetRequiredService<ILogger<QueueIndexReindexStep>>(),
        sp.GetService<TimeProvider>())));
    // The strategy is resolved from TableRewriteStrategy and AllowTableRewrite at each run. A capability registry,
    // registered only with the Capabilities step (AddWhizbangCapabilities), tells it whether pg_squeeze is usable.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStep, Whizbang.Core.Startup.TableRewriteStartupStep>(sp =>
      new Whizbang.Core.Startup.TableRewriteStartupStep(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetServices<ITableRewriter>(),
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetService<Whizbang.Core.Capabilities.ICapabilityRegistry>(),
        sp.GetRequiredService<ILogger<Whizbang.Core.Startup.TableRewriteStartupStep>>())));
    // The work tables are vacuumed when an instance acquires the maintainer duty, never merely because
    // it started (#1351). The holder loop runs it; without role assignment nothing acquires the duty.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IDutyAcquisitionHandler, WorkTableVacuumOnAcquisition>(sp =>
      new WorkTableVacuumOnAcquisition(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<IOptions<MaintenanceWorkerOptions>>(),
        sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
        sp.GetRequiredService<ILogger<WorkTableVacuumOnAcquisition>>())));
    services.TryAddSingleton(sp => new Whizbang.Core.Startup.StartupPipelineRunner(
      [.. sp.GetServices<Whizbang.Core.Startup.IStartupStep>()],
      [.. sp.GetServices<Whizbang.Core.Startup.IStartupStepObserver>()],
      // The storage driver supplies the elector; the null default reports IsConfigured false and a
      // duty degrades to a shared capability — survivable only because the framework's exclusive
      // steps are individually idempotent and separately guarded.
      sp.GetRequiredService<Whizbang.Core.Startup.IDutyElector>(),
      // The null default owes nothing; with role assignment a skipped duty step is owed to the holder.
      sp.GetRequiredService<Whizbang.Core.Startup.IPendingDutyWorkStore>()));
    services.TryAddSingleton<Whizbang.Core.Startup.StartupPipelineWorker>();
    services.AddHostedService(sp => sp.GetRequiredService<Whizbang.Core.Startup.StartupPipelineWorker>());

    // Ready as a composite (increment 4): the terminal signal, on the one seam that means
    // "after everything" — IHostedLifecycleService.StartedAsync runs once every StartAsync has
    // returned. It waits for the blocking steps to drain, then for every registered readiness
    // contributor (transport subscription readiness among them), and only then marks the signal.
    // Fail-closed: a failed blocking step keeps the pipeline's readiness pending forever, so the
    // signal never fires and the instance never reports itself fully up.
    services.TryAddSingleton<Whizbang.Core.Startup.StartupReadySignal>();
    services.TryAddSingleton<Whizbang.Core.Startup.IStartupReadySignal>(
      sp => sp.GetRequiredService<Whizbang.Core.Startup.StartupReadySignal>());
    // The "startup" health component: probes report the current step and its progress, so "why is
    // this pod not ready" is answerable from the health surface without reading logs.
    services.AddSingleton<Health.IWhizbangHealthSource>(sp => new Health.StartupPipelineHealthSource(
      sp.GetRequiredService<Whizbang.Core.Startup.IStartupPipelineState>(),
      sp.GetRequiredService<Whizbang.Core.Startup.IStartupReadySignal>(),
      sp.GetRequiredService<Whizbang.Core.Startup.IStartupStageReporter>()));
    services.TryAddSingleton(sp => new Whizbang.Core.Startup.StartupReadyService(
      sp.GetRequiredService<Whizbang.Core.Startup.IStartupPipelineState>(),
      sp.GetRequiredService<Whizbang.Core.Startup.StartupReadySignal>(),
      [.. sp.GetServices<Whizbang.Core.Startup.IStartupReadinessContributor>()],
      sp.GetRequiredService<ILogger<Whizbang.Core.Startup.StartupReadyService>>(),
      sp.GetRequiredService<TimeProvider>()));
    services.AddHostedService(sp => sp.GetRequiredService<Whizbang.Core.Startup.StartupReadyService>());

    // The standby handshake (increment 9): the watcher is the peer side — it drains and holds on
    // a newer instance's request, posts StandingBy for the migrator to observe, and carries the
    // runtime verdict (an instance becomes obsolete the moment a newer peer migrates underneath
    // it). StandbyHandshake is the migrator side, consumed when a breaking migration runs.
    // #1014: the process-wide options classes bind from configuration (Whizbang:StandbyWatcher,
    // Whizbang:Redelivery, Whizbang:Perspectives:* and the rest). This also registers the bound
    // StandbyWatcherOptions instance the watcher below resolves.
    Whizbang.Core.Configuration.ProcessWideOptionsBinding.AddProcessWideOptionsBinding(services);
    // Hosted to start when the schema-ready gate opens (#1636), as it always has: it watches the fleet while this
    // instance is alive and not yet eligible for work.
    services.AddWhizbangWorkerAtSchemaReady(sp => new Whizbang.Core.Startup.StandbyWatcher(
      sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetRequiredService<IWhizbangRunController>(),
      sp.GetRequiredService<IWhizbangInstanceExit>(),
      sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
      sp.GetRequiredService<Whizbang.Core.Observability.ILibraryVersionProvider>(),
      sp.GetRequiredService<Whizbang.Core.Startup.IStartupAssessor>(),
      sp.GetRequiredService<ILogger<Whizbang.Core.Startup.StandbyWatcher>>(),
      sp.GetRequiredService<TimeProvider>(),
      sp.GetService<Whizbang.Core.Startup.StartupPipelineRunner>(),
      sp.GetService<Whizbang.Core.Startup.StandbyWatcherOptions>()) {
      // #2022: the cluster-wide stand-down. A newer version online (and an instance that died or left) asks the verdict
      // again at once; once serving, a newer instance announces itself to the older ones online.
      Signals = sp.GetService<Whizbang.Core.Signals.ISignalBus>(),
      OnlineVersions = sp.GetService<Whizbang.Core.Versioning.IOnlineVersionReader>(),
      ApplicationVersion = sp.GetService<Whizbang.Core.Versioning.IApplicationVersionProvider>(),
      Lifecycle = sp.GetService<IWhizbangLifecycleState>(),
      Stages = sp.GetService<Whizbang.Core.Startup.IStartupStageReporter>(),
    });

    // Register each worker type as a singleton so the channel-surface registrations
    // can resolve the SAME instance the hosted-service collection runs.
    // This avoids a circular DI deadlock: if we resolved the channel via
    // sp.GetServices<IHostedService>() and any other hosted service depended on
    // a channel surface, IHostedService resolution would recurse on itself.
    // The heartbeat carries this instance's lifecycle phase and library version to the registry.
    // Run control (registered above) supplies the phase; the version defaults to this assembly's
    // informational version unless a driver registered the package version first.
    services.TryAddSingleton<Whizbang.Core.Observability.ILibraryVersionProvider>(static _ =>
      new Whizbang.Core.Observability.LibraryVersionProvider(
        Whizbang.Core.Observability.AssemblyVersionText.Of(typeof(HeartbeatWorker).Assembly)));
    // #2027: the application version beside the library version, resolved once per process.
    Whizbang.Core.Versioning.ApplicationVersionRegistration.TryAddWhizbangApplicationVersion(services);
    services.TryAddSingleton<HeartbeatWorker>();
    // #2126: the exit path reads when the last beat was accepted, from the heartbeat itself.
    services.TryAddSingleton<ILastAcceptedHeartbeat>(sp => sp.GetRequiredService<HeartbeatWorker>());
    // The claim window's churn signal lives here: the claim returns stream ids and never sees a
    // row's attempt count, so the inbox drain reports what it fetched. Idempotent with the
    // registration in AddWhizbang; present here so a host wiring only the worker pipeline still
    // gets an adapting window rather than one frozen at its start value.
    services.TryAddSingleton<ClaimChurnFeedback>();

    // Housekeeping arbitration. The heavy maintenance sweep runs on a fixed timer and takes locks
    // the completion path also needs, so a sweep landing mid-drain queues every worker's commit
    // behind it — throughput collapses until it finishes, then recovers in a burst. This gates the
    // sweep on SERVICE-wide settledness and keeps it from overlapping integrity work.
    //
    // Registered unconditionally and consumed as OPTIONAL, so a host that constructs the worker
    // directly still starts — it simply keeps the ungated behavior it has today.
    AddHousekeepingCoordinatorCore(services);
    services.TryAddSingleton<ClaimWorker>();
    // #2045: the run-control path releases the claim worker's leased, unstarted streams once nothing is in hand.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IReleasesHeldWork, ClaimWorker>(sp => sp.GetRequiredService<ClaimWorker>()));
    // Turnkey: PerspectiveWorker is core pipeline, not a per-assembly generated registration.
    // The generated AddPerspectiveRunners() also TryAdd-registers it for back-compat (both
    // sides dedupe: TryAddSingleton by service type, AddHostedService by implementation type
    // via TryAddEnumerable), but the core registration is the one that survives multi-assembly
    // hosts whose generated registration callbacks get stripped — the silent
    // worker-never-starts signature. Without a runner registry the worker parks with a
    // structured warning, so perspective-less services host it harmlessly.
    services.TryAddSingleton<PerspectiveWorker>();
    // #2557: the old owner's side of a handover. It hands a partition over once no participant works a stream of it,
    // after every participant saves what it holds there: the drains' in-flight streams, and the perspective worker's
    // write-behind models. One tenure ledger per process says each stream's partition (#2556).
    services.TryAddSingleton(_ => new Whizbang.Core.Messaging.PartitionTenures());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IPartitionHandoverParticipant, DrainChannelsHandoverParticipant>(sp =>
      new DrainChannelsHandoverParticipant(
        sp.GetRequiredService<Whizbang.Core.Messaging.IOutboxDrainChannel>(),
        sp.GetRequiredService<Whizbang.Core.Messaging.IInboxDrainChannel>(),
        sp.GetRequiredService<Whizbang.Core.Messaging.IPerspectiveDrainChannel>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IPartitionHandoverParticipant, PerspectiveWorker>(sp => sp.GetRequiredService<PerspectiveWorker>()));
    // The participants are resolved on the first pass that hands a partition over, not when the worker is built: a
    // host that never owns by map never builds the perspective worker on its account.
    // #2925: it asks when the assigner publishes, on the host's signal bus, and otherwise only on the backstop.
    services.TryAddSingleton(sp => {
      var assigner = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PartitionAssignerOptions>>().Value;
      return new PartitionHandoverWorker(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
        sp.GetRequiredService<Whizbang.Core.Messaging.PartitionTenures>(),
        _handoverParticipants(sp),
        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PartitionHandoverWorker>>(),
        new PartitionHandoverWorkerSettings {
          Landed = sp.GetService<IQueuedWritesLandedSignal>(),
          Stages = sp.GetService<Whizbang.Core.Startup.IStartupStageGate>(),
          Time = sp.GetService<TimeProvider>(),
          LeaveBudget = assigner.HandoverDeadline,
          Signals = sp.GetService<Whizbang.Core.Signals.ISignalBus>(),
          Backstop = assigner.HandoverBackstop,
        });
    });
    // #2557 graceful leave: a stopping instance hands its partitions over after finishing its work in hand, before it
    // releases its roles and deregisters.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.RunControl.IReleasesHeldWork, PartitionHandoverWorker>(
      sp => sp.GetRequiredService<PartitionHandoverWorker>()));
    // #2246: the flush policy of set-based perspective writes, registered where the worker is so a service that
    // registers nothing gets it; TryAdd, so a service's own policy wins. The state source and the write sink need a
    // DbContext and are registered by the storage driver.
    services.TryAddSingleton<Whizbang.Core.Perspectives.IApplyBatchStrategy, Whizbang.Core.Perspectives.FlushEveryBatchStrategy>();
    services.TryAddSingleton<OutboxCompletionFlushWorker>();
    services.TryAddSingleton<PerspectiveCompletionFlushWorker>();
    services.TryAddSingleton<FailureFlushWorker>();
    services.TryAddSingleton<LeaseRenewalWorker>();
    services.TryAddSingleton<InboxHandlerWorker>();
    services.TryAddSingleton<MaintenanceWorker>();
    // Tag-bound coalescing shipper. Registered unconditionally like every worker — bindings
    // finalize after AddWhizbang (e.g. EnableAudit registers the built-in audit binding later
    // in composition), so the "no coalesce binding" decision lives in ExecuteAsync, which
    // parks without ever touching the coordinator. Explicit factory: the resolver and
    // TimeProvider are optional dependencies.
    services.TryAddSingleton(sp => new CoalesceShipWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
      logger: sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CoalesceShipWorker>>(),
      compositeFactory: sp.GetRequiredService<Whizbang.Core.Minting.ICompositeFactory>(),
      coalesceResolver: sp.GetService<Whizbang.Core.Tags.CoalesceGroupResolver>(),
      timeProvider: sp.GetService<TimeProvider>(),
      runPermit: sp.GetRequiredService<WhizbangRunPermit>()));
    // WhizbangMetrics normally rides AddWhizbang; the TryAdd keeps a standalone pipeline
    // registration constructable (the F2-era lesson: extensions must be self-contained).
    services.TryAddSingleton<Whizbang.Core.Observability.WhizbangMetrics>();
    services.TryAddSingleton<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    // TURNKEY (#3164): the integrity health report in the logs, on by default; the maintainer's maintenance tick feeds it,
    // and a singleton keeps what it logged across ticks. Whizbang:StreamIntegrity:HealthLog:Enabled=false turns it off.
    // <docs>resilience/stream-integrity#integrity-health-report</docs>
    services.TryAddSingleton(sp => new Whizbang.Core.Observability.IntegrityHealthLog(
      sp.GetRequiredService<IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>(),
      sp.GetLoggerOrNullLogger<Whizbang.Core.Observability.IntegrityHealthLog>()));
    // TURNKEY (#3190): reports Degraded when any integrity pair has stayed pinned longer than
    // Whizbang:StreamIntegrity:HealthLog:DegradedAfter, reading the canonical StreamIntegrityMetrics reading.
    // <docs>resilience/stream-integrity#integrity-health-report</docs>
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Whizbang.Core.Health.IWhizbangHealthSource,
      Whizbang.Core.Health.IntegrityPinAgeHealthSource>());
    services.TryAddSingleton<Whizbang.Core.Observability.MaintenanceMetrics>();
    // TURNKEY (#3442): reports Degraded while an index a table rewrite damaged is not repaired.
    // <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Whizbang.Core.Health.IWhizbangHealthSource,
      Whizbang.Core.Health.DamagedIndexHealthSource>());
    services.TryAddSingleton<IntegrityCheckpointWorker>();
    services.TryAddSingleton<SubscriptionExpansionWorker>();
    services.TryAddSingleton<IntegrityAuditWorker>();
    services.TryAddSingleton<RepairDrainWorker>();
    // #2115: re-checks stale ledger rows on the maintainer, under the idle gate.
    services.TryAddSingleton<IntegrityLedgerRecheckWorker>();
    // #2092: walks each grown subscription's backfill in paced windows, on the maintainer under the idle gate.
    services.TryAddSingleton<SubscriptionBackfillWorker>();
    // #2008: re-attributes pre-origin history to its owners, on the maintainer under the idle gate.
    services.TryAddSingleton<OriginReattributionWorker>();
    services.TryAddSingleton<Whizbang.Core.Messaging.IntegrityOwnershipConflicts>();
    // #2001: integrity deliveries recorded on every instance are drained on the maintainer. The registry's
    // presence is what tells the deferring integrity receptors that something drains what they record.
    services.TryAddSingleton<Whizbang.Core.Messaging.IntegrityDeliveryRegistry>();
    services.TryAddSingleton<IntegrityDeliveryWorker>();
    // #80-D: the audit worker doubles as the sweep runner (the scheduled occurrence's receptor
    // resolves it); the state object is how the driver's cron scheduler stands the counter down.
    services.TryAddSingleton<IIntegritySweepRunner>(sp => sp.GetRequiredService<IntegrityAuditWorker>());
    services.TryAddSingleton<IntegritySweepScheduleState>();
    services.TryAddSingleton<Whizbang.Core.Messaging.IntegrityGapTracker>();
    // #3215: counts the integrity messages that could not be made to fit the transport, for the health report.
    services.TryAddSingleton<Whizbang.Core.Messaging.IntegrityWireHealth>();
    // #2362: this service's eligibility rules, from the generated catalog and the stream lifecycle settings, and the pair
    // guard every integrity receptor asks before comparing, repairing or redelivering.
    services.TryAddSingleton<Whizbang.Core.Messaging.IRuleFingerprintSource>(sp => new Whizbang.Core.Messaging.CatalogRuleFingerprintSource(
      sp.GetService<Whizbang.Core.IMessageTypeCatalog>() ?? Whizbang.Core.NullMessageTypeCatalog.Instance,
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Archival.StreamLifecycleOptions>>(),
      // #2329: a retired type's rule comes from configuration, since the application deleted its class.
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.RetiredEventTypesOptions>>()));
    services.TryAddSingleton(sp => new Whizbang.Core.Messaging.IntegrityPairGuard(
      sp.GetRequiredService<Whizbang.Core.Messaging.IRuleFingerprintSource>(),
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>(),
      sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Messaging.IntegrityPairGuard>>(),
      sp.GetService<TimeProvider>(),
      sp.GetService<Whizbang.Core.Observability.WhizbangMetrics>()));
    services.TryAddSingleton<Whizbang.Core.Messaging.IntegrityRepairLedger>();
    services.TryAddSingleton<OutboxPublishWorker>();
    services.TryAddSingleton<InboxDispatchWorker>();
    services.TryAddSingleton<OutboxDrainWorker>();
    services.TryAddSingleton<Whizbang.Core.Observability.SequenceHoldMetrics>();
    services.TryAddSingleton(sp => new Whizbang.Core.Observability.SequenceHoldWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
      sp.GetService<Whizbang.Core.Configuration.WhizbangCoreOptions>() ?? new Whizbang.Core.Configuration.WhizbangCoreOptions(),
      sp.GetRequiredService<Whizbang.Core.Observability.SequenceHoldMetrics>(),
      sp.GetRequiredService<ILogger<Whizbang.Core.Observability.SequenceHoldWorker>>(),
      sp.GetService<TimeProvider>()));
    services.TryAddSingleton<InboxDrainWorker>();
    services.TryAddSingleton<DeadLetterRecoveryWorker>();
    services.TryAddSingleton<TransportDeadLetterDrainWorker>();
    // TURNKEY (#3290): on-demand runs of the maintenance cycle, the integrity checks and the other timed workers, claimed
    // on the duty holder's maintenance tick; inert until a storage driver registers the run request store.
    // <docs>operations/infrastructure/run-on-demand</docs>
    Whizbang.Core.RunRequests.RunRequestServiceCollectionExtensions.AddWhizbangRunRequests(services);
    // Type-definition fingerprint reconciler (F-4): detect-by-default, act-by-opt-in. Inert without a
    // catalog (GetService returns null) or without the fingerprint tables (coordinator defaults no-op).
    services.AddOptions<Whizbang.Core.Configuration.EphemeralOptions>().ValidateOnStart();
    // #1487: the ephemeral retention settings publish to wh_settings; a negative one is rejected at host start.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      IValidateOptions<Whizbang.Core.Configuration.EphemeralOptions>, Whizbang.Core.Configuration.EphemeralOptionsValidator>());
    // #2322: how much of the historical metadata conversion one maintenance cycle does.
    services.AddOptions<Whizbang.Core.Configuration.MetadataHistoryConversionOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      IValidateOptions<Whizbang.Core.Configuration.MetadataHistoryConversionOptions>,
      Whizbang.Core.Configuration.MetadataHistoryConversionOptionsValidator>());
    // Perspective row retention (operator rung of the override ladder): the options are applied
    // to the TTL registry at startup so a TTL can be retuned — or retention switched off — per
    // environment without a redeploy. Registered as a hosted configurator; inert on defaults.
    services.AddOptions<Whizbang.Core.Configuration.PerspectiveRowRetentionOptions>();
    services.TryAddSingleton<Whizbang.Core.Perspectives.PerspectiveRowRetentionConfigurator>();
    services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
      sp => sp.GetRequiredService<Whizbang.Core.Perspectives.PerspectiveRowRetentionConfigurator>());
    // #1739: the configured policies for rows of archived streams, applied to the registry the generated runners' missing-row
    // probe reads, the same way. Inert when nothing is configured.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Microsoft.Extensions.Hosting.IHostedService, Whizbang.Core.Archival.ArchivedStreamRowsConfigurator>());
    // Schema-init behavior (blocking by default; opt-in non-blocking + optional migration timeout).
    services.AddOptions<SchemaInitializationOptions>();
    // #2915: a retry ceiling below the retry delay is refused when the options are first read.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SchemaInitializationOptions>, SchemaInitializationOptionsValidator>());
    services.TryAddSingleton(TimeProvider.System);
    services.TryAddSingleton(sp => new Whizbang.Core.Fingerprint.TypeDefinitionReconciler(
      sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Configuration.EphemeralOptions>>(),
      sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Fingerprint.TypeDefinitionReconciler>>(),
      sp.GetRequiredService<Whizbang.Core.IMessageTypeCatalog>()));
    services.TryAddSingleton<Whizbang.Core.Fingerprint.TypeDefinitionReconcilerHostedService>();
    // A1 prefix truncate (StreamPrefixTruncator): fires the E2 destruction hook around a Sourced-stream truncate.
    // The hook is required; the shipped default proceeds and observes nothing, which is what an
    // unregistered hook used to do. TryAdd lets an application's own hook win.
    services.TryAddSingleton<Whizbang.Core.Lifecycle.IDestructionHook,
      Whizbang.Core.Lifecycle.NoOpDestructionHook>();
    services.TryAddSingleton<Whizbang.Core.Lifecycle.IStreamPrefixTruncator>(sp => new Whizbang.Core.Lifecycle.StreamPrefixTruncator(
      sp.GetRequiredService<Whizbang.Core.Messaging.IWorkCoordinator>(),
      sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Lifecycle.StreamPrefixTruncator>>(),
      sp.GetRequiredService<Whizbang.Core.Lifecycle.IDestructionHook>(),
      sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
      // An archiving truncate writes through the archive store the driver registers (WS-3 S7); none registered keeps
      // the coordinator's own copy into wh_event_archive.
      sp.GetService<Whizbang.Core.Archival.IArchiveStore>()));
    // E3 Tier-2 compaction (StreamCompactor): folds a state-based stream to a permanent Compacted origin,
    // reusing the snapshot store + event store + the A1 prefix truncator. On-demand, like IStreamPrefixTruncator.
    services.TryAddSingleton<Whizbang.Core.Perspectives.IStreamCompactor>(sp => new Whizbang.Core.Perspectives.StreamCompactor(
      sp.GetRequiredService<Whizbang.Core.Perspectives.IPerspectiveSnapshotStore>(),
      sp.GetRequiredService<Whizbang.Core.Messaging.IWorkCoordinator>(),
      sp.GetRequiredService<Whizbang.Core.Messaging.IEventStore>(),
      sp.GetRequiredService<Whizbang.Core.Lifecycle.IStreamPrefixTruncator>(),
      sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Perspectives.StreamCompactor>>()));
    services.TryAddSingleton<IGenerationProvider, DefaultGenerationProvider>();
    services.TryAddSingleton<IDeadLetterRecoveryPolicy, DefaultDeadLetterRecoveryPolicy>();
    services.TryAddSingleton<Whizbang.Core.Observability.DeadLetterMetrics>();
    // Process-wide TaskScheduler.UnobservedTaskException + (optional)
    // AppDomain.FirstChanceException subscription. Without this, exceptions raised on
    // fire-and-forget Tasks after their registered catch handler completes silently vanish
    // at GC time — see UnobservedExceptionDiagnostics for the production forensic investigation that drove this.
    services.TryAddSingleton<Whizbang.Core.Observability.UnobservedExceptionDiagnostics>();
    services.AddOptions<Whizbang.Core.Observability.UnobservedExceptionDiagnosticsOptions>();

    // Phase H step 7 slice 7: cooldown cache for the perspective drainer's short-circuit gate.
    // Singleton — PerspectiveWorker reads/writes it; the sweep worker periodically evicts.
    services.TryAddSingleton(sp => {
      var opts = sp.GetRequiredService<IOptions<RecentlyProcessedEventCacheOptions>>().Value;
      var time = sp.GetRequiredService<ITimeProvider>();
      return new RecentlyProcessedEventCache(
        timeProvider: time,
        ttl: TimeSpan.FromMinutes(Math.Max(1, opts.TtlMinutes)),
        maxEntries: Math.Max(1, opts.MaxEntries));
    });
    services.TryAddSingleton<RecentlyProcessedEventCacheSweepWorker>();

    // Slice 15 of pump-then-process.md: per-instance bounded LRU cache for deserialized inbox
    // payloads. Holds the parsed object across the four lifecycle stages of one dispatch AND
    // across transport redelivery / lease re-claim within the configured TTL. Singleton —
    // InboxDispatchWorker reads/writes; cache is a passive structure.
    services.TryAddSingleton(sp => {
      var opts = sp.GetRequiredService<IOptions<InboxDeserializeCacheOptions>>().Value;
      var time = sp.GetRequiredService<ITimeProvider>();
      return new InboxDeserializeCache(
        timeProvider: time,
        ttl: TimeSpan.FromMinutes(Math.Max(1, opts.TtlMinutes)),
        maxEntries: Math.Max(1, opts.MaxEntries),
        maxBytes: Math.Max(1, opts.MaxBytes));
    });

    // Phase H step 9 slice 7: lease-tied cancellation infrastructure. LeaseRegistry is the
    // singleton handle store; dispatch workers Register at claim, LeaseRenewalWorker looks up
    // by (category, work_id) when extending DB leases so the in-process CT deadline tracks the
    // SQL lease until the MaxRenewalsPerWork cap is hit.
    services.TryAddSingleton<LeaseRegistry>();
    services.TryAddSingleton(TimeProvider.System);

    // Slice 4 of zero-idle-polling: single in-process idle-activity tracker +
    // registry-driven backup-tick coordinator. The tracker is shared across
    // every event source that proves the pod is doing real work; the
    // coordinator reads it on each loop iteration to decide between ASLEEP
    // (no DB calls) and POLLING (registered backstop ticks).
    services.AddOptions<BackupTickCoordinatorOptions>();
    services.TryAddSingleton<IIdleActivityTracker, IdleActivityTracker>();
    services.TryAddSingleton<IBackupTickRegistry, BackupTickRegistry>();
    services.TryAddSingleton<BackupTickCoordinator>();

    // Slice 4 of pump-then-process.md: source-generated receptor registry adapter. The
    // InboxDispatchWorker uses this to skip lifecycle deserialize for cross-service events
    // that the local service has no receptor for. Registered as a singleton — adapter is
    // stateless and just forwards to the static generated lookup.

    // Message-discard policy: shared "should this message be skipped?" decision used by
    // the transport-receive, inbox-dispatch, and outbox-publish gates. Owns the structured
    // log level + OTel counter so all three gates emit consistent telemetry. The Meter is
    // dedicated to this concern so dashboards can scrape it without picking up unrelated
    // transport metrics. See <see cref="Whizbang.Core.Routing.MessageDiscardPolicy"/>.
#pragma warning disable CA2000 // The Meter is held by the singleton policy for the host's lifetime.
    services.TryAddSingleton<IMessageDiscardPolicy>(sp => new MessageDiscardPolicy(
      sp.GetRequiredService<IReceptorRegistryQuery>(),
      sp.GetRequiredService<ILogger<MessageDiscardPolicy>>(),
      new System.Diagnostics.Metrics.Meter(MessageDiscardPolicy.METER_NAME),
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Routing.RoutingOptions>>(),
      sp.GetRequiredService<IEventMarkerResolver>(),
      // #2329: a retired type is turned away at receive, so it is never stored again and integrity never compares it.
      retired: sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.RetiredEventTypesOptions>>(),
      catalog: sp.GetRequiredService<IMessageTypeCatalog>(),
      // #2854: this host's tag hooks, so a type it uses only through a tag hook (a tag declared in a shared contracts
      // assembly) is kept at the receive boundary, as the excluded-event-types check already counts it consumed.
      coreOptions: sp.GetService<Whizbang.Core.Configuration.WhizbangCoreOptions>()));

    // Poison detector (topology arc phase 8.5). Turnkey by construction: the valve it replaces —
    // the broker's MaxDeliveryCount, and every transport branch reading the same counter — cannot
    // fire on a session-enabled entity, because a lock lost to connection death does not increment
    // that counter. Registering the policy here is what makes BOTH transports execute ONE decision —
    // it stays an optional injected dependency at each consumption point, so a custom transport or
    // a test double that never resolves it is unaffected (the IMessageDiscardPolicy idiom).
    services.AddOptions<Whizbang.Core.Routing.PoisonMessageOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Microsoft.Extensions.Options.IPostConfigureOptions<Whizbang.Core.Routing.PoisonMessageOptions>,
      Whizbang.Core.Routing.PoisonMessageOptionsConfigurationBinder>(sp =>
        new Whizbang.Core.Routing.PoisonMessageOptionsConfigurationBinder(
          sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>())));
    // Control class (topology arc phase 9). Options only — the TTL half is turnkey (the mint reads
    // them), the sessionless + non-durable halves are opt-in migration steps consulted LIVE by the
    // inbox strategy and the receive boundary, so a rollback is a configuration edit, not a deploy.
    services.AddOptions<Whizbang.Core.Routing.ControlClassOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Microsoft.Extensions.Options.IPostConfigureOptions<Whizbang.Core.Routing.ControlClassOptions>,
      Whizbang.Core.Routing.ControlClassOptionsConfigurationBinder>(sp =>
        new Whizbang.Core.Routing.ControlClassOptionsConfigurationBinder(
          sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>())));

    // Backlog-age duty (topology arc phase 10): the observability half of the same lesson the
    // poison detector is the enforcement half of — a backlog that is HOSTAGE (deep, young,
    // draining) and one that is STUCK (shallow, ancient) look identical on a depth graph.
    // Registered unconditionally; inert until a transport contributes an IBacklogPeek.
    services.AddOptions<Whizbang.Core.Observability.BacklogAgeOptions>();
    services.TryAddSingleton<Whizbang.Core.Observability.BacklogAgeState>();
    services.TryAddSingleton<Whizbang.Core.Observability.BacklogAgeMetrics>();
    services.TryAddSingleton<Whizbang.Core.Observability.BacklogAgeWorker>();
    services.AddHostedService(sp => sp.GetRequiredService<Whizbang.Core.Observability.BacklogAgeWorker>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Whizbang.Core.Health.IWhizbangHealthSource,
      Whizbang.Core.Health.BacklogAgeHealthSource>());

    services.TryAddSingleton<Whizbang.Core.Routing.PoisonDetectionCapabilityState>();
    services.TryAddSingleton<Whizbang.Core.Routing.IPoisonMessageDetector>(sp =>
      new Whizbang.Core.Routing.PoisonMessageDetector(
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Routing.PoisonMessageOptions>>(),
        sp.GetRequiredService<ILogger<Whizbang.Core.Routing.PoisonMessageDetector>>(),
        new System.Diagnostics.Metrics.Meter(Whizbang.Core.Routing.PoisonMessageDetector.METER_NAME),
        sp.GetRequiredService<Whizbang.Core.Routing.PoisonDetectionCapabilityState>()));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Whizbang.Core.Health.IWhizbangHealthSource,
      Whizbang.Core.Health.PoisonDetectionHealthSource>());
#pragma warning restore CA2000

    // Hosted services — delegate to the singleton instance so DI hands the same one
    // to both the hosted-service collection and the channel-surface registrations.
    // Diagnostics warm-up runs BEFORE any worker so the TaskScheduler.UnobservedTaskException
    // + FirstChanceException subscriptions are in place before any fire-and-forget Task can
    // be spawned. Singleton construction is the side-effect we want — StartAsync just
    // resolves the singleton from DI and returns.
    services.AddHostedService<Whizbang.Core.Observability.UnobservedExceptionDiagnosticsWarmUp>();
    // Each worker is hosted with the point it starts at (#1636); none holds a gate of its own. The heartbeat starts at
    // registration (#2126): at Elect, right after Preflight registers the instance, so a starting instance is alive by
    // beats it really sends through a long Elect or Migrate while it is not yet eligible for work; the data plane starts
    // at Accept commands, once the instance's row records that it is eligible, so nothing claims, drains, flushes or
    // sweeps before then.
    services.AddWhizbangWorker(HeartbeatWorker.StartsAt, sp => sp.GetRequiredService<HeartbeatWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<ClaimWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<PerspectiveWorker>());
    // #2557: hands over the partitions this instance is moving away from, once their work is done.
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<PartitionHandoverWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<OutboxCompletionFlushWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<PerspectiveCompletionFlushWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<FailureFlushWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<LeaseRenewalWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<InboxHandlerWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<MaintenanceWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<CoalesceShipWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<IntegrityCheckpointWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<SubscriptionExpansionWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<IntegrityAuditWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<RepairDrainWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<IntegrityLedgerRecheckWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<SubscriptionBackfillWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<OriginReattributionWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<IntegrityDeliveryWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<OutboxPublishWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<InboxDispatchWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<OutboxDrainWorker>());
    // Sequence integrity (#2542): the age of the oldest outbox event this instance holds for its commit-order stamp.
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<Whizbang.Core.Observability.SequenceHoldWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<InboxDrainWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<DeadLetterRecoveryWorker>());
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<TransportDeadLetterDrainWorker>());
    services.AddHostedService(sp => sp.GetRequiredService<RecentlyProcessedEventCacheSweepWorker>());
    // The safety net for in-process tracker entries whose one removal path was not taken (#2228). In-process
    // state only, so it starts with the host; a tracker the host does not register is skipped.
    services.TryAddSingleton<Whizbang.Core.Lifecycle.ILifecycleCoordinator, Whizbang.Core.Lifecycle.LifecycleCoordinator>();
    services.TryAddSingleton<Whizbang.Core.Perspectives.Sync.ISyncEventTracker, Whizbang.Core.Perspectives.Sync.SyncEventTracker>();
    services.AddHostedService<InProcessTrackerSweepWorker>();
    services.AddWhizbangWorkerAtSchemaReady(sp => sp.GetRequiredService<Whizbang.Core.Fingerprint.TypeDefinitionReconcilerHostedService>());

    // Slice 4 of zero-idle-polling: register the coordinator as a hosted service
    // AND its touch-hook binder so the subscriptions wire up at startup. The
    // binder runs StartAsync once to subscribe Touch on ClaimWorker /
    // HeartbeatWorker / IWorkNotificationListener — no per-request work.
    services.AddWhizbangWorker(Whizbang.Core.Startup.StartupStage.AcceptingCommands, sp => sp.GetRequiredService<BackupTickCoordinator>());
    services.AddHostedService<IdleActivityTouchHookBinder>();
    services.AddHostedService<DefaultBackupTickRegistrar>();

    // Channel interfaces — singletons that delegate to the singleton worker.
    services.TryAddSingleton<IOutboxCompletionChannel>(sp => sp.GetRequiredService<OutboxCompletionFlushWorker>());
    services.TryAddSingleton<IPerspectiveCompletionChannel>(sp => sp.GetRequiredService<PerspectiveCompletionFlushWorker>());
    services.TryAddSingleton<IFailureChannel>(sp => sp.GetRequiredService<FailureFlushWorker>());
    services.TryAddSingleton<ILeaseRenewalChannel>(sp => sp.GetRequiredService<LeaseRenewalWorker>());
    services.TryAddSingleton<IInboxHandlerCommitChannel>(sp => sp.GetRequiredService<InboxHandlerWorker>());
    // #1899: when every queued work-table write has landed. Hosting a worker with its start point registers it as a
    // flusher when it reports queued writes, so a new flush worker is covered by being hosted; they are resolved on first
    // use, not here.
    services.TryAddSingleton<IQueuedWritesLandedSignal>(sp => new QueuedWritesLandedSignal(QueuedWritesLandedSignal.RegisteredIn(sp)));

    // Perspective work-distribution channel: ClaimWorker writes here, PerspectiveWorker reads.
    // Singleton so producer + consumer share the same Channel<T>.
    services.TryAddSingleton<Whizbang.Core.Messaging.IPerspectiveChannelWriter, Whizbang.Core.Messaging.PerspectiveChannelWriter>();

    // Drain-mode channel: stream IDs that claim_work flagged for batched (RunWithEventsAsync) processing.
    // #3218: a marker the drain neither refreshes nor clears lapses after Whizbang:Workers:Claim:InFlightDrainMaxAgeSeconds.
    services.TryAddSingleton<Whizbang.Core.Messaging.IPerspectiveDrainChannel>(
      sp => new Whizbang.Core.Messaging.PerspectiveDrainChannel(sp.GetService<TimeProvider>(), _inFlightDrainMaxAge(sp)));

    // Per-stream-id outbox/inbox drain channels: ClaimWorker writes stream_ids; OutboxDrainWorker /
    // InboxDrainWorker read them and call FetchOutboxBatchAsync / FetchInboxBatchAsync to pull
    // payloads on demand. Restores archive design where the poller does not carry full bodies.
    services.TryAddSingleton<Whizbang.Core.Messaging.IOutboxDrainChannel>(
      sp => new Whizbang.Core.Messaging.OutboxDrainChannel(sp.GetService<TimeProvider>(), _inFlightDrainMaxAge(sp)));
    services.TryAddSingleton<Whizbang.Core.Messaging.IInboxDrainChannel>(
      sp => new Whizbang.Core.Messaging.InboxDrainChannel(sp.GetService<TimeProvider>(), _inFlightDrainMaxAge(sp)));

    // NoOp notification listener by default — driver-specific extensions
    // (e.g., AddWhizbangPostgresNotifications) replace it with the real listener.
    services.TryAddSingleton<IWorkNotificationListener, NoOpWorkNotificationListener>();

    _addWorkCoordinatorGate(services);

    // AddOptions<T>() is idempotent (uses TryAdd internally for IOptions<T>).
    services.AddOptions<HeartbeatWorkerOptions>();
    // #3007: MinimumWorkShare outside (0, 0.5] fails at host start, naming its key.
    services.AddOptions<ClaimWorkerOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClaimWorkerOptions>, ClaimWorkerOptionsValidator>());
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<ClaimWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<ClaimWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:Claim"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddOptions<OutboxCompletionFlushWorkerOptions>();
    services.AddOptions<PerspectiveCompletionFlushWorkerOptions>();
    services.AddOptions<FailureFlushWorkerOptions>();
    services.AddOptions<LeaseRenewalWorkerOptions>();
    services.AddOptions<InboxHandlerWorkerOptions>();
    services.AddOptions<OutboxPublishWorkerOptions>();
    services.AddOptions<InboxDispatchWorkerOptions>();
    // Bound, not just registered: AddOptions<T>() alone leaves the object on code defaults,
    // which shipped a kill switch that bound to nothing — Whizbang__DeadLetterRecovery__Enabled=false
    // sat on production pods while recovery ran Enabled=true. Binding is turnkey (the section
    // names below are the documented operational keys) and degrades to code defaults when the
    // host registers no IConfiguration at all. The configuration binder source generator
    // intercepts these Bind calls, so no reflection reaches the AOT path.
    // #666: the integrity disable flags are only as real as this binding. The workers and
    // the checkpoint receptor all check the options; without a turnkey bind the class
    // resolved default-constructed (everything enabled) and configuration did nothing.
    // #1792: MaxRepairDrainBacklog below one would admit nothing to the repair drain; fail at host start.
    services.AddOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>, Whizbang.Core.Messaging.StreamIntegrityOptionsValidator>());
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Messaging.StreamIntegrityOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:StreamIntegrity"), options);
          // #2353: the old flat keys are aliases of the three sections for one release, and a section key wins over its
          // alias. The binder's property order would otherwise decide, so the sections are bound again, last.
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:StreamIntegrity:Sealing"), options.Sealing);
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:StreamIntegrity:SealRecheck"), options.SealRecheck);
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:StreamIntegrity:FullHistoryCompare"), options.FullHistoryCompare);
#pragma warning restore IL2026
        }
      });
    });
    // #1627: the scheduled received-stream re-sequence's options, bound from Whizbang:ReceivedStreamResequence and
    // validated at host start. The step itself is registered by the drivers that provide the re-sequence.
    Whizbang.Core.Messaging.ReceivedStreamResequenceOptions.AddTo(services);
    // #1029: the receive path warns when integrity is on but received events carry no origin.
    services.TryAddSingleton(sp => new ReceivedOriginStampMonitor(
        sp.GetRequiredService<IOptions<StreamIntegrityOptions>>(),
        sp.GetLoggerOrNullLogger<ReceivedOriginStampMonitor>(),
        sp.GetService<TimeProvider>()));

    // #646: every options class the turnkey pipeline registers is BOUND, concretely, so the
    // binder source generator intercepts each call (a generic helper would fall back to
    // reflection and break AOT). Sections follow the established Whizbang:Workers:<Name> /
    // Whizbang:<Area> conventions and are documented in the configuration reference.
    services.AddOptions<Whizbang.Core.Messaging.WorkCoordinatorOptions>();
    services.TryAddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Messaging.WorkCoordinatorOptions>>().Value);
    services.AddOptions<Whizbang.Core.Temporal.TemporalOptions>();
    services.AddOptions<Whizbang.Core.Workers.PerspectiveWorkerOptions>();
    services.AddOptions<Whizbang.Core.Messaging.OrderedStreamProcessorOptions>();
    services.AddOptions<Whizbang.Core.Configuration.WhizbangOptions>();
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Configuration.EphemeralOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Configuration.EphemeralOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Ephemeral"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Configuration.MetadataHistoryConversionOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Configuration.MetadataHistoryConversionOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:Maintenance:MetadataHistoryConversion"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Configuration.PerspectiveRowRetentionOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Configuration.PerspectiveRowRetentionOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:PerspectiveRowRetention"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.SchemaInitializationOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.SchemaInitializationOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:SchemaInitialization"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Observability.UnobservedExceptionDiagnosticsOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Observability.UnobservedExceptionDiagnosticsOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:UnobservedExceptionDiagnostics"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.BackupTickCoordinatorOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.BackupTickCoordinatorOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:BackupTick"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Observability.BacklogAgeOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Observability.BacklogAgeOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:BacklogAge"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.HeartbeatWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.HeartbeatWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:Heartbeat"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.OutboxCompletionFlushWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.OutboxCompletionFlushWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:OutboxCompletionFlush"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.PerspectiveCompletionFlushWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.PerspectiveCompletionFlushWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:PerspectiveCompletionFlush"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.FailureFlushWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.FailureFlushWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:FailureFlush"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.LeaseRenewalWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.LeaseRenewalWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:LeaseRenewal"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.InboxHandlerWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.InboxHandlerWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:InboxHandler"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.OutboxPublishWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.OutboxPublishWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:OutboxPublish"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.InboxDispatchWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.InboxDispatchWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:InboxDispatch"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.MaintenanceWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.MaintenanceWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:Maintenance"), options);
#pragma warning restore IL2026
        }
      });
    });
    // #2354: the resting period of operational records, read by the maintenance cycle's retention sweep.
    services.AddOptions<Whizbang.Core.Workers.OperationalRetentionOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<Whizbang.Core.Workers.OperationalRetentionOptions>, Whizbang.Core.Workers.OperationalRetentionOptionsValidator>());
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.OperationalRetentionOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.OperationalRetentionOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:OperationalRetention"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.OutboxDrainWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.OutboxDrainWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:OutboxDrain"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.InboxDrainWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.InboxDrainWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:InboxDrain"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.RecentlyProcessedEventCacheOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.RecentlyProcessedEventCacheOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:RecentlyProcessedEventCache"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.InboxDeserializeCacheOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.InboxDeserializeCacheOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:InboxDeserializeCache"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.LeaseHandleOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.LeaseHandleOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:LeaseHandle"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.SlidingWindowOutboxOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.SlidingWindowOutboxOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:OutboxBatch"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.CoalescingOutboxOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.CoalescingOutboxOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:CoalescingOutbox"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.SlidingWindowInboxOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.SlidingWindowInboxOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:InboxBatch"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Messaging.WorkCoordinatorOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Messaging.WorkCoordinatorOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:WorkCoordinator"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Temporal.TemporalOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Temporal.TemporalOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Temporal"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Workers.PerspectiveWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Workers.PerspectiveWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:Perspective"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Messaging.OrderedStreamProcessorOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Messaging.OrderedStreamProcessorOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:OrderedStreamProcessor"), options);
#pragma warning restore IL2026
        }
      });
    });
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Whizbang.Core.Configuration.WhizbangOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<Whizbang.Core.Configuration.WhizbangOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang"), options);
#pragma warning restore IL2026
        }
      });
    });

    services.AddOptions<DeadLetterRecoveryOptions>();
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<DeadLetterRecoveryOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<DeadLetterRecoveryOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          // The per-reason policies are positional records the generated binder cannot build from a
          // partial entry (it fails startup), so it is shown the section without them and they are
          // bound field by field afterwards.
          var recovery = configuration.GetSection("Whizbang:DeadLetterRecovery");
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            new Whizbang.Core.Configuration.ConfigurationSectionWithout(recovery, DeadLetterRecoveryPolicyBinder.SECTION), options);
#pragma warning restore IL2026
          DeadLetterRecoveryPolicyBinder.Bind(recovery, options);
        }
      });
    });
    services.AddOptions<TransportDeadLetterDrainWorkerOptions>();
    services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<TransportDeadLetterDrainWorkerOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new Microsoft.Extensions.Options.ConfigureOptions<TransportDeadLetterDrainWorkerOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:Workers:TransportDeadLetterDrain"), options);
#pragma warning restore IL2026
        }
      });
    });
    // #1487: a negative retention window would make every row of its table eligible at once, so the
    // Retention section is validated at host start rather than discovered in SQL.
    services.AddOptions<MaintenanceWorkerOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaintenanceWorkerOptions>, MaintenanceWorkerOptionsValidator>());
    services.AddOptions<OutboxDrainWorkerOptions>();
    services.AddOptions<InboxDrainWorkerOptions>();
    services.AddOptions<RecentlyProcessedEventCacheOptions>();
    services.AddOptions<InboxDeserializeCacheOptions>();
    services.AddOptions<LeaseHandleOptions>();
    services.AddOptions<SlidingWindowOutboxOptions>();
    services.AddOptions<CoalescingOutboxOptions>();
    services.AddOptions<SlidingWindowInboxOptions>();

    // Producer-side stream-affinity batcher — half B of pump-then-process. Singleton; the
    // flush callback resolves IWorkCoordinator from a fresh DI scope per batch so the
    // strategy itself can outlive any one request scope. Default is the sliding-window
    // batcher; override via the AddWhizbangOutboxStrategy generic extension — see
    // ImmediateOutboxBatchStrategy for the no-batching alternative.
    // #2220: one bound on what the outbox and inbox batchers hold in memory. A stored batch gives its room back through
    // the store callback, a failed one through the failure callback, so the room follows each message out of the buffer.
    _addBatchBuffer(services);
    services.TryAddSingleton<OutboxBulkFlushCallback>(sp =>
      sp.GetRequiredService<BatchBuffer>().ReleasingOnStore(_buildOutboxFlushCallback(sp)));
    // A batch the batcher cannot store is written to the dead-letter table, counted and reported to every
    // IOutboxFlushFailureObserver, never dropped (#1871).
    services.TryAddSingleton<OutboxFlushFailureCallback>(sp =>
      sp.GetRequiredService<BatchBuffer>().ReleasingOnFailure(sp.GetRequiredService<OutboxFlushFailureRecorder>().RecordAsync));
    services.TryAddSingleton(sp => new OutboxFlushFailureRecorder(
      sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetService<WorkCoordinatorGate>(),
      sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
      sp.GetRequiredService<IGenerationProvider>(),
      sp.GetService<Whizbang.Core.Observability.DeadLetterMetrics>(),
      sp.GetServices<IOutboxFlushFailureObserver>(),
      sp.GetRequiredService<ILogger<OutboxFlushFailureRecorder>>(),
      sp.GetRequiredService<DeadLetterLoggingOptions>()));
    services.TryAddSingleton<SlidingWindowOutboxBatchStrategy>(sp => new SlidingWindowOutboxBatchStrategy(
      flush: sp.GetRequiredService<OutboxBulkFlushCallback>(),
      logger: sp.GetRequiredService<ILogger<SlidingWindowOutboxBatchStrategy>>(),
      options: sp.GetRequiredService<IOptions<SlidingWindowOutboxOptions>>().Value,
      timeProvider: sp.GetService<TimeProvider>(),
      onFlushFailed: sp.GetRequiredService<OutboxFlushFailureCallback>(),
      metrics: sp.GetService<Whizbang.Core.Observability.WorkCoordinatorMetrics>()));
    // #2220 Part 2: the default coalesces writes from many streams into one flush, keeping each stream in order.
    services.TryAddSingleton<CoalescingOutboxBatchStrategy>(sp => new CoalescingOutboxBatchStrategy(
      flush: sp.GetRequiredService<OutboxBulkFlushCallback>(),
      logger: sp.GetRequiredService<ILogger<CoalescingOutboxBatchStrategy>>(),
      options: sp.GetRequiredService<IOptions<CoalescingOutboxOptions>>().Value,
      timeProvider: sp.GetService<TimeProvider>(),
      onFlushFailed: sp.GetRequiredService<OutboxFlushFailureCallback>(),
      metrics: sp.GetService<Whizbang.Core.Observability.WorkCoordinatorMetrics>()));
    services.TryAddSingleton<ImmediateOutboxBatchStrategy>(sp => new ImmediateOutboxBatchStrategy(
      flush: sp.GetRequiredService<OutboxBulkFlushCallback>()));
    services.TryAddSingleton<IOutboxBatchStrategy>(sp =>
      new BoundedOutboxBatchStrategy(sp.GetRequiredService<CoalescingOutboxBatchStrategy>(), sp.GetRequiredService<BatchBuffer>()));

    // Receive-boundary inbox batcher — half A of pump-then-process. Mirror of the outbox
    // registration above. Flush callback resolves IWorkCoordinator from a fresh DI scope
    // per batch and calls StoreInboxMessagesAsync. Default is the sliding-window batcher —
    // override via the AddWhizbangInboxStrategy generic extension for the immediate
    // passthrough or a custom implementation.
    services.TryAddSingleton<InboxBulkFlushCallback>(sp =>
      sp.GetRequiredService<BatchBuffer>().ReleasingOnStore(_buildInboxFlushCallback(sp)));
    // A batch the inbox batcher cannot store is written to the dead-letter table, counted and reported to every
    // IInboxFlushFailureObserver, never dropped (#1885).
    services.TryAddSingleton<InboxFlushFailureCallback>(sp =>
      sp.GetRequiredService<BatchBuffer>().ReleasingOnFailure(sp.GetRequiredService<InboxFlushFailureRecorder>().RecordAsync));
    services.TryAddSingleton(sp => new InboxFlushFailureRecorder(
      sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetService<WorkCoordinatorGate>(),
      sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
      sp.GetRequiredService<IGenerationProvider>(),
      sp.GetService<Whizbang.Core.Observability.DeadLetterMetrics>(),
      sp.GetServices<IInboxFlushFailureObserver>(),
      sp.GetRequiredService<ILogger<InboxFlushFailureRecorder>>(),
      sp.GetRequiredService<DeadLetterLoggingOptions>()));
    services.TryAddSingleton<SlidingWindowInboxBatchStrategy>(sp => new SlidingWindowInboxBatchStrategy(
      flush: sp.GetRequiredService<InboxBulkFlushCallback>(),
      logger: sp.GetRequiredService<ILogger<SlidingWindowInboxBatchStrategy>>(),
      options: sp.GetRequiredService<IOptions<SlidingWindowInboxOptions>>().Value,
      timeProvider: sp.GetService<TimeProvider>(),
      onFlushFailed: sp.GetRequiredService<InboxFlushFailureCallback>(),
      metrics: sp.GetService<Whizbang.Core.Observability.WorkCoordinatorMetrics>()));
    services.TryAddSingleton<ImmediateInboxBatchStrategy>(sp => new ImmediateInboxBatchStrategy(
      flush: sp.GetRequiredService<InboxBulkFlushCallback>()));
    services.TryAddSingleton<IInboxBatchStrategy>(sp =>
      new BoundedInboxBatchStrategy(sp.GetRequiredService<SlidingWindowInboxBatchStrategy>(), sp.GetRequiredService<BatchBuffer>()));
    // Both batchers flush while the host stops, after every hosted service and before the container is disposed:
    // flushed only at disposal, their last batch ran against a service provider that was already gone (#1333).
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, BatchStrategyShutdownFlush>());
    // The detached lifecycle stages the outbox flush starts; the shutdown flush waits for them before the container goes.
    services.TryAddSingleton<DetachedLifecycleWork>();

    return services;
  }

  /// <summary>
  /// The registration marker <see cref="AddWhizbangWorkers"/> leaves behind, so a second call can be
  /// recognized without auditing every descriptor. Registered as an instance — nothing to activate.
  /// </summary>
  private sealed class WorkerPipelineRegistrationMarker {
    public static readonly WorkerPipelineRegistrationMarker Instance = new();
  }

  private static bool _isAlreadyRegistered(IServiceCollection services) {
    foreach (var descriptor in services) {
      if (descriptor.ServiceType == typeof(WorkerPipelineRegistrationMarker)) {
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Replace the registered <see cref="IOutboxBatchStrategy"/> with the given type. Used for
  /// low-throughput tenants who opt to <see cref="ImmediateOutboxBatchStrategy"/> for
  /// strict-ordering / no-batching semantics, or for users plugging in a custom strategy.
  /// </summary>
  /// <remarks>
  /// The strategy is registered wrapped in <see cref="BoundedOutboxBatchStrategy"/>, so the process-wide bound on buffered
  /// messages applies to it too (#2220). A custom strategy flushes through the registered
  /// <see cref="OutboxBulkFlushCallback"/> and reports failures through the registered
  /// <see cref="OutboxFlushFailureCallback"/>: those give the room back.
  /// </remarks>
  /// <typeparam name="TStrategy">Strategy type. Must be DI-resolvable as a singleton.</typeparam>
  /// <param name="services">DI service collection.</param>
  /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
  public static IServiceCollection AddWhizbangOutboxStrategy<TStrategy>(this IServiceCollection services)
      where TStrategy : class, IOutboxBatchStrategy {
    ArgumentNullException.ThrowIfNull(services);
    var existing = services.FirstOrDefault(d => d.ServiceType == typeof(IOutboxBatchStrategy));
    if (existing is not null) {
      services.Remove(existing);
    }
    _addBatchBuffer(services);
    services.AddSingleton<IOutboxBatchStrategy>(sp =>
      new BoundedOutboxBatchStrategy(sp.GetRequiredService<TStrategy>(), sp.GetRequiredService<BatchBuffer>()));
    return services;
  }

  /// <summary>
  /// Replace the registered <see cref="IInboxBatchStrategy"/> with the given type. Mirror of
  /// <see cref="AddWhizbangOutboxStrategy{TStrategy}"/> — used to opt into
  /// <see cref="ImmediateInboxBatchStrategy"/> or a custom implementation.
  /// </summary>
  /// <remarks>
  /// The strategy is registered wrapped in <see cref="BoundedInboxBatchStrategy"/>, sharing the outbox's bound (#2220).
  /// </remarks>
  /// <typeparam name="TStrategy">Strategy type. Must be DI-resolvable as a singleton.</typeparam>
  /// <param name="services">DI service collection.</param>
  /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
  public static IServiceCollection AddWhizbangInboxStrategy<TStrategy>(this IServiceCollection services)
      where TStrategy : class, IInboxBatchStrategy {
    ArgumentNullException.ThrowIfNull(services);
    var existing = services.FirstOrDefault(d => d.ServiceType == typeof(IInboxBatchStrategy));
    if (existing is not null) {
      services.Remove(existing);
    }
    _addBatchBuffer(services);
    services.AddSingleton<IInboxBatchStrategy>(sp =>
      new BoundedInboxBatchStrategy(sp.GetRequiredService<TStrategy>(), sp.GetRequiredService<BatchBuffer>()));
    return services;
  }

  /// <summary>
  /// The batch buffer (#2220) and what it is built from: <c>Whizbang:BatchBuffer</c>, the process memory limit and the
  /// work coordinator gate's reserve. Its limits are a derived-setting source for the startup settings report. Every
  /// call after the first changes nothing.
  /// </summary>
  private static void _addBatchBuffer(IServiceCollection services) {
    services.AddOptions<BatchBufferOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<BatchBufferOptions>, ConfigureBatchBufferOptions>(
      sp => new ConfigureBatchBufferOptions(sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>())));
    services.TryAddSingleton(TimeProvider.System);
    services.TryAddSingleton(sp => {
      // AddWhizbangWorkers registers the gate (or keeps the consumer's), and the strategy overrides follow it.
      var gate = sp.GetRequiredService<WorkCoordinatorGate>();
      return BatchBufferLimits.Resolve(
        sp.GetRequiredService<IOptions<BatchBufferOptions>>().Value,
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
        gate.MaxConcurrent,
        gate.InteractiveReserve);
    });
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Configuration.IDerivedSettingSource, BatchBufferLimits>(
      sp => sp.GetRequiredService<BatchBufferLimits>()));
    services.TryAddSingleton(sp => new BatchBuffer(
      sp.GetRequiredService<BatchBufferLimits>(),
      sp.GetRequiredService<ILogger<BatchBuffer>>(),
      sp.GetService<Whizbang.Core.Observability.WorkCoordinatorMetrics>(),
      sp.GetRequiredService<TimeProvider>()));
    // A strategy a consumer registers directly is wrapped where the framework resolves it, once per instance.
    services.TryAddSingleton(sp => new BoundedStrategyWrappers(sp.GetRequiredService<BatchBuffer>()));
  }

  // The caller names the batch flushes record on the gate's hold-duration metric and its saturation warning.
  private const string OUTBOX_BATCH_FLUSH_CALLER = "OutboxBatchFlush";
  private const string INBOX_BATCH_FLUSH_CALLER = "InboxBatchFlush";

  private static OutboxBulkFlushCallback _buildOutboxFlushCallback(IServiceProvider sp) {
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
    var schemaReadyGate = sp.GetRequiredService<ISchemaReadyGate>();
    var coordinatorOptions = sp.GetRequiredService<IOptions<WorkCoordinatorOptions>>();
    var lifecycleDeserializer = sp.GetService<ILifecycleMessageDeserializer>();
    var lifecycleMetrics = sp.GetService<Whizbang.Core.Observability.LifecycleMetrics>();
    var tracingOptions = sp.GetService<IOptionsMonitor<Whizbang.Core.Tracing.TracingOptions>>();
    var loggerFactory = sp.GetService<ILoggerFactory>();
    var lifecycleLogger = loggerFactory?.CreateLogger("Whizbang.Core.Workers.OutboxBatchFlush");
    var detachedWork = sp.GetService<DetachedLifecycleWork>();
    // AddWhizbangWorkers registers the gate (or keeps the consumer's), so it is always there.
    var gate = sp.GetRequiredService<WorkCoordinatorGate>();
    return async (messages, ct) => {
      await schemaReadyGate.WaitForReadyAsync(ct).ConfigureAwait(false);
      using var scope = scopeFactory.CreateScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();

      // Stream-affinity batch path bypasses the scoped strategy's queue, so the
      // dispatcher's strategy.FlushAsync sees an empty queue and skips lifecycle
      // invocation. Fire Pre/Distribute lifecycle BEFORE store, Post after — same shape
      // as WorkCoordinatorFlushHelper — so receptors registered at Distribute lifecycle
      // stages still fire for outbox messages routed through the batcher.
      //
      // The batch coalesces messages from many streams (#2220), and nothing here can refuse the write: the storage call
      // MUST happen, or the messages are permanently lost. So every receptor of every message runs at each inline stage,
      // and a failure (a payload that cannot be read, a receptor that throws) is logged against its own receptor and
      // message rather than skipping the stage for the rest of the batch (#2310). Only a cancellation stops the flush.
      var enableLifecycleTracing = tracingOptions?.CurrentValue.IsEnabled(Whizbang.Core.Tracing.TraceComponents.Lifecycle) ?? false;
      var distributeContext = new DistributeLifecycleContext(
        OutboxMessages: messages,
        InboxMessages: [],
        ScopeFactory: scopeFactory,
        LifecycleMessageDeserializer: lifecycleDeserializer,
        Logger: lifecycleLogger,
        EnableLifecycleTracing: enableLifecycleTracing,
        Metrics: lifecycleMetrics,
        DetachedWork: detachedWork) {
        InlineFailures = InlineStageFailureHandling.RunEveryReceptorAndLog
      };

      await LifecycleInvocationHelper.InvokeDistributeLifecycleStagesAsync(
        LifecycleStage.PreDistributeDetached,
        LifecycleStage.PreDistributeInline,
        distributeContext,
        ct).ConfigureAwait(false);

      LifecycleInvocationHelper.InvokeAsyncOnlyLifecycleStage(
        LifecycleStage.DistributeDetached,
        distributeContext,
        ct);

      // Each stream's batch flushes on its own worker, so a burst over many streams would otherwise open as many
      // connections at once and overflow the pool; the store takes a slot of the process-wide gate (#1871).
      using (await gate.AcquireAsync(ct, OUTBOX_BATCH_FLUSH_CALLER).ConfigureAwait(false)) {
        await coordinator.StoreOutboxMessagesAsync(messages, coordinatorOptions.Value.PartitionCount, ct).ConfigureAwait(false);
      }

      await LifecycleInvocationHelper.InvokeDistributeLifecycleStagesAsync(
        LifecycleStage.PostDistributeDetached,
        LifecycleStage.PostDistributeInline,
        distributeContext,
        ct).ConfigureAwait(false);
    };
  }

  private static InboxBulkFlushCallback _buildInboxFlushCallback(IServiceProvider sp) {
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
    var schemaReadyGate = sp.GetRequiredService<ISchemaReadyGate>();
    var coordinatorOptions = sp.GetRequiredService<IOptions<WorkCoordinatorOptions>>();
    // AddWhizbangWorkers registers the gate (or keeps the consumer's), so it is always there.
    var gate = sp.GetRequiredService<WorkCoordinatorGate>();
    return async (messages, ct) => {
      await schemaReadyGate.WaitForReadyAsync(ct).ConfigureAwait(false);
      using var scope = scopeFactory.CreateScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      // The same cap as the outbox batches: concurrent per-stream flushes cannot open more connections than the
      // gate allows (#1871).
      using (await gate.AcquireAsync(ct, INBOX_BATCH_FLUSH_CALLER).ConfigureAwait(false)) {
        await coordinator.StoreInboxMessagesAsync(messages, coordinatorOptions.Value.PartitionCount, ct).ConfigureAwait(false);
      }
    };
  }

  /// <summary>
  /// The process-wide cap on concurrent <see cref="IWorkCoordinator"/> calls. Built from
  /// <see cref="WorkCoordinatorGateOptions"/> (bound from <c>Whizbang:WorkCoordinatorGate</c>, filled by a
  /// Postgres driver's <c>MaxInFlightCommands</c> when the section is silent, 50 otherwise) with a 30 s
  /// acquire deadline so a saturated gate logs and degrades instead of hanging every caller. A gate the
  /// consumer registered before the pipeline is kept.
  /// </summary>
  /// <summary>
  /// How long a drain channel's in-flight marker stays in force without its drain refreshing or clearing it (#3218), from
  /// the bound <see cref="ClaimWorkerOptions.InFlightDrainMaxAgeSeconds"/>.
  /// </summary>
  private static TimeSpan _inFlightDrainMaxAge(IServiceProvider services) =>
    TimeSpan.FromSeconds(services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ClaimWorkerOptions>>().Value.InFlightDrainMaxAgeSeconds);

  private static void _addWorkCoordinatorGate(IServiceCollection services) {
    services.AddOptions<WorkCoordinatorGateOptions>();
    services.AddSingleton<IConfigureOptions<WorkCoordinatorGateOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new ConfigureOptions<WorkCoordinatorGateOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs)
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(
            configuration.GetSection("Whizbang:WorkCoordinatorGate"), options);
#pragma warning restore IL2026
        }
      });
    });
    // #2251: the gate's interactive reserve (and a pool-sized gate's permits) are reported with their inputs.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Configuration.IDerivedSettingSource, WorkCoordinatorGate>(
      sp => sp.GetRequiredService<WorkCoordinatorGate>()));
    services.TryAddSingleton(sp => {
      var gateOptions = sp.GetRequiredService<IOptions<WorkCoordinatorGateOptions>>().Value;
      return new WorkCoordinatorGate(
        maxConcurrent: gateOptions.MaxConcurrent ?? WorkCoordinatorGateOptions.DefaultMaxConcurrent,
        logger: sp.GetRequiredService<ILogger<WorkCoordinatorGate>>(),
        acquireTimeoutMilliseconds: gateOptions.AcquireTimeoutMilliseconds,
        metrics: sp.GetService<Whizbang.Core.Observability.WorkCoordinatorMetrics>(),
        interactiveReserve: gateOptions.InteractiveReserve);
    });
  }

  // Enumerated on each handover pass, so each participant is resolved only when a partition is handed over (#2557).
  private static IEnumerable<IPartitionHandoverParticipant> _handoverParticipants(IServiceProvider sp) {
    foreach (var participant in sp.GetServices<IPartitionHandoverParticipant>()) {
      yield return participant;
    }
  }
}
