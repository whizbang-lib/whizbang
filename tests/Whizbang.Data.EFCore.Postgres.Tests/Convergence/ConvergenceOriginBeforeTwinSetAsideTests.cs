// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3264: a rolling deploy in which the consumer is upgraded before its origin. The consumer holds a composite's three
/// children under the ids it derived before #2266, unpositioned, and the origin's own copy of the middle child, positioned,
/// beside its legacy copy (a twin). Every legacy child was already answered unknown to the bound and escalated, and the
/// consumer's upgrade (migration 1552's backfill) made each due at once. The origin still runs the release before #3242,
/// which cannot set the twin aside, so the consumer's first ask is answered unknown for all three, at the level that names
/// composite child ids. Counted, each such answer doubles the twin's siblings' backoff, so by the time the origin is upgraded
/// they wait days more and the epoch they sit in does not match. Not counted (the answering
/// release could not try), they are asked again once the origin answers as the release that sets twins aside: the siblings
/// are placed, the twin is excluded by rule, and the pair seals to the origin's head.
/// </summary>
/// <docs>resilience/stream-integrity#an-answer-counts-only-for-the-questions-its-level-can-answer</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceOriginBeforeTwinSetAsideTests : EFCoreTestBase {
  /// <summary>The answers each child had counted when the consumer was upgraded: the default bound, so each is escalated.</summary>
  private const int ANSWERED_BEFORE = 3;

  [Test]
  public async Task AConsumerUpgradedBeforeItsOrigin_NeverCountsTheOldOriginsUnknownForATwinsSiblings_AndSealsToTheHeadAsync() {
    await using var pair = await ConvergenceScenarios.LegacyChildDuplicateWithADifferentBodyAsync(ConnectionString, DbContextOptions,
      withSiblings: true);
    var (siblings, twin) = await _legacyChildrenAsync(pair);
    // As found after the consumer's upgrade: answered unknown to the bound, escalated, and due at once (1552's backfill).
    await TwoServiceHarness.ExecuteAsync(pair.Harness.Consumer, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      SELECT es.event_id, es.origin_service_id, '-infinity', @answers, now()
      FROM wh_event_store es WHERE es.event_id = ANY(@ids)
      """, ("answers", ANSWERED_BEFORE), ("ids", siblings.Append(twin).ToArray()));
    var upgrade = new OriginBeforeTwinSetAsideUpgradedMidRun(upgradeAt: 8, siblings);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [upgrade]));
    var report = $"{string.Join("\n", upgrade.Notes)}\n{result.Report}";

    await Assert.That(upgrade.AnsweredUnknownBeforeTheUpgrade).IsTrue()
      .Because($"the premise: the earlier release was asked and answered the twin's siblings unknown\n{report}");
    await Assert.That(upgrade.CountedAnswers).IsEqualTo(ANSWERED_BEFORE)
      .Because($"an unknown answer about a twin's sibling from a release that cannot set the twin aside never counts (#3264)\n{report}");
    await Assert.That(result.Census.Blockers).IsEmpty().Because($"every hold is settled once the origin can set the twin aside\n{report}");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(report);
  }

  /// <summary>
  /// #3281: the same pair, but the consumer's re-ask of the twin's composite, on the origin's first answer at the twin level,
  /// probes more composites than one transaction may within its command timeout (<see cref="TwinScanTimeout"/>). Run inside
  /// that answer, it timed out and rolled the answer back, the recorded level with it, so every later answer paid the same
  /// re-ask and was dropped, and the siblings were never placed. Recorded by the answer and run by the fill's cycle in
  /// batches that fit, the answers are applied and the pair seals to the origin's head.
  /// </summary>
  [Test]
  public async Task AnOriginsFirstTwinLevelAnswer_WhoseReaskRunsPastItsTimeoutInOneStatement_IsApplied_AndSealsToTheHeadAsync() {
    // Two twinned composites: the answer that places the siblings leaves both twins' own copies waiting, and the re-ask
    // still probes them, so one statement probes more than one composite.
    await using var pair = await ConvergenceScenarios.LegacyChildDuplicateWithADifferentBodyAsync(ConnectionString, DbContextOptions,
      withSiblings: true, twinnedComposites: 2);
    var (siblings, twins) = await _legacyChildrenOfEachCompositeAsync(pair);
    await TwoServiceHarness.ExecuteAsync(pair.Harness.Consumer, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      SELECT es.event_id, es.origin_service_id, '-infinity', @answers, now()
      FROM wh_event_store es WHERE es.event_id = ANY(@ids)
      """, ("answers", ANSWERED_BEFORE), ("ids", siblings.Concat(twins).ToArray()));
    const int upgradeAt = 8;
    var upgrade = new OriginBeforeTwinSetAsideUpgradedMidRun(upgradeAt, siblings);
    var timeout = new TwinReaskPastItsTimeoutAtTheUpgrade(upgradeAt);

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [upgrade, timeout]));
    var report = $"{string.Join("\n", upgrade.Notes.Concat(timeout.Notes))}\n{result.Report}";

    await Assert.That(timeout.ProbedAtTheUpgrade).IsGreaterThan(timeout.ProbesPerTransaction)
      .Because($"the premise: one statement re-asking every waiting child probes more composites than its timeout allows\n{report}");
    await Assert.That(timeout.LevelAtTheEnd).IsEqualTo(Whizbang.Core.Addressing.IntegrityCapability.SETS_ASIDE_LEGACY_TWINS)
      .Because($"the origin's first answer at the twin level is applied, and its level recorded\n{report}");
    await Assert.That(result.Census.Blockers).IsEmpty().Because($"every hold is settled once the answers are applied\n{report}");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(report);
  }

  /// <summary>The consumer's legacy children of the composite: the two siblings, and the one beside the origin's copy.</summary>
  private static async Task<(Guid[] Siblings, Guid Twin)> _legacyChildrenAsync(ConvergencePair pair) {
    var (siblings, twins) = await _legacyChildrenOfEachCompositeAsync(pair);
    return (siblings, twins.Single());
  }

  /// <summary>The consumer's legacy children of every composite: the siblings, and each one beside the origin's copy.</summary>
  private static async Task<(Guid[] Siblings, Guid[] Twins)> _legacyChildrenOfEachCompositeAsync(ConvergencePair pair) {
    await using var conn = new NpgsqlConnection(pair.Harness.Consumer.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("""
      SELECT event_id, event_type LIKE '%StepStamped%' FROM wh_event_store
      WHERE origin_service_id IS NOT NULL AND origin_commit_sequence IS NULL AND event_type NOT LIKE '%EntryAppended%'
      ORDER BY event_id
      """, conn);
    var (siblings, twins) = (new List<Guid>(), new List<Guid>());
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      (reader.GetBoolean(1) ? twins : siblings).Add(reader.GetGuid(0));
    }
    return ([.. siblings], [.. twins]);
  }
}

