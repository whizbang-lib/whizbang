// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>How an engine entry point takes part in integrity.</summary>
internal enum EntryPointRole {
  /// <summary>A step of the convergence cycle runs it (<see cref="ConvergenceCycle.Steps"/>).</summary>
  Cycle,

  /// <summary>A receptor the harness's wire delivers to (<see cref="ConvergenceCycle.WireReceptors"/>).</summary>
  Wire,

  /// <summary>It settles data of one historical era; the convergence cycle does not run it yet.</summary>
  SettlesEra,

  /// <summary>It moves integrity state, and the convergence cycle does not run it yet: a gap, with its reason.</summary>
  NotYetDriven,

  /// <summary>It neither reads nor moves integrity state.</summary>
  NotIntegrity,
}

/// <summary>One entry point's classification.</summary>
/// <param name="Role">How it takes part.</param>
/// <param name="Mechanism">The mechanism it belongs to, when it moves integrity state.</param>
/// <param name="Era">The era it settles, for <see cref="EntryPointRole.SettlesEra"/>.</param>
/// <param name="Why">The reason, for every role but <see cref="EntryPointRole.Cycle"/> and <see cref="EntryPointRole.Wire"/>.</param>
internal sealed record EntryPointClass(EntryPointRole Role, IntegrityMechanism? Mechanism, IntegrityEra? Era, string? Why) {
  public static EntryPointClass Cycle(IntegrityMechanism m) => new(EntryPointRole.Cycle, m, null, null);

  public static EntryPointClass Wire(IntegrityMechanism m) => new(EntryPointRole.Wire, m, null, null);

  public static EntryPointClass Settles(IntegrityEra era, IntegrityMechanism m, string why) => new(EntryPointRole.SettlesEra, m, era, why);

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
  private const string STORAGE = "physical storage and stored forms (metadata, vectors, ids, bodies): the shape of rows, not which events are held";

  /// <summary>Every entry point, by type name.</summary>
  public static IReadOnlyDictionary<string, EntryPointClass> All { get; } = new Dictionary<string, EntryPointClass>(StringComparer.Ordinal) {
    // ── driven by the convergence cycle ──
    ["MaintenanceWorker"] = EntryPointClass.Cycle(IntegrityMechanism.Folds),
    ["IntegrityCheckpointWorker"] = EntryPointClass.Cycle(IntegrityMechanism.Checkpoint),
    ["IntegrityAuditWorker"] = EntryPointClass.Cycle(IntegrityMechanism.AuditSealAndReAnswer),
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

    // ── settle a historical era; not in the cycle yet ──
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

    // ── move integrity state, not driven yet ──
    ["IntegrityDeliveryWorker"] = EntryPointClass.NotYet(IntegrityMechanism.RepairAndRedelivery,
      "the maintainer's queue of recorded integrity deliveries; the harness's wire hands each message to its receptor directly, so the "
      + "queue, its retries and its drop at the bound are not exercised"),
    ["IntegrityDeferringReceptor"] = EntryPointClass.NotYet(IntegrityMechanism.RepairAndRedelivery,
      "records an integrity message as a delivery for the maintainer instead of handling it; bypassed with the delivery queue"),
    ["UnauditedSealReportStep"] = EntryPointClass.NotYet(IntegrityMechanism.AuditSealAndReAnswer,
      "forgets an origin no longer audited and reports the seals nothing audits; every harness pair is audited"),
    ["SealPinReportStep"] = EntryPointClass.NotYet(IntegrityMechanism.AuditSealAndReAnswer,
      "reports the origins a given-up repair pins; it logs, the census names the same blockers"),
    ["StreamDispositionStep"] = EntryPointClass.NotYet(IntegrityMechanism.Folds,
      "purges and archives streams by their type's disposition: an era-producing cleanup, applied by the era fixtures where a scenario needs it"),
    ["ArchiveRestoreRequestStep"] = EntryPointClass.NotYet(IntegrityMechanism.RepairAndRedelivery,
      "restores archived streams for an append that awaits them; #2993's chosen fix routes repairs through it"),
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
    ["AddressedDeliveryWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["BacklogAgeWorker"] = EntryPointClass.NotIntegrity("measures backlog age for metrics"),
    ["ClaimWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["CoalesceShipWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["DutyHolderWorker"] = EntryPointClass.NotIntegrity(FLEET),
    ["FailureFlushWorker"] = EntryPointClass.NotIntegrity(WORK),
    ["GatedHostedService"] = EntryPointClass.NotIntegrity("the host's wrapper that starts a worker at its stage"),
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
    ["PerspectiveWorker"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["ReadModelsReadyDriver"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["RebuildBackgroundWorker"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
    ["RebuildPerspectiveCommandReceptor"] = EntryPointClass.NotIntegrity(PERSPECTIVES),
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
    ["MetadataDistillationStep"] = EntryPointClass.NotIntegrity(STORAGE),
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
    ["StrongIdScalarRewriteStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["QueueIndexReindexStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["OnlineTableRewriteStep"] = EntryPointClass.NotIntegrity(STORAGE),
    ["ClaimedEmissionPruneStep"] = EntryPointClass.NotIntegrity(WORK),
    ["LockMaintenanceStep"] = EntryPointClass.NotIntegrity(FLEET),
    ["AuditRebuildRequestReceptor"] = EntryPointClass.NotIntegrity("rebuilds the audit trail's records on request: an application audit, not stream integrity"),
    ["IntegrityCheckpointReceptor"] = EntryPointClass.NotYet(IntegrityMechanism.Checkpoint,
      "records a received checkpoint; the harness records the origin's head through the coordinator call this receptor makes"),
    ["ScheduledIntegritySweepReceptor"] = EntryPointClass.NotYet(IntegrityMechanism.AuditSealAndReAnswer,
      "runs the full-history sweep and the seal re-check on a schedule; off by default, not in the cycle"),
  };
}
