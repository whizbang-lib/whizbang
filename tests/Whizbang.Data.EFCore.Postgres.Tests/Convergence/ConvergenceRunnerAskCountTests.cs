// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3016: the runner counts the requests a cycle sends, kind by kind. A cycle's asks were taken as the tail of one list
/// that held every manifest ask, then every redelivery, then every position ask, past the count before the cycle: each
/// cycle's new manifest asks shifted that boundary, so position asks and redeliveries sent in earlier cycles were counted
/// again as this cycle's, and one request a cycle read as the same request sent two to seven times in it.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#liveness-findings</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceRunnerAskCountTests : EFCoreTestBase {
  /// <summary>
  /// A consumer holding one event its origin never stored: every cycle the audit sends its manifest asks, and the position
  /// fill asks about the one held event at most once (its walk ends the lap, which pauses it for the rest of the cycle). No
  /// cycle sends the same request twice, so the run must not report one.
  /// </summary>
  [Test]
  public async Task OneRequestACycle_BesideTheAuditsManifestAsks_IsNeverReportedAsSentTwiceInACycleAsync() {
    await using var pair = await ConvergencePair.CreateAsync("one-ask-a-cycle", ConnectionString, DbContextOptions,
      [ConvergenceEmit.TypeOf<EntryAppended>()]);
    var h = pair.Harness;
    var stream = TrackedGuid.New().Value;
    var emitted = await h.EmitAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 1)));
    _ = await h.DeliverUnderAsync(emitted[0], TrackedGuid.New().Value, withSequence: false);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(MaxCycles: 6));

    var positionAsks = h.PositionAsks();
    await Assert.That(positionAsks.Count).IsLessThanOrEqualTo(result.CycleLog.Count)
      .Because("precondition: the fill asks at most once a cycle, so no cycle can hold two identical asks");
    await Assert.That(h.ManifestAskRequests().Count).IsGreaterThan(result.CycleLog.Count)
      .Because("precondition: the audit sends manifest asks every cycle, which is what shifted the old count");
    await Assert.That(result.Verdict.Liveness & LivenessFinding.DuplicateAskWithinACycle).IsEqualTo(LivenessFinding.None)
      .Because($"a request is counted in the cycle that sent it, and only there\n{result.Report}");
  }
}
