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
