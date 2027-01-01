// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3345: the origin purged a whole stream on purpose, before a purge kept the stream's digest or positions, so its sealed
/// epoch no longer counts events the consumer still holds with their positions. The consumer's epoch is the origin's plus
/// those events. The origin proves the purge from its own records, the consumer excludes exactly those events by rule, and
/// the seal reaches the origin's head with no operator step. Whatever the origin cannot prove waits for an operator.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1720_AnOriginProvesWhatAPurgeOfAWholeStreamCovered.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1721_ASurplusTheOriginPurgedIsExcludedByRule.sql</code-under-test>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergencePurgedSurplusTests : EFCoreTestBase {
  private const long WIDTH = 10;
  private const int HEAD = 45;
  private const long EPOCH = 20;   // the epoch that holds the purged stream's events
  private const int PURGED_STATE = 4;
  private static readonly long[] _purgedAt = [24, 27];

  [Test]
  public async Task AStreamTheOriginPurged_WhoseEventsItNoLongerCounts_IsExcludedByRule_AndTheSealReachesTheHeadAsync() {
    await using var history = await _historyAsync("purged-surplus", _purgedAt);
    await EraFixtures.PurgeBeforeCutsWereCarriedAsync(history.H, [history.Stream]);

    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await Assert.That(await _marksAsync(history.H)).IsEquivalentTo(_byRule(history.OfTheStream))
      .Because($"exactly the purged stream's events, excluded by the rule, not by an operator\n{result.Report}");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await history.H.SealAsync()).IsGreaterThan(EPOCH + WIDTH).Because(result.Report);
    await Assert.That(await _lostFactAsync(history.H)).IsEqualTo(0L).Because("an event excluded by the rule waits for nobody");
    await Assert.That(await TwoServiceHarness.CountAsync(history.H.Consumer, "SELECT count(*) FROM wh_event_store WHERE event_id = ANY(@e)",
      ("e", history.OfTheStream))).IsEqualTo(2L).Because("an exclusion deletes nothing");
  }

  /// <summary>The same shape with the rule off, or with no purge record at the origin: it waits for an operator, as before.</summary>
  [Test]
  [Arguments("the-setting-off")]
  [Arguments("no-purge-record")]
  [Arguments("only-a-perspective-purged-it")]
  public async Task WithoutTheRuleOrThePurgeRecord_TheEventsWaitForAnOperatorAsync(string without) {
    await using var history = await _historyAsync("purged-surplus-" + without, _purgedAt,
      o => o.OriginPositionFill.ExcludePurgedSurplus = without != "the-setting-off");
    await EraFixtures.PurgeBeforeCutsWereCarriedAsync(history.H, [history.Stream]);
    if (without == "no-purge-record") {
      await TwoServiceHarness.ExecuteAsync(history.H.Origin, "DELETE FROM wh_stream_purge_markers");
    } else if (without == "only-a-perspective-purged-it") {
      await TwoServiceHarness.ExecuteAsync(history.H.Origin, "UPDATE wh_stream_purge_markers SET perspective_name = 'Some+Projection'");
    }

    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await _assertWaitsAsync(history.H, result, EPOCH, lost: 2);
  }

  /// <summary>
  /// A stream purged and then written again, one of whose later events the origin then lost: the purge covered the first
  /// events and not the later one, which is a real loss and waits.
  /// </summary>
  [Test]
  public async Task AStreamPurgedAndWrittenAgain_OnlyTheEventsThePurgeCoveredAreExcludedAsync() {
    await using var history = await _historyAsync("purged-and-written-again", _purgedAt);
    var h = history.H;
    await EraFixtures.PurgeBeforeCutsWereCarriedAsync(h, [history.Stream]);
    var later = new List<Guid>();
    await EraFixtures.FillToAsync(h, 65, n => {
      var stream = n is 6 or 8 ? history.Stream : history.Others[n % history.Others.Length];
      return ConvergenceEmit.Of(stream, new EntryAppended(stream, HEAD + n));
    }, later);
    _ = await h.DeliverInBatchesAsync(later, withStreamVersion: true);
    var lostLater = later[8];
    await EraFixtures.LoseOnTheOriginAsync(h, [lostLater]);

    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await Assert.That(await _marksAsync(h)).IsEquivalentTo(_byRule(history.OfTheStream))
      .Because($"the purge covered the stream's first events only\n{result.Report}");
    await Assert.That(await _lostFactAsync(h)).IsEqualTo(1L).Because($"the later event vanished with no purge that covers it\n{result.Report}");
    await Assert.That(await h.SealAsync()).IsEqualTo(50L)
      .Because($"the seal passes the purged events' epoch and stops at the epoch of the later loss\n{result.Report}");
  }

  /// <summary>An archived stream can come back: its origin answers its events at their positions and nothing is excluded.</summary>
  [Test]
  public async Task AStreamTheOriginArchived_IsNeverExcludedAsync() {
    await using var history = await _historyAsync("archived-stream", _purgedAt);
    await using (var source = Npgsql.NpgsqlDataSource.Create(history.H.Origin.ConnectionString)) {
      var archived = await new PostgresTableArchiveStore(source.OpenConnectionAsync).WriteAsync(
        Whizbang.Core.Archival.ArchiveBatch.WholeStream(history.Stream));
      await Assert.That(archived.Status).IsEqualTo(Whizbang.Core.Archival.ArchiveStatus.ARCHIVED).Because("premise: the origin archived the stream");
    }

    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await Assert.That(await _marksAsync(history.H)).IsEmpty().Because(result.Report);
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  /// <summary>
  /// A purge that carried the stream's digest and kept no positions: the origin still counts the purged event, so excluding it
  /// would leave the epoch short. The bucket's surplus is another event, lost with no record. Neither is excluded.
  /// </summary>
  [Test]
  public async Task AnEventPurgedButStillCountedByTheOrigin_BesideALostOne_IsNotExcludedAsync() {
    await using var history = await _historyAsync("purged-but-counted", _purgedAt);
    var h = history.H;
    await TwoServiceHarness.ExecuteAsync(h.Origin, "UPDATE wh_event_store SET created_at = created_at - INTERVAL '30 days'");
    await EraFixtures.PurgeBeforePositionsWereKeptAsync(h, [history.Stream]);
    await EraFixtures.LoseOnTheOriginAsync(h, [history.Emitted[24]]);   // position 25, another stream's

    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await Assert.That(await _marksAsync(h)).IsEmpty().Because($"the origin still counts what it purged here\n{result.Report}");
    await Assert.That(await h.SealAsync()).IsEqualTo(EPOCH).Because(result.Report);
  }

  /// <summary>
  /// A rolling deploy, origin last: an origin of the release before answers the events unknown and nothing more, so they wait;
  /// once it is upgraded, the daily re-ask is answered with the purge and the pair converges.
  /// </summary>
  [Test]
  public async Task AnOlderOrigin_ProvesNothing_AndOnceUpgradedThePairConvergesAsync() {
    await using var history = await _historyAsync("purged-surplus-older-origin", _purgedAt);
    var h = history.H;
    await EraFixtures.PurgeBeforeCutsWereCarriedAsync(h, [history.Stream]);
    h.OriginRelease = TwoServiceRelease.BeforePurgedAnswer;
    var before = await ConvergenceRunner.RunAsync(history.Pair);
    await _assertWaitsAsync(h, before, EPOCH, lost: 2);

    h.OriginRelease = TwoServiceRelease.Current;
    var after = await ConvergenceRunner.RunAsync(history.Pair);

    await Assert.That(await _marksAsync(h)).IsEquivalentTo(_byRule(history.OfTheStream)).Because(after.Report);
    await Assert.That(after.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(after.Report);
  }

  /// <summary>
  /// An epoch of which the purge left the origin nothing: its answer is quiet, naming no type, so no bucket disagreed and the
  /// surplus was never asked about. It is asked about with an origin count of zero, and settled as any other.
  /// </summary>
  [Test]
  public async Task APurgeThatEmptiedTheOriginsEpoch_IsAskedAbout_AndTheSealReachesTheHeadAsync() {
    await using var history = await _historyAsync("purged-epoch-emptied", [20, 21, 22, 23, 24, 25, 26, 27, 28, 29]);
    await EraFixtures.PurgeBeforeCutsWereCarriedAsync(history.H, [history.Stream]);

    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await Assert.That(await _marksAsync(history.H)).IsEquivalentTo(_byRule(history.OfTheStream)).Because(result.Report);
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  /// <summary>
  /// A type of which the origin counts nothing in the epoch, beside one it still counts there: the answer names only the
  /// latter, so only it is compared. Its purged event is excluded, and the unnamed type does not stop the seal.
  /// </summary>
  [Test]
  public async Task APurgeThatEmptiedOneTypeOfTheEpoch_StillReachesTheHeadAsync() {
    await using var history = await _historyAsync("purged-type-emptied", _purgedAt, lastPurgedIsAnotherType: true);
    await EraFixtures.PurgeBeforeCutsWereCarriedAsync(history.H, [history.Stream]);

    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await Assert.That(await _marksAsync(history.H)).IsEquivalentTo(_byRule([history.OfTheStream[0]])).Because(result.Report);
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  /// <summary>An operator who unexcludes an event keeps it: the rule decides an event once, and never excludes it again.</summary>
  [Test]
  public async Task AnEventAnOperatorUnexcludes_IsNotExcludedByTheRuleAgainAsync() {
    await using var history = await _historyAsync("purged-surplus-unexcluded", _purgedAt);
    var h = history.H;
    await EraFixtures.PurgeBeforeCutsWereCarriedAsync(h, [history.Stream]);
    _ = await ConvergenceRunner.RunAsync(history.Pair);
    await Assert.That((await _marksAsync(h)).Count).IsEqualTo(2).Because("premise: the rule excluded both");

    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_unexclude(@e, 'an operator wants it counted', 'operator', NULL, NOW())", ("e", history.OfTheStream));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_integrity_seals SET sealed_through = @s", ("s", EPOCH));
    var result = await ConvergenceRunner.RunAsync(history.Pair);

    await _assertWaitsAsync(h, result, EPOCH, lost: 2);
  }

  // ── the pair ──

  private sealed record History(ConvergencePair Pair, Guid Stream, Guid[] Others, List<Guid> Emitted, Guid[] OfTheStream) : IAsyncDisposable {
    public TwoServiceHarness H => Pair.Harness;
    public ValueTask DisposeAsync() => Pair.DisposeAsync();
  }

  /// <summary>
  /// The origin writes <see cref="HEAD"/> entries, those at <paramref name="positions"/> in one stream and the rest across
  /// four others, and the consumer receives every one with its position and version, before any epoch is sealed.
  /// </summary>
  private async Task<History> _historyAsync(string name, long[] positions, Action<StreamIntegrityOptions>? configure = null,
      bool lastPurgedIsAnotherType = false) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<ItemStarted>()];
    var pair = await ConvergencePair.CreateAsync(name, ConnectionString, DbContextOptions, types, o => {
      o.MaxAuditWindowSequences = (int)WIDTH;
      configure?.Invoke(o);
    });
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var stream = TrackedGuid.New().Value;
    Guid[] others = [.. Enumerable.Range(0, 4).Select(_ => TrackedGuid.New().Value)];
    var emitted = new List<Guid>();
    await EraFixtures.FillToAsync(h, HEAD, n => {
      var at = positions.Contains(n + 1) ? stream : others[n % others.Length];
      return lastPurgedIsAnotherType && n + 1 == positions[^1]
        ? ConvergenceEmit.Of(at, new ItemStarted(at, n))
        : ConvergenceEmit.Of(at, new EntryAppended(at, n));
    }, emitted);
    _ = await h.DeliverInBatchesAsync(emitted, withStreamVersion: true);
    return new History(pair, stream, others, emitted, [.. positions.Select(p => emitted[(int)p - 1])]);
  }

  private static List<string> _byRule(IEnumerable<Guid> events) => [.. events.Select(e => $"{e}|{PURGED_STATE}|integrity (by rule)")];

  private static async Task _assertWaitsAsync(TwoServiceHarness h, ConvergenceResult result, long seal, long lost) {
    await Assert.That(await _marksAsync(h)).IsEmpty().Because($"nothing is excluded without the origin's proof\n{result.Report}");
    await Assert.That(result.Verdict).IsNotEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await h.SealAsync()).IsEqualTo(seal).Because($"the seal stands at the epoch\n{result.Report}");
    await Assert.That(await _lostFactAsync(h)).IsEqualTo(lost).Because($"each is reported for an operator\n{result.Report}");
  }

  private static Task<long> _lostFactAsync(TwoServiceHarness h) => TwoServiceHarness.CountAsync(h.Consumer,
    "SELECT COALESCE(MAX(value), 0) FROM wh_integrity_health_facts WHERE fact = 'origin_lost_positioned_events'");

  private static async Task<List<string>> _marksAsync(TwoServiceHarness h) {
    await using var conn = await IntegrityServiceNode.OpenAsync(h.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id::text || '|' || origin_state || '|' || marked_by FROM wh_integrity_exclusions";
    List<string> marks = [];
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      marks.Add(reader.GetString(0));
    }
    return marks;
  }
}
