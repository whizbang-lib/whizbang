// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
/// nothing (a step that needs another step's result gets it on the next cycle). The receptors (manifest requests and
/// answers, redelivery requests and bundles, position asks and answers, window answers) are not steps: they run when the
/// wire delivers what a step sent.
/// </summary>
internal static class ConvergenceCycle {
  /// <summary>The steps, in the order a cycle runs them.</summary>
  public static IReadOnlyList<ConvergenceStep> Steps { get; } = [
    new("origin: close digest epochs", IntegrityMechanism.Folds, typeof(MaintenanceWorker),
      async p => _ = await p.Harness.CloseDigestEpochsAsync(p.Harness.Origin)),
    new("origin: checkpoint", IntegrityMechanism.Checkpoint, typeof(IntegrityCheckpointWorker),
      p => p.Harness.CheckpointAsync()),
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
  ];

  /// <summary>
  /// The receptors the harness's wire delivers to (<see cref="TwoServiceHarness"/>), by type name: what a step sends reaches
  /// the other side's receptor, and its answer comes back the same way.
  /// </summary>
  public static IReadOnlyList<string> WireReceptors { get; } = [
    nameof(IntegrityManifestRequestReceptor), nameof(IntegrityManifestReceptor), nameof(BackfillWindowAnswerReceptor),
    nameof(RedeliveryRequestReceptor), nameof(RequestOriginPositionsReceptor), nameof(OriginPositionsAnswerReceptor),
  ];
}
