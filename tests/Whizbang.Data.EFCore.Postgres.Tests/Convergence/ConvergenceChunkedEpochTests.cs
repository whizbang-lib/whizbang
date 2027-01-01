// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3293 in the convergence harness: a sealed epoch holding more owned (tenant, type) buckets than one manifest chunk
/// carries (<see cref="ConvergenceScenarios.SEALED_EPOCH_RICHER_THAN_ONE_CHUNK"/>). With this release on both sides the
/// scenario's gate (<see cref="ConvergenceScenarioTests"/>) requires convergence: the chunks of the epoch's answer are
/// assembled and certify it. An origin on an earlier release names no answer in its chunks, so the epoch can only stay
/// uncertified: the seal must hold at the epoch, with the stop that says why, never certify it from a partial set.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
/// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceChunkedEpochTests : EFCoreTestBase {
  [Test]
  public async Task AnEarlierOrigin_LeavesTheSealHeldAtTheEpochRicherThanOneChunk_WithItsStop_NeverCertifyingItAsync() {
    await using var pair = await ConvergenceScenarios.SealedEpochRicherThanOneChunkAsync(ConnectionString, DbContextOptions);
    var earlier = new EarlierReleasePeer("origin");

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [earlier]));

    await Assert.That(result.Verdict.SealedOverDifference).IsFalse().Because($"nothing is certified from a partial set\n{result.Report}");
    await Assert.That(result.Census.Sealed).IsFalse()
      .Because($"an earlier origin's chunks name no answer, so the epoch is never certified\n{result.Report}");
    await Assert.That(result.Census.FirstBlocker).IsEqualTo(BlockerKind.EpochAnswerOverOneChunk)
      .Because($"the census names the epoch over one chunk as what holds the seal\n{result.Report}");
    await Assert.That(earlier.Accepts(result.Verdict)).IsTrue()
      .Because($"an earlier peer may stop, at a named blocker\n{result.Report}");
    var stop = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT COUNT(*) FROM wh_integrity_seal_stops WHERE origin_service_id = @o AND reason = @r AND stop_from = @s",
      ("o", pair.Harness.OriginId), ("r", IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK), ("s", result.Census.Seal));
    await Assert.That(stop).IsEqualTo(1L).Because($"the consumer recorded the stop at the seal, for the health report\n{result.Report}");
  }
}
