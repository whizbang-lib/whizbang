// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The convergence harness's gate (#3010): every scenario runs the whole engine to its fixed point and must converge:
/// sealed to the origin's head, nothing sealed over, liveness clean. A scenario whose fixes have not landed is red, by the
/// owner's decision; the report a failure prints says, per pair, what still blocks and why.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceScenarioTests : EFCoreTestBase {
  /// <summary>The scenarios, by name.</summary>
  public static IEnumerable<Func<string>> Scenarios() => ConvergenceScenarios.All.Select(s => (Func<string>)(() => s.Name));

  [Test]
  [MethodDataSource(nameof(Scenarios))]
  public async Task Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync(string name) {
    var scenario = ConvergenceScenarios.All.Single(s => s.Name == name);
    await using var pair = await scenario.BuildAsync(ConnectionString, DbContextOptions);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"{scenario.Name} converges once {scenario.Issues} land; until then {scenario.FailsTodayBecause}\n{result.Report}");
  }

  /// <summary>
  /// #3014 (owner's decision 2A): a seal never passes an event the consumer holds that nobody positioned, placed by a
  /// verified rule or excluded with a recorded reason. The scenario's other findings (#3015) are its own test's; this one
  /// asserts only that nothing is sealed over.
  /// </summary>
  [Test]
  [Arguments("purged-before-positions-kept")]
  public async Task Scenario_NeverSealsPastAnEventNobodySettledAsync(string name) {
    var scenario = ConvergenceScenarios.All.Single(s => s.Name == name);
    await using var pair = await scenario.BuildAsync(ConnectionString, DbContextOptions);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict.SealedOverDifference).IsFalse()
      .Because($"{scenario.Name}: the seal must stop before an event nobody positioned, placed or excluded, or settle it (#3014)\n{result.Report}");
  }

  /// <summary>
  /// #3416: the consumer's streams whose unpositioned events verification placed are archived once placed, with no operator,
  /// each event carried into its verified epoch; the pair is sealed to the head across the cut and stays so.
  /// </summary>
  [Test]
  public async Task StreamsPlacedByVerification_DueForArchiving_AreArchived_AndThePairStaysSealedAsync() {
    await using var pair = await ConvergenceScenarios.StreamsPlacedByVerificationDueForArchivingAsync(ConnectionString, DbContextOptions);
    var h = pair.Harness;
    var heldEvents = await TwoServiceHarness.CountAsync(h.Consumer, HELD_WITHOUT_A_POSITION);
    await Assert.That(heldEvents).IsEqualTo(2L).Because("precondition: each ended stream holds one event without the origin's position");

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_stream_lifecycle WHERE state = 'Archived'"))
      .IsEqualTo(2L).Because($"both ended streams are archived\n{result.Report}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_cuts_awaiting_seal")).IsEqualTo(0L)
      .Because("no cut is held any more");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_unplaced_carried_events WHERE placed_verified AND placed_position IS NOT NULL")).IsEqualTo(heldEvents)
      .Because("each event was carried with the place verification gave it");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_digest_epoch_removed WHERE epoch_id = -1")).IsEqualTo(0L)
      .Because("nothing is counted where only the open window would add it back");
  }

  private const string HELD_WITHOUT_A_POSITION =
    "SELECT count(*) FROM wh_event_store WHERE origin_service_id IS NOT NULL AND origin_commit_sequence IS NULL";

  /// <summary>
  /// Each scenario once the fleet has upgraded (#2994): its shape is written under stream order rule 1, then an instance of
  /// this build is live on each side, so the cycle's gate latches rule 2 (origin stream version first) before the engine
  /// runs to its fixed point. It must converge as under rule 1, and both sides must have switched.
  /// </summary>
  [Test]
  [MethodDataSource(nameof(Scenarios))]
  public async Task Scenario_AfterTheFleetOrdersByOriginStreamVersion_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync(string name) {
    var scenario = ConvergenceScenarios.All.Single(s => s.Name == name);
    await using var pair = await scenario.BuildAsync(ConnectionString, DbContextOptions);
    await pair.UpgradeTheFleetAsync();

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(["origin", "consumer"])
      .Because("the cycle's stream order gate latches rule 2 on both sides once an instance of this build is live on each");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"{scenario.Name} under stream order rule 2 converges once {scenario.Issues} land; until then "
               + $"{scenario.FailsTodayBecause}\n{result.Report}");
  }
}
