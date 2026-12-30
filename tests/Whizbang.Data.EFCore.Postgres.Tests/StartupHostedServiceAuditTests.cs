// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Routing;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Every hosted service a turnkey host registers says when it may first touch the database (#1636). The host is
/// composed the way a consumer composes one (the EF Core Postgres driver, its notification stack, the worker pipeline,
/// a transport and its consumer) and built, not started; each hosted service it resolves must be one of:
/// <list type="bullet">
///   <item>a worker hosted with its start point (<c>AddWhizbangWorker</c>, <c>AddWhizbangWorkerAtSchemaReady</c>), at
///     the start point this table names: the data plane and the transport consumer at Accept commands, so nothing
///     claims or receives before the instance's row says it is eligible for work; the heartbeat at Elect, right after
///     the instance registers (#2126); the work that keeps an instance coordinated when the schema-ready gate opens;</item>
///   <item>schema initialization and the startup machinery itself, which drive the stages;</item>
///   <item>a service that does no database work when it starts (in-memory registration, configuration checks, a
///     subscription on the notification connection, or work done only on stop).</item>
/// </list>
/// </summary>
/// <remarks>
/// A hosted service added without a place in this table fails here, naming it, so the author has to decide its start
/// point rather than starting it with the host by default. The list is the composition's own answer, the check on the
/// source search that produced the table.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Startup/WhizbangWorkerServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Startup/StartupStageGatedService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Signals/SignalBusServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/WorkerPipelineExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerBuilderExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PostgresNotificationsServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PostgresDriverExtensions.cs</code-under-test>
/// <docs>operations/startup/startup-status#what-runs-in-each-stage</docs>
[Category("Startup")]
[Category("Shard5")]
public sealed class StartupHostedServiceAuditTests {
  private const string ACCEPT_COMMANDS = "Accept commands";
  private const string SCHEMA_READY = "schema ready";

  /// <summary>The services hosted with a start point, and the start point.</summary>
  private static readonly Dictionary<string, string> _startPoints = new(StringComparer.Ordinal) {
    // Elect and Coordinate (#1849, #1989).
    ["PgSharedNotifyConnection"] = "Elect",
    ["SignalBusHostedService"] = "Elect",
    // The heartbeat starts at registration, the end of Preflight (#2126): a starting instance is judged by a heartbeat
    // it really sends through Elect, Migrate, Converge and Coordinate.
    ["HeartbeatWorker"] = "Elect",
    ["DutyHolderWorker"] = "Coordinate",
    ["PartitionAssignerWorker"] = "Coordinate",
    // Alive and coordinated, not yet eligible for work: when the schema-ready gate opens, at the end of Coordinate.
    ["PgInstanceLifecycleMonitor"] = SCHEMA_READY,
    ["StandbyWatcher"] = SCHEMA_READY,
    ["TypeDefinitionReconcilerHostedService"] = SCHEMA_READY,
    ["TableStatisticsCollector"] = SCHEMA_READY,
    ["EventTypeBytesSampler"] = SCHEMA_READY,
    ["PendingReclamationSampler"] = SCHEMA_READY,
    ["NotifyDebounceStatsCollector"] = SCHEMA_READY,
    // Deregistration is the stop of a service that started when the schema was ready (#1991): an instance stopped
    // before then has nothing to deregister, against tables that may not exist yet.
    ["WhizbangShutdownService"] = SCHEMA_READY,
    // The transport consumer receives while the read models catch up (owner decision, 2026-11-02).
    ["TransportConsumerWorker"] = ACCEPT_COMMANDS,
    // The data plane: nothing claims, drains, flushes or schedules before the row records Accept commands.
    ["BackupTickCoordinator"] = ACCEPT_COMMANDS,
    ["ClaimWorker"] = ACCEPT_COMMANDS,
    ["CoalesceShipWorker"] = ACCEPT_COMMANDS,
    ["DeadLetterRecoveryWorker"] = ACCEPT_COMMANDS,
    ["FailureFlushWorker"] = ACCEPT_COMMANDS,
    ["InboxDispatchWorker"] = ACCEPT_COMMANDS,
    ["InboxDrainWorker"] = ACCEPT_COMMANDS,
    ["InboxHandlerWorker"] = ACCEPT_COMMANDS,
    ["IntegrityAuditWorker"] = ACCEPT_COMMANDS,
    ["IntegrityCheckpointWorker"] = ACCEPT_COMMANDS,
    ["IntegrityDeliveryWorker"] = ACCEPT_COMMANDS,
    ["IntegritySweepScheduler"] = ACCEPT_COMMANDS,
    ["LeaseRenewalWorker"] = ACCEPT_COMMANDS,
    ["MaintenanceWorker"] = ACCEPT_COMMANDS,
    ["MultiStreamCommandWorker"] = ACCEPT_COMMANDS,
    ["OutboxCompletionFlushWorker"] = ACCEPT_COMMANDS,
    ["OutboxDrainWorker"] = ACCEPT_COMMANDS,
    ["OutboxPublishWorker"] = ACCEPT_COMMANDS,
    ["PerspectiveCompletionFlushWorker"] = ACCEPT_COMMANDS,
    ["PerspectiveWorker"] = ACCEPT_COMMANDS,
    ["PgCommitOrderStamperWorker"] = ACCEPT_COMMANDS,
    ["PgDurableSignalRetentionWorker"] = ACCEPT_COMMANDS,
    ["PgDurableSignalTailWorker"] = ACCEPT_COMMANDS,
    ["RepairDrainWorker"] = ACCEPT_COMMANDS,
    ["ScheduleWorker"] = ACCEPT_COMMANDS,
    ["SubscriptionExpansionWorker"] = ACCEPT_COMMANDS,
    ["TransportDeadLetterDrainWorker"] = ACCEPT_COMMANDS,
    // Claims queued rebuilds from the operations ledger at start (#2724).
    ["RebuildBackgroundWorker"] = ACCEPT_COMMANDS,
    // The storage change sources (#3241): the polled ones' schedules, then receiving from the ones that push.
    ["StorageChangePollScheduler"] = ACCEPT_COMMANDS,
    ["StorageChangeWorker"] = "Running",
  };