/// <summary>
/// #3264: the origin runs the release before #3242 (<see cref="TwoServiceRelease.BeforeTwinSetAside"/>) until cycle
/// <c>upgradeAt</c>, when it restarts on this build. Records whether the earlier release answered the named siblings
/// unknown, and the most answers any of them had counted toward the bound at any cycle's end.
/// </summary>
internal sealed class OriginBeforeTwinSetAsideUpgradedMidRun(int upgradeAt, IReadOnlyList<Guid> siblings) : ConvergenceCapability {
  private long _answeredBefore = -1;

  /// <inheritdoc />
  public override string Name => "origin-before-twin-set-aside-upgraded-mid-run";

  /// <inheritdoc />
  public override int DisturbedCycles => upgradeAt;

  /// <summary>Whether the earlier release answered any sibling unknown.</summary>
  public bool AnsweredUnknownBeforeTheUpgrade { get; private set; }

  /// <summary>The most answers any sibling had counted toward the unknown-answer bound, at any cycle's end.</summary>
  public long CountedAnswers { get; private set; }

  /// <inheritdoc />
  public override async Task PrepareAsync(ConvergencePair pair) {
    pair.Harness.OriginRelease = TwoServiceRelease.BeforeTwinSetAside;
    _answeredBefore = (await _answersAsync(pair)).All;
  }

  /// <inheritdoc />
  public override async Task BeforeCycleAsync(ConvergencePair pair, int cycle) {
    if (cycle == upgradeAt) {
      pair.Harness.OriginRelease = TwoServiceRelease.Current;
      await pair.RestartAsync("origin");
      Notes.Add($"cycle {cycle}: the origin restarted on this build");
    }
  }

