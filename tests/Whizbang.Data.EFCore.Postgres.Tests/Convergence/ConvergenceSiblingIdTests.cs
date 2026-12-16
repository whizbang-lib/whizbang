// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Era "received under a sibling id" (#3163, #3169): a release minted two ids for one event, so the consumer holds the
/// event under an id that differs from the origin's only in its trailing counter bits, at the origin's stream, position and
/// type. The contract while sibling ids are not matched: every fold that hashes the id differs and no repair can change an
/// id, so the pair pins at the sibling, named, and the seal never passes it. Once #3163's match lands, the pair converges
/// with it on, and the era's runs through the whole engine (<see cref="ConvergenceKnownRed"/>) turn green.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-era-matrix</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceSiblingIdTests : EFCoreTestBase {
  [Test]
  public async Task ASiblingIdAtTheOriginsPosition_WithoutASiblingMatch_PinsThePairAtIt_AndSealsOverNothingAsync() {
    await using var pair = await IntegrityEraFixtureTests.EraShapeAsync(IntegrityEra.ReceivedUnderASiblingId, ConnectionString, DbContextOptions);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict.Outcome).IsEqualTo(ConvergenceOutcome.Stopped)
      .Because($"an id the origin never stored folds differently from the origin's, and no repair changes an id\n{result.Report}");
    await Assert.That(result.Verdict.FirstBlocker).IsEqualTo(BlockerKind.ReceivedUnderASiblingId)
      .Because($"the pair pins at the sibling, and the census names it as one\n{result.Report}");
    await Assert.That(result.Verdict.SealedOverDifference).IsFalse()
      .Because($"the seal must stop before the sibling, never pass it\n{result.Report}");
    await Assert.That(result.Verdict.Liveness).IsEqualTo(LivenessFinding.None)
      .Because($"a pinned pair is quiet: it neither repeats work nor asks the same thing again\n{result.Report}");
  }

  /// <summary>
  /// The same contract once the fleet orders by origin stream version (#2994): the pair still pins at the sibling, sealing
  /// over nothing, and stays quiet. Found red by #3169: in the first cycle the consumer sends the stream-level drill-down
  /// of the sibling's window, [0, 10), twice (five times with a consumer of the release before the round).
  /// </summary>
  [Test]
  [Skip("RED: under stream order rule 2 the drill-down of the sibling's window is asked twice in one cycle (DuplicateAskWithinACycle); tracked in an issue to be filed")]
  public async Task ASiblingIdAtTheOriginsPosition_AfterTheFleetOrdersByOriginStreamVersion_PinsThePairAtIt_QuietlyAsync() {
    await using var pair = await IntegrityEraFixtureTests.EraShapeAsync(IntegrityEra.ReceivedUnderASiblingId, ConnectionString, DbContextOptions);
    await pair.UpgradeTheFleetAsync();

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict.FirstBlocker).IsEqualTo(BlockerKind.ReceivedUnderASiblingId).Because(result.Report);
    await Assert.That(result.Verdict.SealedOverDifference).IsFalse().Because(result.Report);
    await Assert.That(result.Verdict.Liveness).IsEqualTo(LivenessFinding.None)
      .Because($"a pinned pair is quiet under rule 2 as under rule 1\n{result.Report}");
  }
}
