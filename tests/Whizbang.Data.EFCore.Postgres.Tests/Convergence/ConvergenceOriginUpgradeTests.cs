// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A mixed-version pair (#3169, #3076): the origin answers placement asks as a release that cannot place composite
/// children (<see cref="TwoServiceRelease.BeforeCompositeChildPlacement"/>), then is upgraded to this build mid-run. Each
/// unknown answer the earlier release gave about a composite child is evidence only that it could not try, so it is never
/// counted toward the unknown-answer bound; after the upgrade the children are asked again at once and every one is placed.
/// </summary>
/// <docs>resilience/stream-integrity#an-answer-counts-only-for-the-questions-its-level-can-answer</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceOriginUpgradeTests : EFCoreTestBase {
  [Test]
  public async Task AnOriginUpgradedMidRun_ReAsksTheChildrenItAnsweredUnknown_PlacesEveryOne_AndNeverCountsTheOldAnswersAsync() {
    await using var pair = await IntegrityEraFixtureTests.EraPairAsync(IntegrityEra.LegacyCompositeChildIds, ConnectionString, DbContextOptions);
    var b = await IntegrityEraFixtureTests.BaseAsync(pair);
    var children = await _holdLegacyChildrenAsync(b);
    var upgrade = new OriginUpgradedMidRun(upgradeAt: 4, children);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [upgrade]));
    var report = $"{string.Join("\n", upgrade.Notes)}\n{result.Report}";

    await Assert.That(upgrade.AnsweredUnknownBeforeTheUpgrade).IsTrue()
      .Because($"the premise: the earlier release was asked and answered the children unknown\n{report}");
    await Assert.That(upgrade.CountedAnswers).IsEqualTo(0)
      .Because($"an earlier release's unknown answer about a composite child never counts toward giving up (#3076)\n{report}");
    await Assert.That(upgrade.AskedAfterTheUpgrade).IsEquivalentTo(children)
      .Because($"every child answered unknown before the upgrade is asked again after it\n{report}");
    await Assert.That(result.Census.Blockers.Where(c => c.Kind.ToString().StartsWith("LegacyChild", StringComparison.Ordinal))).IsEmpty()
      .Because($"every child is placed once the origin can place it\n{report}");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(report);
  }

  /// <summary>
  /// The era's children (#2962) held as a receiver's composite fan-out holds them: under the ids it derived before #2266,
  /// without a position, and stamped as every child the fan-out expands (flags 4).
  /// </summary>
  private static async Task<Guid[]> _holdLegacyChildrenAsync(IntegrityEraFixtureTests.EraBase b) {
    var composite = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var step = ConvergenceEmit.TypeOf<StepRecorded>();
    var copies = await b.H.EmitAsync([.. Enumerable.Range(0, 2).Select(k =>
      ConvergenceEmit.Of(stream, new StepRecorded(stream, k), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, k, step)))]);
    var held = await EraFixtures.HoldChildrenUnderLegacyIdsAsync(b.H, TrackedGuid.New().Value, composite, copies,
      ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 66));
    await TwoServiceHarness.ExecuteAsync(b.H.Consumer,
      "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 4 WHERE event_id = ANY(@ids)", ("ids", held));
    return held;
  }
}

/// <summary>
/// #3169: the origin runs a release that cannot place composite children (before migrations 1191 and 1192) until cycle
/// <c>upgradeAt</c>, when its earlier instance stops and it restarts on this build, saying hello at its new level. Records,
/// for the named children, whether the earlier release answered them unknown, how many answers were counted toward the
/// bound, and which were asked again after the upgrade.
/// </summary>
internal sealed class OriginUpgradedMidRun(int upgradeAt, IReadOnlyList<Guid> children) : ConvergenceCapability {
  private readonly Guid _earlier = TrackedGuid.New().Value;
  private int _asksBeforeTheUpgrade;

  /// <inheritdoc />
  public override string Name => "origin-upgraded-mid-run";

  /// <inheritdoc />
  public override int DisturbedCycles => upgradeAt;

  /// <summary>Whether the earlier release answered any child unknown, recorded as an answer it could not give.</summary>
  public bool AnsweredUnknownBeforeTheUpgrade { get; private set; }

  /// <summary>The most answers any child had counted toward the unknown-answer bound, at any cycle's end.</summary>
  public long CountedAnswers { get; private set; }

  /// <summary>The children asked of the origin after the upgrade.</summary>
  public List<Guid> AskedAfterTheUpgrade { get; } = [];

  /// <inheritdoc />
  public override async Task PrepareAsync(ConvergencePair pair) {
    pair.Harness.OriginRelease = TwoServiceRelease.BeforeCompositeChildPlacement;
    _ = await pair.Harness.RecordHeartbeatAsync(pair.Harness.Origin, _earlier, TwoServiceRelease.BeforeCompositeChildPlacement);
  }

  /// <inheritdoc />
  public override async Task BeforeCycleAsync(ConvergencePair pair, int cycle) {
    if (cycle < upgradeAt) {
      _ = await pair.Harness.RecordHeartbeatAsync(pair.Harness.Origin, _earlier, TwoServiceRelease.BeforeCompositeChildPlacement);
      return;
    }
    if (cycle == upgradeAt) {
      await TwoServiceHarness.StopInstanceAsync(pair.Harness.Origin, _earlier);
      pair.Harness.OriginRelease = TwoServiceRelease.Current;
      await pair.RestartAsync("origin");
      _asksBeforeTheUpgrade = pair.Harness.PositionAsks().Count;
      Notes.Add($"cycle {cycle}: the origin restarted on this build");
    }
  }

  /// <inheritdoc />
  public override Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) =>
    Task.FromResult(!(cycle < upgradeAt && step.EntryPoint == typeof(StreamOrderGateStep) && IsOn(step, "origin")));

  /// <inheritdoc />
  public override async Task AfterCycleAsync(ConvergencePair pair, int cycle) {
    var (unable, counted) = await _answersAsync(pair);
    CountedAnswers = Math.Max(CountedAnswers, counted);
    if (cycle < upgradeAt && unable > 0) {
      AnsweredUnknownBeforeTheUpgrade = true;
    }
    if (cycle >= upgradeAt) {
      AskedAfterTheUpgrade.AddRange([.. pair.Harness.PositionAsks().Skip(_asksBeforeTheUpgrade).SelectMany(a => a.EventIds)
        .Where(children.Contains).Except(AskedAfterTheUpgrade)]);
    }
    Notes.Add($"cycle {cycle}: children's unknown answers the earlier release could not give {unable}, counted {counted}; "
      + $"asked after the upgrade {AskedAfterTheUpgrade.Count} of {children.Count}");
  }

  private async Task<(long Unable, long Counted)> _answersAsync(ConvergencePair pair) {
    var unable = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT COALESCE(sum(unable_answers), 0) FROM wh_origin_position_unknown WHERE event_id = ANY(@ids)", ("ids", children.ToArray()));
    var counted = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT COALESCE(max(answers), 0) FROM wh_origin_position_unknown WHERE event_id = ANY(@ids)", ("ids", children.ToArray()));
    return (unable, counted);
  }
}
