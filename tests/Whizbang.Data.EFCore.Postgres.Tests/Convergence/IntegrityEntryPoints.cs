// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>How an engine entry point takes part in integrity.</summary>
internal enum EntryPointRole {
  /// <summary>A step of the convergence cycle runs it (<see cref="ConvergenceCycle.Steps"/>).</summary>
  Cycle,

  /// <summary>A receptor the harness's wire delivers to (<see cref="ConvergenceCycle.WireReceptors"/>).</summary>
  Wire,

  /// <summary>It moves integrity state, and the convergence cycle does not run it yet: a gap, with its reason.</summary>
  NotYetDriven,

  /// <summary>It neither reads nor moves integrity state.</summary>
  NotIntegrity,
}

/// <summary>One entry point's classification.</summary>
/// <param name="Role">How it takes part.</param>
/// <param name="Mechanism">The mechanism it belongs to, when it moves integrity state.</param>
/// <param name="Era">The era it settles, for a step that settles old data.</param>
/// <param name="Why">What it does, for a step that settles an era, and why, for every role but the cycle and the wire.</param>
internal sealed record EntryPointClass(EntryPointRole Role, IntegrityMechanism? Mechanism, IntegrityEra? Era, string? Why) {
  /// <summary>#3169: further mechanisms the same entry point drives, as one run of it (the audit's local half).</summary>
  public IReadOnlyList<IntegrityMechanism> Also { get; init; } = [];

  public static EntryPointClass Cycle(IntegrityMechanism m) => new(EntryPointRole.Cycle, m, null, null);

  public static EntryPointClass Wire(IntegrityMechanism m) => new(EntryPointRole.Wire, m, null, null);

  public static EntryPointClass Settles(IntegrityEra era, IntegrityMechanism m, string why) => new(EntryPointRole.Cycle, m, era, why);

  public static EntryPointClass NotYet(IntegrityMechanism m, string why) => new(EntryPointRole.NotYetDriven, m, null, why);

  public static EntryPointClass NotIntegrity(string why) => new(EntryPointRole.NotIntegrity, null, null, why);
}

/// <summary>
/// Every engine entry point of the shipped assemblies the harness runs against (#3010): each maintenance step, hosted
/// worker and receptor, by type name, classified. The guard (<see cref="IntegrityEraMatrixGuardTests"/>) finds them by
/// reflecting over the compiled assemblies, never from this list, so a new one fails until it is classified here, and the
/// mechanism list is derived from what the code holds, not typed from memory.
/// </summary>
internal static class IntegrityEntryPoints {
  private const string WORK = "message and work processing (claims, leases, dispatch, completion): no integrity state";
  private const string PERSPECTIVES = "perspective storage, replay and rebuild: projections, not the event history integrity compares";
  private const string FLEET = "instances, roles, startup, operating mode and partitions: processes, not history";
  private const string HOST = "startup wiring, validation or reporting in the host; it moves no integrity state";
  private const string INTEGRITY_WIRING =
    "subscribes integrity receptors to the transport at startup; the harness's wire delivers to the same receptors";
  private const string METRICS = "samples or collects measurements for metrics; writes no integrity state";
  private const string STORAGE = "physical storage and stored forms (metadata, vectors, ids, bodies): the shape of rows, not which events are held";

