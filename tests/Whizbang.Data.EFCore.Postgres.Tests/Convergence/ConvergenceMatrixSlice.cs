// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Every era and every scenario, run with each capability of the harness on (#3010): live traffic, an older release on
/// either side, a rolling deploy, several tenants with one broken, skewed clocks, restarts during audits, and messages lost
/// in flight. A run must reach what its capability accepts (<see cref="ConvergenceCapability.Accepts"/>): convergence, or for
/// an older peer or a broken tenant a stop at a named blocker, never a seal over a difference and never a loop. A shape the
/// engine cannot settle is red until it can, as it is without the capability; the report says which part is the
/// capability's.
/// </summary>
/// <remarks>
/// Each capability is a slice of its own, a class on a shard of its own (ai-docs/test-sharding.md): a run holds the
/// manifest receptors' per-process gates, so the cells of one process run one at a time, and the whole matrix in one
/// shard did not fit a CI job.
/// </remarks>
/// <docs>resilience/integrity-convergence-harness#capabilities</docs>
public abstract class ConvergenceMatrixSlice : EFCoreTestBase {
  /// <summary>The scenario the tenants capability does not run on, and why.</summary>
  private const string VOLUME_SCENARIO = "seal-re-answer-older-than-the-deduplication-window";

  /// <summary>Every shape the matrix runs: <c>era:&lt;era&gt;</c> or <c>scenario:&lt;name&gt;</c>.</summary>
  public static IEnumerable<Func<string>> Shapes() =>
    IntegrityEras.All.Where(d => d.Fixture is not null).Select(d => "era:" + d.Era)
      .Concat(ConvergenceScenarios.All.Select(s => "scenario:" + s.Name))
      .Select(shape => (Func<string>)(() => shape));

  /// <summary>
  /// Every shape but the volume scenario: the tenants capability places its healthy tenants past the audit's reach, five
  /// audit windows above the broken one, which at that scenario's window of 4,000 is 20,000 events more, a shape the small
  /// ones already cover.
  /// </summary>
  public static IEnumerable<Func<string>> ShapesBelowVolume() =>
    Shapes().Where(s => s() != "scenario:" + VOLUME_SCENARIO);

  /// <summary>Runs one shape with one capability on, and asserts it reaches what the capability accepts.</summary>
  protected async Task RunAsync(string shape, string capability) {
    var with = ConvergenceCapabilities.Make(capability);
    ConvergenceKnownRed.SkipIfRed(shape);
    await using var pair = await _shapeAsync(shape);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [with]));
    // What the capability did, printed for a passing run too: a disturbance that never fired proves nothing.
    Console.WriteLine($"{capability} on {shape}: {result.Verdict}; {string.Join(" | ", with.Notes)}");

    await Assert.That(with.Accepts(result.Verdict)).IsTrue()
      .Because($"{shape} with {capability} must reach {with.Expectation}; it reached {result.Verdict}\n{result.Report}");
  }

  private async Task<ConvergencePair> _shapeAsync(string shape) {
    var (kind, name) = (shape[..shape.IndexOf(':')], shape[(shape.IndexOf(':') + 1)..]);
    return kind == "era"
      ? await IntegrityEraFixtureTests.EraShapeAsync(Enum.Parse<IntegrityEra>(name), ConnectionString, DbContextOptions)
      : await ConvergenceScenarios.All.Single(s => s.Name == name).BuildAsync(ConnectionString, DbContextOptions);
  }
}