  /// <summary>Schema initialization and the machinery that drives and reports the stages.</summary>
  private static readonly HashSet<string> _startupMachinery = new(StringComparer.Ordinal) {
    "WhizbangDatabaseInitializerService", "StartupPipelineWorker", "StartupStageHostLifecycle", "StartupReadyService",
    // Drive Accept commands and Running from the schema-ready and read-model gates: the transitions the workers wait for.
    "LifecyclePhaseWorker", "ReadModelsReadyDriver",
  };

  /// <summary>Services that do no database work when they start.</summary>
  private static readonly HashSet<string> _noDatabaseWorkAtStart = new(StringComparer.Ordinal) {
    // Configuration and registration checks, and log lines.
    "UnknownConfigurationKeyStartupValidator", "RegistrationValidationStartup", "InertConcurrencyStartupReporter",
    // Reports items two assemblies both register, from what the registrations already hold (#2201).
    "RegistrationCollisionStartupValidator",
    // Refuses a host that declares a perspective fan-out it could not apply, from its registrations alone (#2620).
    "PerspectiveFanOutWiringValidator",
    // Refuses a host where a strict perspective has a collective applied to its model, from its registrations alone (#2788).
    "StrictPerspectiveCollectiveValidator",
    // Logs at Debug which assemblies the host's service scope included and excluded, from the anchors (#2243).
    "ServiceAssemblyScopeStartupReporter",
    // Logs which provider each storage feature uses and why, from the registrations and configuration (#2502).
    "StorageProviderStartupReport",
    "WhizbangStartupLogger", "UnsealedOffloadStartupWarning", "TagPolicyStartupValidator", "NoTransportConfiguredNotice",
    "UnobservedExceptionDiagnosticsWarmUp", "PerspectiveRowRetentionConfigurator", "ArchivedStreamRowsConfigurator",
    "CapabilityVerdictEnforcer",
    // In-memory registrations: receptors, backup ticks (run by BackupTickCoordinator), event hooks.
    "MultiStreamCommandReceptorRegistrar", "IntegrityCheckpointReceptorRegistrar", "IntegrityManifestReceptorRegistrar",
    "OriginPositionReceptorRegistrar",
    "RebuildCommandReceptorRegistrar", "RedeliveryRequestReceptorRegistrar", "ScheduledPrefixTruncateReceptorRegistrar", "ScheduledSubjectErasureReceptorRegistrar",
    "ScheduledIntegritySweepReceptorRegistrar", "StorageChangePollDueReceptorRegistrar", "SagaWatchdogTickRouterRegistrar", "DefaultBackupTickRegistrar",
    "OffloadedBodyKeyRewrapReceptorRegistrar", "ArchiveReplicaBackfillReceptorRegistrar",
    // #3290: registers the run-now commands' receptor and returns.
    "RunRequestReceptorRegistrar",
    // Refuses to start a host with a registered saga service that has no abandon timeframe (#2693); reads registrations.
    "SagaAbandonDeclarationCheck",
    "IdleActivityTouchHookBinder",
    // Subscriptions on the notification connection, which starts at Elect.
    "PgWorkNotificationListener", "MultiStreamCommandSubscriber", "PartitionAssignmentSubscriber",
    // In-process state, or the transport's management plane rather than the database.
    "RecentlyProcessedEventCacheSweepWorker", "BacklogAgeWorker", "InProcessTrackerSweepWorker",
    // The health-check publisher runs checks only for a publisher the application registers; the framework registers
    // none, and a check the application asks for is the application's to time.
    "HealthCheckPublisherHostedService",
    // Work done only when the host stops.
    "BatchStrategyShutdownFlush",
  };