  /// <inheritdoc />
  public override async Task AfterCycleAsync(ConvergencePair pair, int cycle) {
    var (all, counted) = await _answersAsync(pair);
    CountedAnswers = Math.Max(CountedAnswers, counted);
    if (cycle < upgradeAt && all > _answeredBefore) {
      AnsweredUnknownBeforeTheUpgrade = true;
    }
    Notes.Add($"cycle {cycle}: the siblings' unknown answers {all} (before the run {_answeredBefore}), counted at most {counted}");
  }

  // Every answer recorded about the siblings (counted or not), and the most any one has counted; a sibling placed has no row.
  private async Task<(long All, long Counted)> _answersAsync(ConvergencePair pair) {
    var ids = siblings.ToArray();
    var all = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT COALESCE(sum(answers + unable_answers), 0) FROM wh_origin_position_unknown WHERE event_id = ANY(@ids)", ("ids", ids));
    var counted = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT COALESCE(max(answers), 0) FROM wh_origin_position_unknown WHERE event_id = ANY(@ids)", ("ids", ids));
    return (all, counted);
  }
}

/// <summary>
/// #3281: from cycle <c>upgradeAt</c>, when the origin first answers at the twin level, the consumer's twin probe is bounded
/// as a command timeout bounds it (<see cref="TwinScanTimeout"/>): one fewer composite per transaction than the twins' own
/// legacy copies waiting on an answer, and the fill's batches read at most that many rows. The answer that places the
/// siblings removes their unknown rows before the re-ask; a twin's copy is answered unknown by every release, so its row
/// stays and the re-ask probes it. Records how many twins the re-ask had to probe at the upgrade and the level the consumer
/// recorded for the origin at the end.
/// </summary>
internal sealed class TwinReaskPastItsTimeoutAtTheUpgrade(int upgradeAt) : ConvergenceCapability {
  /// <inheritdoc />
  public override string Name => "twin-reask-past-its-timeout-at-the-upgrade";

  /// <summary>The twins' own legacy copies, waiting on an answer, the re-ask had to probe when the origin was upgraded.</summary>
  public long ProbedAtTheUpgrade { get; private set; }

  /// <summary>The most composites one transaction probes within the modeled timeout.</summary>
  public int ProbesPerTransaction { get; private set; }

  /// <summary>The integrity level the consumer recorded for the origin at the run's end.</summary>
  public long LevelAtTheEnd { get; private set; }

  /// <inheritdoc />
  public override async Task BeforeCycleAsync(ConvergencePair pair, int cycle) {
    if (cycle != upgradeAt) {
      return;
    }
    var consumer = pair.Harness.Consumer;
    await TwoServiceHarness.ExecuteAsync(consumer, TwinScanTimeout.Install(int.MaxValue));
    ProbedAtTheUpgrade = await TwoServiceHarness.CountAsync(consumer, $"""
      SELECT count(*) FROM wh_origin_position_unknown y
      JOIN wh_event_store s ON s.event_id = y.event_id AND s.origin_service_id = y.origin_service_id
      WHERE y.recorded_at > '-infinity'::timestamptz AND s.origin_commit_sequence IS NULL AND COALESCE(s.flags, 0) & 256 = 0
        AND _wh_origin_child_twin_held(s.event_id, s.origin_service_id)
        AND {TwinScanTimeout.REAL_PROBE}(s.event_id, s.origin_service_id)
      """);
    ProbesPerTransaction = (int)Math.Max(1, ProbedAtTheUpgrade - 1);
    await TwoServiceHarness.ExecuteAsync(consumer, TwinScanTimeout.Install(ProbesPerTransaction));
    pair.Harness.Options.OriginPositionFill.MaxRowsReadPerBatch = ProbesPerTransaction;
    Notes.Add($"cycle {cycle}: {ProbedAtTheUpgrade} waiting twins to probe; a transaction times out past {ProbesPerTransaction}");
  }

  /// <inheritdoc />
  public override async Task AfterCycleAsync(ConvergencePair pair, int cycle) =>
    LevelAtTheEnd = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT COALESCE(max(integrity_level), 0) FROM wh_origin_answers_ids");
}