  /// <summary>Every entry point, by type name.</summary>
  public static IReadOnlyDictionary<string, EntryPointClass> All { get; } = new Dictionary<string, EntryPointClass>(StringComparer.Ordinal) {
    // ── driven by the convergence cycle ──
    ["MaintenanceWorker"] = EntryPointClass.Cycle(IntegrityMechanism.Folds),
    ["IntegrityCheckpointWorker"] = EntryPointClass.Cycle(IntegrityMechanism.Checkpoint),
    // #3169: one audit cycle runs the local half too: the coverage walk and its capped rebuilds.
    ["IntegrityAuditWorker"] = EntryPointClass.Cycle(IntegrityMechanism.AuditSealAndReAnswer) with { Also = [IntegrityMechanism.LocalRebuild] },
    ["RepairDrainWorker"] = EntryPointClass.Cycle(IntegrityMechanism.RepairAndRedelivery),
    ["IntegrityLedgerRecheckWorker"] = EntryPointClass.Cycle(IntegrityMechanism.Recheck),
    ["OriginPositionFillStep"] = EntryPointClass.Cycle(IntegrityMechanism.PositionFill),
    ["VerifiedPlacementStep"] = EntryPointClass.Cycle(IntegrityMechanism.Placement),
    ["IntegrityExclusionStep"] = EntryPointClass.Cycle(IntegrityMechanism.Exclusion),

    // ── delivered to by the wire ──
    ["IntegrityManifestRequestReceptor"] = EntryPointClass.Wire(IntegrityMechanism.Folds),
    ["IntegrityManifestReceptor"] = EntryPointClass.Wire(IntegrityMechanism.AuditSealAndReAnswer),
    ["BackfillWindowAnswerReceptor"] = EntryPointClass.Wire(IntegrityMechanism.AuditSealAndReAnswer),
    ["RedeliveryRequestReceptor"] = EntryPointClass.Wire(IntegrityMechanism.RepairAndRedelivery),
    ["RequestOriginPositionsReceptor"] = EntryPointClass.Wire(IntegrityMechanism.PositionFill),
    ["OriginPositionsAnswerReceptor"] = EntryPointClass.Wire(IntegrityMechanism.PositionFill),

    // ── settle a historical era; run by the cycle on both sides ──
    ["WrittenHereOriginRestorationStep"] = EntryPointClass.Settles(IntegrityEra.WrittenHereUnderAnotherOrigin, IntegrityMechanism.Folds,
      "returns events a service wrote, stored under another origin before migration 594, to its own lane (#2573)"),
    ["MisattributedOriginCorrectionStep"] = EntryPointClass.Settles(IntegrityEra.MisattributedOrigin, IntegrityMechanism.Folds,
      "re-attributes received events to the origin that owns their type (#2116)"),
    ["ArchivedPositionIndexStep"] = EntryPointClass.Settles(IntegrityEra.ObjectArchivesBeforePositionsKept, IntegrityMechanism.Folds,
      "indexes the positions of events archived to an object store before migration 800 (#2701)"),
    ["PurgeMarkerBackfillStep"] = EntryPointClass.Settles(IntegrityEra.PurgedBeforeMarkersKept, IntegrityMechanism.Placement,
      "records the purge markers of streams purged before markers were kept"),
    ["ReceivedStreamResequenceStep"] = EntryPointClass.Settles(IntegrityEra.ReceivedStreamsOutOfOriginOrder, IntegrityMechanism.Folds,
      "re-sequences received streams stored out of their origin's order (#1627, #1629)"),
    ["SupersedingHistoryReconcileStep"] = EntryPointClass.Settles(IntegrityEra.SupersedingHistoryBeforeDeclaration, IntegrityMechanism.Folds,
      "brings history a superseding type stored before its declaration under the superseding rule (#2110), which the folds read"),
    ["EphemeralHistoryReclassifyStep"] = EntryPointClass.Settles(IntegrityEra.EphemeralHistoryBeforeDeclaration, IntegrityMechanism.Folds,
      "reclassifies history an ephemeral type stored before its declaration (#2206); ephemeral events leave the folds"),
    ["StreamLifecycleBackfillMaintenanceStep"] = EntryPointClass.Settles(IntegrityEra.StreamsBeforeLifecycleRows, IntegrityMechanism.RepairAndRedelivery,
      "writes the lifecycle rows of streams stored before lifecycle rows were kept; archive refusals read them"),
    ["StreamDigestIdLaneBackfillMaintenanceStep"] = EntryPointClass.Settles(IntegrityEra.DigestsBeforeIdLanes, IntegrityMechanism.Folds,
      "fills the id lanes of stream digests folded before id lanes were kept"),
    ["DoubledDigestBucketRepairMaintenanceStep"] = EntryPointClass.Settles(IntegrityEra.RestoredAfterRollOffUnderTheLegacyUncarry,
      IntegrityMechanism.Folds, "recomputes digest buckets a restore before 1255 counted twice, and takes their events out of their epochs' removed part"),

    // ── move integrity state, not driven yet ──
    ["IntegrityDeliveryWorker"] = EntryPointClass.Wire(IntegrityMechanism.RepairAndRedelivery),
    ["IntegrityDeferringReceptor"] = EntryPointClass.Wire(IntegrityMechanism.RepairAndRedelivery),
    ["UnauditedSealReportStep"] = EntryPointClass.NotYet(IntegrityMechanism.AuditSealAndReAnswer,
      "forgets an origin no longer audited and reports the seals nothing audits; every harness pair is audited"),
    ["SealPinReportStep"] = EntryPointClass.NotYet(IntegrityMechanism.AuditSealAndReAnswer,
      "reports the origins a given-up repair pins; it logs, the census names the same blockers"),
    ["StreamDispositionStep"] = EntryPointClass.Cycle(IntegrityMechanism.Folds),
    ["StreamOrderGateStep"] = EntryPointClass.Cycle(IntegrityMechanism.Folds),
    ["ArchiveRestoreRequestStep"] = EntryPointClass.Cycle(IntegrityMechanism.RepairAndRedelivery),
    ["RetiredEventTypePurgeStep"] = EntryPointClass.NotYet(IntegrityMechanism.Folds,
      "purges the events of retired types, which leave both sides' folds; no scenario retires a type yet"),
    ["UnsequencedDigestCompactionStep"] = EntryPointClass.NotYet(IntegrityMechanism.Folds,
      "compacts the unsequenced digest changes into totals; the folds read both"),
    ["ArchiveReplicaRepairStep"] = EntryPointClass.NotYet(IntegrityMechanism.RepairAndRedelivery,
      "repairs archive object replicas; needs an object store"),
    ["ArchiveReplicaBackfillReceptor"] = EntryPointClass.NotYet(IntegrityMechanism.RepairAndRedelivery,
      "backfills archive object replicas; needs an object store"),
    ["ArchiveObjectDeletionStep"] = EntryPointClass.NotYet(IntegrityMechanism.Folds,
      "deletes archive objects past their retention; needs an object store"),

    // ── not integrity ──
    // #3067: its hello announces this service's integrity capability, which opens the placed-child re-ask of its consumers.
    ["AddressedDeliveryWorker"] = EntryPointClass.Cycle(IntegrityMechanism.PositionFill),
    ["BacklogAgeWorker"] = EntryPointClass.NotIntegrity("measures backlog age for metrics"),
    ["ClaimWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["CoalesceShipWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["DatastoreConnectionMonitor"] = EntryPointClass.NotIntegrity(FLEET),
    ["DutyHolderWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["FailureFlushWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["HeartbeatWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["InboxDispatchWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["InboxDrainWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["InboxHandlerWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["InProcessTrackerSweepWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["InstanceAssignmentMonitor"] = EntryPointClass.NotIntegrity(FLEET),
    ["LeaseRenewalWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["LifecyclePhaseWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["MultiStreamCommandWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["OperatingModeControlTopicWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["OperatingModeLocks"] = EntryPointClass.NotIntegrity(FLEET),
    ["OperatingStateResolutionService"] = EntryPointClass.NotIntegrity(FLEET),
    ["OriginReattributionWorker"] = EntryPointClass.NotIntegrity(
      "re-attributes events on an operator's request; an operator repair, not a mechanism that runs by itself"),
    ["OrphanInboxJanitor"] = EntryPointClass.NotIntegrity(WORK),
    ["OutboxCompletionFlushWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["OutboxDrainWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["OutboxPublishWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["PartitionAssignerWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["PartitionHandoverWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["PerspectiveCompletionFlushWorker"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["PerspectiveMigrationWorker"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["PerspectiveProtectedFormsWorker"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["PerspectiveWorker"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["ReadModelsReadyDriver"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["RebuildBackgroundWorker"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["RebuildPerspectiveCommandReceptor"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    // #3290: records an operator's run-now request; the work a request runs is the classified steps and workers themselves.
    ["RunRequestReceptor"] = EntryPointClass.NotIntegrity(
      "records an operator's run-now request; the work it asks for runs through the steps and workers classified here"),
    ["RecentlyProcessedEventCacheSweepWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["ScheduleWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["SequenceHoldWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["StandbyWatcher"] = EntryPointClass.NotIntegrity(FLEET),
    ["StartupPipelineWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["SubscriptionBackfillWorker"] = EntryPointClass.NotIntegrity(
      "backfills a new subscriber's history once; integrity audits what it stored like any other delivery"),
    ["SubscriptionExpansionWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["TransportConsumerWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["WhizbangShutdownService"] = EntryPointClass.NotIntegrity(FLEET),
    ["AuditBodyConversionStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["FlaggedRewindCarryStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["MetadataDistillationStep"] = EntryPointClass.Cycle(IntegrityMechanism.Folds),
    ["KeptPerspectiveTableStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["MetadataHistoryConversionStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["MetadataTrimGateStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["ReadContractWindowStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["ReplayOrderCatchUpStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["RequestResponseExpiryStep"] = EntryPointClass.NotIntegrity(WORK),
    ["SharedVectorMaintenanceStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["StoredVectorConversionStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["StrongIdDocumentGateStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["UnregisteredPerspectiveCleanupStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["VectorPackingGateStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["OffloadedBodyKeyRewrapReceptor"] = EntryPointClass.NotIntegrity(STORAGE),
    ["ScheduledPrefixTruncateReceptor"] = EntryPointClass.NotIntegrity(STORAGE),
    ["FrameworkIndexBuildMaintenanceStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["IndexStatisticsMaintenanceStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["ManagedSchemaReconcileStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["PartitionMaintenanceStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["PhysicalColumnFillMaintenanceStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["PerspectiveLifeKeyMigrationStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["PerspectiveLivesGateStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["CollectiveStampingGateStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["CollectiveStampPruneStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["CollectiveDriftReportStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["CollectiveOpenPassesStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["PerspectiveSoftDeleteBackfillStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["PerspectiveDeletedLivesArchiveStep"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["StrongIdScalarRewriteStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["DocumentKeyRewriteStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["QueueIndexReindexStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["OnlineTableRewriteStep"] = EntryPointClass.NotIntegrity(STORAGE),
    // #3442: repairs the indexes of this service's own tables and removes a read-model row written twice; it moves no history.
    ["DamagedIndexRepairStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["ClaimedEmissionPruneStep"] = EntryPointClass.NotIntegrity(WORK),
    ["LockMaintenanceStep"] = EntryPointClass.NotIntegrity(FLEET),
    ["BackupTickCoordinator"] = EntryPointClass.NotIntegrity(WORK),
    ["DeadLetterRecoveryWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["MultiStreamCommandIntake"] = EntryPointClass.NotIntegrity(WORK),
    ["ServiceBusConsumerWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["TransportDeadLetterDrainWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["EventTypeBytesSampler"] = EntryPointClass.NotIntegrity(METRICS),
    // #3087: counts the live instances by the integrity level each heartbeat says, for a gauge; it reads the registry only.
    ["IntegrityLevelReportStep"] = EntryPointClass.NotIntegrity(METRICS),
    ["LegacyCompositeChildHealthStep"] = EntryPointClass.NotIntegrity(
      "records the identification's count of legacy duplicates as a health fact for the report (#3184); it moves no history"),
    ["NotifyDebounceStatsCollector"] = EntryPointClass.NotIntegrity(METRICS),
    ["PendingReclamationSampler"] = EntryPointClass.NotIntegrity(METRICS),
    ["TableStatisticsCollector"] = EntryPointClass.NotIntegrity(METRICS),
    ["PgDurableSignalRetentionWorker"] = EntryPointClass.NotIntegrity("durable signals between instances: notifications, not history"),
    ["PgDurableSignalTailWorker"] = EntryPointClass.NotIntegrity("durable signals between instances: notifications, not history"),
    ["PgInstanceLifecycleMonitor"] = EntryPointClass.NotIntegrity(FLEET),
    ["PgSharedNotifyConnection"] = EntryPointClass.NotIntegrity(FLEET),
    ["SchemaReadyGatedService"] = EntryPointClass.NotIntegrity("the host's wrapper that starts a worker once the schema is ready"),
    ["StartupStageGatedService"] = EntryPointClass.NotIntegrity("the host's wrapper that starts a worker at its startup stage"),
    ["TypeDefinitionReconcilerHostedService"] = EntryPointClass.NotIntegrity(STORAGE),
    ["SubjectErasureFollower"] = EntryPointClass.NotIntegrity(
      "follows the key store's erasure feed and drops cached keys; ids, positions and digests are untouched"),
    ["SubjectRetentionWorker"] = EntryPointClass.NotIntegrity(
      "erases the subject keys a retention policy has aged out, through the key store; ids, positions and digests are untouched"),
    ["ScheduledSubjectErasureReceptor"] = EntryPointClass.NotIntegrity(
      "erases a subject's keys when its scheduled erasure fires, through the key store; ids, positions and digests are untouched"),
    ["PgCommitOrderStamperWorker"] = EntryPointClass.NotIntegrity(
      "the write path's stamper: it gives every event the position all mechanisms read; the harness stamps through the same "
      + "function at every write, so positions exist before any mechanism runs"),
    // ── hosted services that wire, validate or report at startup ──
    ["ArchiveReplicaBackfillReceptorRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["ArchivedStreamRowsConfigurator"] = EntryPointClass.NotIntegrity(HOST),
    ["BatchStrategyShutdownFlush"] = EntryPointClass.NotIntegrity(HOST),
    ["CapabilityVerdictEnforcer"] = EntryPointClass.NotIntegrity(HOST),
    ["DefaultBackupTickRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["IdleActivityTouchHookBinder"] = EntryPointClass.NotIntegrity(HOST),
    ["InertConcurrencyStartupReporter"] = EntryPointClass.NotIntegrity(HOST),
    ["MultiStreamCommandReceptorRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["MultiStreamCommandSubscriber"] = EntryPointClass.NotIntegrity(HOST),
    ["NoTransportConfiguredNotice"] = EntryPointClass.NotIntegrity(HOST),
    ["OffloadedBodyKeyRewrapReceptorRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["PartitionAssignmentSubscriber"] = EntryPointClass.NotIntegrity(HOST),
    ["PerspectiveFanOutWiringValidator"] = EntryPointClass.NotIntegrity(HOST),
    ["PerspectiveRowRetentionConfigurator"] = EntryPointClass.NotIntegrity(HOST),
    ["PgWorkNotificationListener"] = EntryPointClass.NotIntegrity(HOST),
    ["RebuildCommandReceptorRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["RunRequestReceptorRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["RegistrationCollisionStartupValidator"] = EntryPointClass.NotIntegrity(HOST),
    ["RegistrationValidationStartup"] = EntryPointClass.NotIntegrity(HOST),
    ["ScheduledPrefixTruncateReceptorRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["ScheduledSubjectErasureReceptorRegistrar"] = EntryPointClass.NotIntegrity(HOST),
    ["ServiceAssemblyScopeStartupReporter"] = EntryPointClass.NotIntegrity(HOST),
    ["SignalBusHostedService"] = EntryPointClass.NotIntegrity(HOST),
    ["StartupReadyService"] = EntryPointClass.NotIntegrity(HOST),
    ["StartupSettingsReportService"] = EntryPointClass.NotIntegrity(HOST),
    ["StartupStageHostLifecycle"] = EntryPointClass.NotIntegrity(HOST),
    ["StorageProviderStartupReport"] = EntryPointClass.NotIntegrity(HOST),
    ["StrictPerspectiveCollectiveValidator"] = EntryPointClass.NotIntegrity(HOST),
    ["TagPolicyStartupValidator"] = EntryPointClass.NotIntegrity(HOST),
    ["UnknownConfigurationKeyStartupValidator"] = EntryPointClass.NotIntegrity(HOST),
    ["UnobservedExceptionDiagnosticsWarmUp"] = EntryPointClass.NotIntegrity(HOST),
    ["UnsealedOffloadStartupWarning"] = EntryPointClass.NotIntegrity(HOST),
    ["WhizbangDatabaseInitializerService"] = EntryPointClass.NotIntegrity(HOST),
    ["WhizbangStartupLogger"] = EntryPointClass.NotIntegrity(HOST),
    ["IntegrityCheckpointReceptorRegistrar"] = EntryPointClass.NotIntegrity(INTEGRITY_WIRING),
    ["IntegrityManifestReceptorRegistrar"] = EntryPointClass.NotIntegrity(INTEGRITY_WIRING),
    ["OriginPositionReceptorRegistrar"] = EntryPointClass.NotIntegrity(INTEGRITY_WIRING),
    ["RedeliveryRequestReceptorRegistrar"] = EntryPointClass.NotIntegrity(INTEGRITY_WIRING),
    ["ScheduledIntegritySweepReceptorRegistrar"] = EntryPointClass.NotIntegrity(INTEGRITY_WIRING),
    ["IntegritySweepScheduler"] = EntryPointClass.NotYet(IntegrityMechanism.AuditSealAndReAnswer,
      "schedules the full-history sweep and the seal re-check on a cron; off by default, not in the cycle"),
    ["AuditRebuildRequestReceptor"] = EntryPointClass.NotIntegrity("rebuilds the audit trail's records on request: an application audit, not stream integrity"),
    ["IntegrityCheckpointReceptor"] = EntryPointClass.Wire(IntegrityMechanism.Checkpoint),
    ["ScheduledIntegritySweepReceptor"] = EntryPointClass.NotYet(IntegrityMechanism.AuditSealAndReAnswer,
      "runs the full-history sweep and the seal re-check on a schedule; off by default, not in the cycle"),
  };
}