  [Test]
  public async Task EveryHostedService_HasAPlaceInTheStageTable_AndTheStagedOnesStartAtTheirStageAsync() {
    using var host = _turnkeyHost();
    var hosted = host.Services.GetServices<IHostedService>().Select(_describe).ToList();

    var unplaced = hosted.Where(h => h.StartPoint is null && !_startupMachinery.Contains(h.Name)
      && !_noDatabaseWorkAtStart.Contains(h.Name)).Select(h => h.Name).ToList();
    await Assert.That(unplaced).IsEmpty()
      .Because("every hosted service must say when it may first touch the database: register a worker with "
        + "AddWhizbangWorker or AddWhizbangWorkerAtSchemaReady; unplaced: " + string.Join(", ", unplaced));

    var wrongPoint = new List<string>();
    foreach (var (name, startPoint) in _startPoints) {
      var registered = hosted.Where(h => h.Name == name).ToList();
      if (registered.Count != 1 || registered[0].StartPoint != startPoint) {
        wrongPoint.Add($"{name}: expected once at {startPoint}, found [{string.Join(", ", registered.Select(r => r.StartPoint ?? "with the host"))}]");
      }
    }
    await Assert.That(wrongPoint).IsEmpty().Because(string.Join("; ", wrongPoint));
  }

  /// <summary>
  /// An instance held in Migrate (#2126): what has started is what starts at Preflight, Elect or Migrate. The heartbeat
  /// has, so a live peer's reap judges the instance by beats it really sends; no role holder, no partition assigner and
  /// no data-plane worker has, so the instance is offered no role (the migrator is elected by schema initialization
  /// itself) and claims nothing until it records Accept commands.
  /// </summary>
  [Test]
  public async Task HeldInMigrate_OnlyTheHeartbeatAndTheNotificationConnectionHaveStarted_NoRoleNorDataPlaneWorkerAsync() {
    using var host = _turnkeyHost();
    var started = host.Services.GetServices<IHostedService>().Select(_describe)
      .Where(h => h.StartPoint is { } point
        && StartupStages.Startup.Any(s => StartupStages.NameOf(s) == point && s <= StartupStage.Migrate))
      .Select(h => h.Name).ToList();

    await Assert.That(started).IsEquivalentTo(["PgSharedNotifyConnection", "SignalBusHostedService", "HeartbeatWorker"])
      .Because("held in Migrate an instance beats, and is neither a role candidate nor a claimant; started: "
        + string.Join(", ", started));
  }

  /// <summary>
  /// Every framework worker the host starts at a start point names the mechanism its statements are attributed to, so
  /// none reports as untagged; the notification connection is the one exception, and must stay one: it is the
  /// liveness connection, whose session is how an instance is known to be alive, and is never attributed.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Observability/WorkerDbMechanisms.cs</code-under-test>
  /// <code-under-test>src/Whizbang.Data.Postgres/Notifications/WorkerDbMechanisms.cs</code-under-test>
  [Test]
  public async Task EveryStartedFrameworkWorker_NamesItsDbMechanism_ExceptTheLivenessConnectionAsync() {
    using var host = _turnkeyHost();
    var gated = host.Services.GetServices<IHostedService>().OfType<GatedHostedService>().ToList();

    var unnamed = gated.Where(g => g.Service is not Whizbang.Core.Observability.IDbMechanismOwner)
      .Select(g => g.Service.GetType().Name).ToList();
    await Assert.That(unnamed).IsEquivalentTo(["PgSharedNotifyConnection"])
      .Because("a framework worker without a mechanism reports every statement as untagged; unnamed: "
        + string.Join(", ", unnamed));

    var untagged = gated.Select(g => g.Service).OfType<Whizbang.Core.Observability.IDbMechanismOwner>()
      .Where(o => o.DbMechanism == Whizbang.Core.Observability.DbMechanism.Untagged).Select(o => o.GetType().Name).ToList();
    await Assert.That(untagged).IsEmpty().Because("untagged is the gap, never a worker's own name");
  }

  private static (string Name, string? StartPoint) _describe(IHostedService service) => service is GatedHostedService gated
    ? (gated.Service.GetType().Name, gated.StartPoint)
    : (service.GetType().Name, null);

  private static IHost _turnkeyHost() {
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = "Host=localhost;Database=audit;Username=audit;Password=audit",
    });
    builder.Services.AddSingleton<ITransport>(new InProcessTransport());
    _ = builder.Services.AddWhizbang().WithRouting(static r => r.OwnDomains("audit.commands"))
      .WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres.AddTransportConsumer();
    return builder.Build();
  }
}
