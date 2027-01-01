// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// One step of a convergence cycle (#3010): a mechanism of the engine, run through its own entry point (the worker's
/// once-method, the maintenance step's cycle, the coordinator call the maintenance worker makes), on the pair's clock, and
/// pumped until the wire between the two services is quiet.
/// </summary>
/// <param name="Name">The step's name in the report.</param>
/// <param name="Mechanism">The integrity mechanism it drives (<see cref="IntegrityMechanism"/>).</param>
/// <param name="EntryPoint">The engine type whose entry point the step calls.</param>
/// <param name="RunAsync">Runs the step once.</param>
internal sealed record ConvergenceStep(
    string Name, IntegrityMechanism Mechanism, Type EntryPoint, Func<ConvergencePair, Task> RunAsync);

/// <summary>
/// The convergence cycle (#3010): every mechanism that moves integrity state, once each, in a fixed order. The order makes a
/// run deterministic; it does not decide the end state, because the runner repeats the cycle until a whole cycle changes
/// nothing (a step that needs another step's result gets it on the next cycle). Besides the workers, the cycle runs the
/// maintenance steps that settle old data, restore archived streams and dispose of streams, on both sides (owner's
/// decision on #3010). The receptors are not steps: they run when the wire delivers what a step sent, through the
/// integrity delivery queue.
/// </summary>
internal static class ConvergenceCycle {
  /// <summary>The steps, in the order a cycle runs them.</summary>
  public static IReadOnlyList<ConvergenceStep> Steps { get; } = [
    // The stream order rule every later step decides positions by (#2994): latched once every live instance of a side
    // orders an origin's events by their origin stream version; a pair with no such instance stays on rule 1.
    .. _onBothSides("stream order gate", IntegrityMechanism.Folds, typeof(StreamOrderGateStep), StreamOrderGateStep.FromServices),
    // #3067: the origin's addressed-delivery hello at its start, which announces its integrity capability; said again by
    // the harness when the origin restarts. No periodic traffic: it runs in the first cycle only.
    new("origin: addressed-delivery hello", IntegrityMechanism.PositionFill, typeof(Whizbang.Core.Addressing.AddressedDeliveryWorker),
      p => p.Cycle == 1 ? p.Harness.SayOriginHelloAsync() : Task.CompletedTask),
    new("origin: close digest epochs", IntegrityMechanism.Folds, typeof(MaintenanceWorker),
      async p => _ = await p.Harness.CloseDigestEpochsAsync(p.Harness.Origin)),
    new("origin: checkpoint", IntegrityMechanism.Checkpoint, typeof(IntegrityCheckpointWorker),
      p => p.Harness.RunOriginCheckpointAsync()),
    new("consumer: close digest epochs", IntegrityMechanism.Folds, typeof(MaintenanceWorker),
      async p => _ = await p.Harness.CloseDigestEpochsAsync(p.Harness.Consumer)),
    new("consumer: audit", IntegrityMechanism.AuditSealAndReAnswer, typeof(IntegrityAuditWorker),
      p => p.Harness.RunConsumerAuditAsync(p.Harness.Options)),
    new("consumer: repair drain", IntegrityMechanism.RepairAndRedelivery, typeof(RepairDrainWorker),
      p => p.Harness.RunConsumerDrainAsync(p.Clock.GetUtcNow())),
    new("consumer: ledger re-check", IntegrityMechanism.Recheck, typeof(IntegrityLedgerRecheckWorker),
      p => p.Harness.RunConsumerRecheckAsync(p.Clock.GetUtcNow())),
    new("consumer: origin-position fill", IntegrityMechanism.PositionFill, typeof(OriginPositionFillStep),
      async p => _ = await p.Harness.RunConsumerPositionFillAsync()),
    new("consumer: verified placement", IntegrityMechanism.Placement, typeof(VerifiedPlacementStep),
      async p => _ = await p.Harness.RunConsumerVerifiedPlacementAsync()),
    new("consumer: integrity exclusions", IntegrityMechanism.Exclusion, typeof(IntegrityExclusionStep),
      async p => _ = await p.Harness.RunConsumerExclusionStepAsync()),
    // The routes the staged metadata distills into hold an event's first hop, which written-here restoration reads as its
    // proof once the staged row is gone; a host runs the distillation in the same maintenance.
    .. _onBothSides("metadata distillation", IntegrityMechanism.Folds, typeof(MetadataDistillationStep),
      _ => new MetadataDistillationStep(NullLogger<MetadataDistillationStep>.Instance)),
    .. _onBothSides("written-here restoration", IntegrityMechanism.Folds, typeof(WrittenHereOriginRestorationStep),
      WrittenHereOriginRestorationStep.FromServices),
    .. _onBothSides("misattributed-origin correction", IntegrityMechanism.Folds, typeof(MisattributedOriginCorrectionStep),
      MisattributedOriginCorrectionStep.FromServices),
    .. _onBothSides("archived position index", IntegrityMechanism.Folds, typeof(ArchivedPositionIndexStep),
      ArchivedPositionIndexStep.FromServices),
    .. _onBothSides("purge marker backfill", IntegrityMechanism.Placement, typeof(PurgeMarkerBackfillStep),
      sp => new PurgeMarkerBackfillStep(NullLogger<PurgeMarkerBackfillStep>.Instance)),
    .. _onBothSides("received-stream re-sequence", IntegrityMechanism.Folds, typeof(ReceivedStreamResequenceStep),
      ReceivedStreamResequenceStep.FromServices),
    .. _onBothSides("superseding history reconcile", IntegrityMechanism.Folds, typeof(SupersedingHistoryReconcileStep),
      SupersedingHistoryReconcileStep.FromServices),
    .. _onBothSides("ephemeral history reclassify", IntegrityMechanism.Folds, typeof(EphemeralHistoryReclassifyStep),
      EphemeralHistoryReclassifyStep.FromServices),
    .. _onBothSides("stream lifecycle backfill", IntegrityMechanism.RepairAndRedelivery, typeof(StreamLifecycleBackfillMaintenanceStep),
      _ => new StreamLifecycleBackfillMaintenanceStep(typeof(WorkCoordinationDbContext))),
    .. _onBothSides("stream digest id-lane backfill", IntegrityMechanism.Folds, typeof(StreamDigestIdLaneBackfillMaintenanceStep),
      _ => new StreamDigestIdLaneBackfillMaintenanceStep(typeof(WorkCoordinationDbContext))),
    .. _onBothSides("doubled digest bucket repair", IntegrityMechanism.Folds, typeof(DoubledDigestBucketRepairMaintenanceStep),
      _ => new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext))),
    .. _onBothSides("archive restore requests", IntegrityMechanism.RepairAndRedelivery, typeof(ArchiveRestoreRequestStep),
      ArchiveRestoreRequestStep.FromServices),
    .. _onBothSides("stream disposition", IntegrityMechanism.Folds, typeof(StreamDispositionStep), StreamDispositionStep.FromServices),
  ];

  /// <summary>
  /// The receptors and workers the harness's wire delivers through, by type name: every integrity message is recorded by the
  /// receiving receptor's deferring wrapper and handled by that side's delivery drain, as a deployed service handles it.
  /// </summary>
  public static IReadOnlyList<string> WireReceptors { get; } = [
    nameof(IntegrityManifestRequestReceptor), nameof(IntegrityManifestReceptor), nameof(BackfillWindowAnswerReceptor),
    nameof(RedeliveryRequestReceptor), nameof(RequestOriginPositionsReceptor), nameof(OriginPositionsAnswerReceptor),
    nameof(IntegrityDeliveryWorker), "IntegrityDeferringReceptor", nameof(IntegrityCheckpointReceptor),
  ];

  /// <summary>
  /// A maintenance step on the origin and on the consumer, each through its own entry point. A step that keeps state across
  /// cycles (a lap, a done flag) keeps one instance per side for the pair's life, as a host keeps it.
  /// </summary>
  private static ConvergenceStep[] _onBothSides(
      string name, IntegrityMechanism mechanism, Type entryPoint, Func<IServiceProvider, IMaintenanceStep> make) => [
    new("origin: " + name, mechanism, entryPoint,
      p => p.Harness.RunMaintenanceStepAsync(p.Harness.Origin, sp => p.StepFor("origin", entryPoint, () => make(sp)), p.Cycle)),
    new("consumer: " + name, mechanism, entryPoint,
      p => p.Harness.RunMaintenanceStepAsync(p.Harness.Consumer, sp => p.StepFor("consumer", entryPoint, () => make(sp)), p.Cycle)),
  ];
}
