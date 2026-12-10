// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The convergence harness's gate (#3010): every scenario runs the whole engine to its fixed point and must reach the
/// verdict it records. A scenario whose fix has not landed records the blocker its issue names, so this suite is green on a
/// branch without the fix and red the moment a change moves the pair (forward to convergence, or to a different blocker),
/// until the change records the new verdict. The report a failure prints says, per pair, what still blocks and why.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
[Category("Integration")]
[Category("Shard5")]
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

    await Assert.That(result.Verdict).IsEqualTo(scenario.Expected)
      .Because($"{scenario.Name} ({scenario.Issues}) must reach its recorded verdict\n{result.Report}");
  }
}
