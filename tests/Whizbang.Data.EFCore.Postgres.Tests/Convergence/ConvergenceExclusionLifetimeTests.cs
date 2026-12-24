// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The whole engine over an exclusion's lifetime (#3289, #3292): what an operator's exclusion records of where the origin
/// holds an event decides whether the pair converges, and the mark keeps deciding it for as long as the difference it
/// records lasts. Each test runs the pair to its fixed point before and after the change it is about, so the premise is
/// the engine's own result, not a hand-written state.
/// </summary>
/// <docs>resilience/integrity-exclusions#how-long-a-mark-lives</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1596_AnEventTheOriginLostIsNotHeldThere.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1591_AMarkLivesAsLongAsTheDifferenceItRecords.sql</code-under-test>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceExclusionLifetimeTests : EFCoreTestBase {
  private const long WIDTH = 10;
  private const int ORIGIN_HEAD = 45;

  /// <summary>Where the origin loses events: inside its third epoch, [20, 30), which it seals without them.</summary>
  private static readonly long[] _lostAt = [24, 27];

  // ── #3292: an event the origin lost is not held there ──

  /// <summary>
  /// #3292: the origin lost two events it had delivered, before sealing their epoch. The engine finds the consumer's surplus
  /// in that sealed epoch, asks the origin, and records its answer: lost. An operator excludes them; the marks say the
  /// origin does not hold them (state 2), so nothing is taken out of an answer that never counted them, the epoch compares
  /// clean, and the pair converges.
  /// </summary>
  [Test]
  public async Task EventsTheOriginLostInASealedEpoch_OnceAnOperatorExcludesThem_AreNotHeldThere_AndThePairConvergesAsync() {
    var (pair, lost) = await _pairAsync("origin-lost-events-excluded", loseOnTheOrigin: true);
    await using var owned = pair;
    var h = pair.Harness;
    var stuck = await ConvergenceRunner.RunAsync(pair);
    await _assertStuckOnTheLossAsync(h, lost, stuck);

    await EraFixtures.ExcludeByOperatorAsync(h, lost);
    var settled = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(settled.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"the excluded events leave only the consumer's fold, which is all that ever counted them\n{settled.Report}");
    await Assert.That(await _statesAsync(h, lost)).IsEquivalentTo([2, 2])
      .Because("the origin answered them lost: they are not held there");
  }

  /// <summary>
  /// #3292, the deploy repair: the operator excluded the lost events under a release before 1596, which marked them held
  /// (state 1), so the pair stays stuck. Deploying 1596 runs its repair once: a mark whose event the origin answered lost is
  /// restated not held; one whose answer the engine has since let go (an excluded event's surplus check is not kept) is
  /// asked about again, and the origin's answer restates it. Either way the pair converges.
  /// </summary>
  [Test]
  [Arguments("answer-kept")]
  [Arguments("answer-let-go")]
  public async Task MarksRecordedHeldBeforeTheFix_AreRestatedOnDeploy_AndThePairConvergesAsync(string answer) {
    var (pair, lost) = await _pairAsync("origin-lost-events-excluded-before-1596-" + answer, loseOnTheOrigin: true);
    await using var owned = pair;
    var h = pair.Harness;
    await _assertStuckOnTheLossAsync(h, lost, await ConvergenceRunner.RunAsync(pair));
    await EraFixtures.ExcludeAsAnEarlierReleaseDidAsync(h, lost);
    if (answer == "answer-let-go") {
      var earlier = await ConvergenceRunner.RunAsync(pair);
      await Assert.That(earlier.Verdict).IsNotEqualTo(ConvergenceVerdict.Converges)
        .Because($"premise: marks held at an origin that lost the events keep the epoch unmatched\n{earlier.Report}");
      await Assert.That(await _lostAnswersAsync(h, lost)).IsEqualTo(0L)
        .Because("premise: the surplus ask lets go of an excluded event's check, so no answer is left to read");
    }

    var restated = await TwoServiceHarness.CountAsync(h.Consumer, "SELECT _wh_integrity_exclusion_restate_lost(NOW())");
    var settled = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(settled.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"once restated, the marks no longer take the events out of the origin's answer\n{settled.Report}");
    await Assert.That(restated).IsEqualTo(2L).Because("the deploy repair restates both marks");
    await Assert.That(await _statesAsync(h, lost)).IsEquivalentTo([2, 2])
      .Because("the origin's answer, recorded or asked again, says it does not hold them");
  }

  // ── #3289: a mark lives as long as the difference it records ──

  /// <summary>
  /// #3289: the consumer excludes an event its origin holds (state 1), as an operator does when its window will not seal,
  /// and then purges or archives the stream that held it before the window is sealed. The cut removes the consumer's copy;
  /// the origin still counts the event, so the mark must outlive the cut and keep taking it out of the origin's answer, or
  /// the window no longer compares clean when the run first compares it. (A window the pair sealed before a cut is not
  /// compared again in a run, so the cut comes first: that is when a lost mark would show.)
  /// </summary>
  [Test]
  [Arguments("purged")]
  [Arguments("archived")]
  public async Task AnExcludedEventsStream_PurgedOrArchivedByTheConsumer_KeepsItsMark_AndThePairConvergesAsync(string cut) {
    var (pair, _) = await _pairAsync("excluded-event-stream-" + cut, loseOnTheOrigin: false);
    await using var owned = pair;
    var h = pair.Harness;
    var excluded = await _atAsync(h, _lostAt[0]);
    var stream = await _streamOfAsync(h, excluded);
    await EraFixtures.ExcludeByOperatorAsync(h, [excluded]);
    await Assert.That(await _statesAsync(h, [excluded])).IsEquivalentTo([1]).Because("premise: the origin holds it at its position");

    if (cut == "purged") {
      await TwoServiceHarness.ExecuteAsync(h.Consumer,
        "SELECT count(*) FROM wh_purge_streams(ARRAY[@s]::uuid[], FALSE, @p, 0, 'operator', 'an operator purges the stream')",
        ("s", stream), ("p", TrackedGuid.New().Value));
    } else {
      await EraFixtures.ArchiveOnConsumerAsync(h, stream);
    }
    var settled = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because($"precondition: the consumer {cut} the stream");
    await Assert.That(settled.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"the mark outlives the cut, so the origin's answer is still reduced by the event it holds\n{settled.Report}");
    await Assert.That(await _statesAsync(h, [excluded])).IsEquivalentTo([1]).Because("the mark is kept, held at the origin");
  }

  // ── the pair ──

  /// <summary>
  /// The origin writes entries of five streams to position <see cref="ORIGIN_HEAD"/>, and the consumer receives every one
  /// with its position and version; with <paramref name="loseOnTheOrigin"/> the origin then loses the two at
  /// <see cref="_lostAt"/>, before any epoch is sealed.
  /// </summary>
  private async Task<(ConvergencePair Pair, Guid[] Lost)> _pairAsync(string name, bool loseOnTheOrigin) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync(name, ConnectionString, DbContextOptions, types,
      o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    Guid[] streams = [.. Enumerable.Range(0, 5).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, ORIGIN_HEAD,
      n => ConvergenceEmit.Of(streams[n % streams.Length], new EntryAppended(streams[n % streams.Length], n)), emitted);
    _ = await h.DeliverInBatchesAsync(emitted, withStreamVersion: true);
    var lost = new List<Guid>();
    if (loseOnTheOrigin) {
      foreach (var at in _lostAt) {
        lost.Add(await _atAsync(h, at));
      }
      await EraFixtures.LoseOnTheOriginAsync(h, lost);
    }
    return (pair, [.. lost]);
  }

  /// <summary>
  /// The premise of every #3292 test, from the engine's own run: the pair does not converge, its seal stops at the start of
  /// the epoch the lost events lie in, and the origin's answer about each of them is recorded lost.
  /// </summary>
  private static async Task _assertStuckOnTheLossAsync(TwoServiceHarness h, Guid[] lost, ConvergenceResult stuck) {
    await Assert.That(stuck.Verdict).IsNotEqualTo(ConvergenceVerdict.Converges)
      .Because($"premise: the consumer's surplus keeps the sealed epoch unmatched\n{stuck.Report}");
    await Assert.That(await h.SealAsync()).IsEqualTo((_lostAt[0] / WIDTH) * WIDTH)
      .Because($"premise: the seal stops at the start of the epoch that holds the lost events\n{stuck.Report}");
    await Assert.That(await _lostAnswersAsync(h, lost)).IsEqualTo((long)lost.Length)
      .Because($"premise: the engine asked the origin about the surplus, and it answered each event lost\n{stuck.Report}");
  }

  private static Task<long> _lostAnswersAsync(TwoServiceHarness h, Guid[] lost) => TwoServiceHarness.CountAsync(h.Consumer,
    "SELECT count(*) FROM wh_origin_surplus_checks WHERE event_id = ANY(@ids) AND answer = 2", ("ids", lost));

  private static async Task<List<int>> _statesAsync(TwoServiceHarness h, Guid[] ids) {
    var states = new List<int>();
    await using var conn = await IntegrityServiceNode.OpenAsync(h.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_state FROM wh_integrity_exclusions WHERE event_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      states.Add(reader.GetInt16(0));
    }
    return states;
  }

  private static async Task<Guid> _atAsync(TwoServiceHarness h, long position) {
    await using var conn = await IntegrityServiceNode.OpenAsync(h.Origin);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_store WHERE commit_sequence = @p";
    cmd.Parameters.AddWithValue("p", position);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Guid> _streamOfAsync(TwoServiceHarness h, Guid eventId) {
    await using var conn = await IntegrityServiceNode.OpenAsync(h.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_event_store WHERE event_id = @e";
    cmd.Parameters.AddWithValue("e", eventId);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }
}
