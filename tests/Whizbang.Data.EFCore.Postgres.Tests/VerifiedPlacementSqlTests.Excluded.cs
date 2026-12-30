// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3321: an event an operator excluded that the origin answered unknown is one the origin never counted, or one it purged
/// before it kept per-event positions and still counts in its sealed epoch. The origin's digest tells them apart: the marks
/// whose digest is exactly what the epoch lacks here are counted there. The held-subset search finds them under its own proof
/// and bounds, and their marks record the epoch, so the comparison takes them out of the origin's answer; the others stay
/// unknown.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1670_AnExcludedEventTheOriginStillCountsIsMarkedInItsEpoch.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1671_TheExcludedEventsAnEpochStillCountsAreFoundByDigest.sql</code-under-test>
/// <docs>resilience/integrity-exclusions#an-excluded-event-the-origin-still-counts</docs>
public partial class VerifiedPlacementSqlTests {
  private static string _idArray(params Guid[] ids) => $"ARRAY[{string.Join(",", ids.Select(i => $"'{i}'::uuid"))}]::uuid[]";

  private static async Task _excludeAsync(NpgsqlConnection conn, params Guid[] ids) {
    var marked = await _scalarAsync(conn, $"""
      SELECT count(*) FROM wh_integrity_exclude({_idArray(ids)}, 'the origin answered unknown', 'an operator', NULL, 'consumer', '{_now:O}'::timestamptz)
      WHERE outcome = 'marked'
      """);
    if (marked != ids.Length) {
      throw new InvalidOperationException($"the setup excluded {marked} events, not {ids.Length}");
    }
  }

  private static async Task _unexcludeAsync(NpgsqlConnection conn, params Guid[] ids) => await _execAsync(conn,
    $"SELECT * FROM wh_integrity_unexclude({_idArray(ids)}, 'resolved', 'an operator', NULL, '{_now:O}'::timestamptz)");

  private static Task<long> _marksAsync(NpgsqlConnection conn, int state, params Guid[] ids) => _scalarAsync(conn,
    $"SELECT count(*) FROM wh_integrity_exclusions WHERE origin_state = {state} AND event_id = ANY({_idArray(ids)})");

  /// <summary>The marks proven counted in epoch 2, [20, 30).</summary>
  private static Task<long> _countedInEpochTwoAsync(NpgsqlConnection conn, params Guid[] ids) => _scalarAsync(conn, $"""
    SELECT count(*) FROM wh_integrity_exclusions
    WHERE origin_state = 3 AND counted_from = 20 AND counted_until = 30 AND counted_proven_at IS NOT NULL
      AND origin_commit_sequence IS NULL AND event_id = ANY({_idArray(ids)})
    """);

  /// <summary>What the comparison removes from the origin's answer, one bucket per line: stream, lanes, count.</summary>
  private static Task<string> _adjustmentAsync(NpgsqlConnection conn, Guid origin, string since, string until, bool byStream = false) =>
    _textAsync(conn, $"""
      SELECT COALESCE(string_agg(digest_lo || ':' || digest_hi || ':' || event_count || ':' || pending_count, ','), 'nothing')
      FROM wh_integrity_exclusion_adjustment('{origin}', ARRAY['{TYPE}'], NULL, {since}, {until}, {(byStream ? "true" : "false")})
      """);

  private static async Task<string> _removalOfAsync(NpgsqlConnection conn, params Guid[] ids) {
    var (lo, hi, n) = await _foldOfAsync(conn, ids);
    return $"{lo}:{hi}:{n}:0";
  }

  private static async Task<int> _provenExcludedAsync(NpgsqlConnection conn, Guid origin) => (int)await _scalarAsync(conn,
    $"SELECT excluded::bigint FROM wh_verified_placement_subset_outcomes WHERE origin_service_id = '{origin}' AND epoch_id = 2");

  /// <summary><see cref="_subsetLaneAsync"/>'s lane with every unpositioned event excluded, in id order.</summary>
  private static async Task<(Guid Origin, Guid[] Excluded)> _excludedLaneAsync(NpgsqlConnection conn, int events) {
    var (origin, ids) = await _subsetLaneAsync(conn, events);
    await _excludeAsync(conn, ids);
    // The order the search reads them in: the database's, by id.
    var ordered = (await _textAsync(conn, $"SELECT string_agg(e::text, ',' ORDER BY e) FROM unnest({_idArray(ids)}) AS u(e)"))
      .Split(',').Select(Guid.Parse).ToArray();
    return (origin, ordered);
  }

  [Test]
  [Arguments(new[] { 2 })]
  [Arguments(new[] { 1, 4 })]
  [Arguments(new[] { 0, 1, 2, 3, 4, 5 })]
  public async Task Subset_ExcludedEventsTheOriginStillCounts_AreFoundByDigest_AndMarkedCountedInTheEpochAsync(int[] counted) {
    await using var conn = await _openAsync();
    var (origin, excluded) = await _excludedLaneAsync(conn, 6);
    var stillCounted = counted.Select(i => excluded[i]).ToArray();
    var mine = await _windowAsync(conn, origin, 20, 30);
    var answer = await _originEpochWithAsync(conn, origin, stillCounted);
    await Assert.That(await _marksAsync(conn, 2, excluded)).IsEqualTo(6L).Because("premise: the origin answered every one unknown");
    await Assert.That(await _adjustmentAsync(conn, origin, "20", "30")).IsEqualTo("nothing").Because("premise: nothing is removed for them");

    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    await Assert.That(result).IsEqualTo(("placed", counted.Length, excluded.Length, (int?)counted.Length));
    await Assert.That(await _countedInEpochTwoAsync(conn, stillCounted)).IsEqualTo((long)counted.Length)
      .Because("each mark records the epoch the origin counts its event in, never a position");
    await Assert.That(await _marksAsync(conn, 2, [.. excluded.Except(stillCounted)])).IsEqualTo((long)(excluded.Length - counted.Length))
      .Because("no digest names the others: nothing shows the origin counts them");
    await Assert.That(await _provenExcludedAsync(conn, origin)).IsEqualTo(counted.Length)
      .Because("asked through the call of the previous release, which reaches the same search");
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(mine).Because("they stay excluded: this side's fold never moves");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placements")).IsEqualTo(0L);
    await Assert.That(await _adjustmentAsync(conn, origin, "20", "30")).IsEqualTo(await _removalOfAsync(conn, stillCounted))
      .Because("the origin's answer for the epoch is compared without them, and equals this side's");
    await Assert.That(await _textAsync(conn,
        $"SELECT action || ':' || event_count || ':' || requested_by FROM wh_integrity_exclusion_log WHERE origin_service_id = '{origin}' AND action = 'counted'"))
      .IsEqualTo($"counted:{counted.Length}:held-subset-search").Because("the change of the marks is in the audit log");
    await Assert.That(await _textAsync(conn,
        $"SELECT excluded_count || ':' || pending_count || ':' || unknown_count || ':' || counted_count FROM wh_integrity_exclusion_summary('{origin}')"))
      .IsEqualTo($"6:0:{6 - counted.Length}:{counted.Length}").Because("the two kinds are told apart per origin");
  }

  [Test]
  public async Task Subset_AHeldEventAndAnExcludedOne_TheDifferenceNamesBoth_AreEachSettledTheirWayAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _subsetLaneAsync(conn, 5);
    await _excludeAsync(conn, ids[1], ids[3]);
    var answer = await _originEpochWithAsync(conn, origin, ids[0], ids[3]);

    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    await Assert.That(result).IsEqualTo(("placed", 2, 5, (int?)2));
    await Assert.That(await _placedOfAsync(conn, ids[0])).IsEqualTo(1L).Because("the held event is placed, as before");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placements")).IsEqualTo(1L).Because("an excluded event is never placed");
    await Assert.That(await _countedInEpochTwoAsync(conn, ids[3])).IsEqualTo(1L);
    await Assert.That(await _marksAsync(conn, 2, ids[1])).IsEqualTo(1L);
    var (lo, hi, n) = await _foldOfAsync(conn, ids[3]);
    var (mineLo, mineHi, mineN) = await _windowAsync(conn, origin, 20, 30);
    await Assert.That((mineLo ^ lo, mineHi ^ hi, mineN + n)).IsEqualTo(answer).Because("the origin's epoch less the excluded one is this side's");
  }

  [Test]
  public async Task Subset_AnExcludedEventTheOriginNeverCounted_StaysUnknown_BesideOneItCountsAsync() {
    await using var conn = await _openAsync();
    var (origin, excluded) = await _excludedLaneAsync(conn, 2);

    var first = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, excluded[0]), maxPairs: 100_000);
    // The next audit's answer, adjusted by the marks: the epoch agrees, and the other event explains nothing.
    var next = await _placeSubsetBoundedAsync(conn, origin, await _windowAsync(conn, origin, 20, 30), maxPairs: 100_000);

    await Assert.That(first).IsEqualTo(("placed", 1, 2, (int?)1));
    await Assert.That(next).IsEqualTo(("no-deficit", 0, 0, (int?)0));
    await Assert.That(await _countedInEpochTwoAsync(conn, excluded[0])).IsEqualTo(1L);
    await Assert.That(await _marksAsync(conn, 2, excluded[1])).IsEqualTo(1L)
      .Because("an event the origin never counted is excluded exactly as before: nothing is removed for it");
  }

  [Test]
  public async Task Subset_AHeldEventThatIsTheDifference_IsPlaced_WithoutReadingTheExcludedOnesAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _subsetLaneAsync(conn, 4);
    await _excludeAsync(conn, ids[2], ids[3]);
    var (lo, hi, count) = await _originEpochWithAsync(conn, origin, ids[0]);

    var unexplained = await _placeSubsetBoundedAsync(conn, origin, (lo ^ 5, hi, count), maxPairs: 100_000);
    var result = await _placeSubsetBoundedAsync(conn, origin, (lo, hi, count), maxPairs: 100_000);

    await Assert.That(unexplained).IsEqualTo(("no-match", 0, 4, (int?)1))
      .Because("no event of either kind is the difference: nothing is placed or marked, and every candidate was searched");
    await Assert.That(result).IsEqualTo(("placed", 1, 2, (int?)1)).Because("only the held events were read");
    await Assert.That(await _placedOfAsync(conn, ids[0])).IsEqualTo(1L);
    await Assert.That(await _marksAsync(conn, 2, ids[2], ids[3])).IsEqualTo(2L);
    await Assert.That(await _provenExcludedAsync(conn, origin)).IsEqualTo(0);
  }

  /// <summary>
  /// A bucket can hold far more excluded events than the pair bound lets every pair of be read. Three or four missing are then
  /// searched among as many as the bound allows, nearest in time to the epoch: 14 of 40 at a bound of 100 pairs. All forty were
  /// received before the epoch's positioned events, so those are the last 14.
  /// </summary>
  [Test]
  [Arguments(new[] { 26, 30, 39 }, true, false)]
  [Arguments(new[] { 26, 30, 39 }, true, true)]
  [Arguments(new[] { 25, 30, 39 }, false, false)]
  public async Task Subset_MoreExcludedEventsThanThePairBound_AreSearchedNearestTheEpochFirst_AndSayWhenNoneOfThoseMatchAsync(
      int[] counted, bool found, bool noPositionedEventAtOrPastTheEpoch) {
    await using var conn = await _openAsync();
    var (origin, excluded) = await _excludedLaneAsync(conn, MANY_HELD);
    if (noPositionedEventAtOrPastTheEpoch) {
      await _execAsync(conn, $"DELETE FROM wh_event_store WHERE origin_service_id = '{origin}' AND origin_commit_sequence >= 20");
    }
    var stillCounted = counted.Select(i => excluded[i]).ToArray();
    var answer = await _originEpochWithAsync(conn, origin, stillCounted);

    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100);

    await Assert.That(result).IsEqualTo((found ? "placed" : "search-over-bound", found ? 3 : 0, MANY_HELD, (int?)3));
    await Assert.That(await _countedInEpochTwoAsync(conn, excluded)).IsEqualTo(found ? 3L : 0L);
    await Assert.That(await _countedInEpochTwoAsync(conn, stillCounted)).IsEqualTo(found ? 3L : 0L);
    await Assert.That(await _scalarAsync(conn,
        $"SELECT COALESCE(sum(value), 0)::bigint FROM wh_integrity_health_facts WHERE origin_service_id = '{origin}' AND fact = 'held_subset_search_over_bound'"))
      .IsEqualTo(found ? 0L : 1L).Because("a search that could not decide says so, for a wider bound");
  }

  [Test]
  public async Task Adjustment_RemovesACountedMark_FromAWindowHoldingItsEpochWhole_AndFromTheWholeHistory_ButNoWindowedStreamAsync() {
    await using var conn = await _openAsync();
    var (origin, excluded) = await _excludedLaneAsync(conn, 1);
    _ = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, excluded[0]), maxPairs: 100_000);
    var removal = await _removalOfAsync(conn, excluded[0]);

    foreach (var (since, until) in new[] { ("20", "30"), ("10", "40"), ("0", "NULL"), ("20", "NULL"), ("NULL", "NULL") }) {
      await Assert.That(await _adjustmentAsync(conn, origin, since, until)).IsEqualTo(removal).Because($"[{since}, {until}) holds the epoch whole");
    }
    foreach (var (since, until) in new[] { ("20", "29"), ("21", "40"), ("30", "40"), ("10", "20"), ("30", "NULL") }) {
      await Assert.That(await _adjustmentAsync(conn, origin, since, until)).IsEqualTo("nothing")
        .Because($"[{since}, {until}) does not hold the epoch whole, and where in it the event sat is not known");
    }
    await Assert.That(await _adjustmentAsync(conn, origin, "20", "30", byStream: true)).IsEqualTo("nothing")
      .Because("a windowed stream answer never names a stream purged without its positions");
    await Assert.That(await _adjustmentAsync(conn, origin, "NULL", "NULL", byStream: true)).IsEqualTo(removal)
      .Because("the stream's stored bucket still counts it");
  }

  [Test]
  public async Task Exclude_AnEventPlacedByVerification_IsMarkedCountedInItsEpoch_AndUnexcludePlacesItBackAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 3);
    var answer = await _originEpochWithAsync(conn, origin, held[0]);
    _ = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);
    var heldAnswer = await _heldAnswerAsync(conn, origin);
    var whole = await _wholeAnswerAsync(conn, origin);

    await _excludeAsync(conn, held);

    await Assert.That(await _countedInEpochTwoAsync(conn, held)).IsEqualTo(1L)
      .Because("its placement proved the origin counts it there, so the mark says so at once and the epoch is never short");
    await Assert.That(await _marksAsync(conn, 2, held[1], held[2])).IsEqualTo(2L);
    await Assert.That(await _placedOfAsync(conn, held)).IsEqualTo(0L).Because("an excluded event is in no fold");
    await Assert.That(await _adjustmentAsync(conn, origin, "20", "30")).IsEqualTo(await _removalOfAsync(conn, held[0]));

    await _unexcludeAsync(conn, held);

    await Assert.That(await _placedOfAsync(conn, held[0])).IsEqualTo(1L).Because("the proof its mark kept places it again at once");
    await Assert.That(await _placedOfAsync(conn, held[1], held[2])).IsEqualTo(0L).Because("the others are held again, to be asked about");
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer).Because("the epoch agrees with the origin's again");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 2)).IsTrue();
    await Assert.That(await _heldAnswerAsync(conn, origin)).IsEqualTo(heldAnswer).Because("the held totals are what they were");
    await Assert.That(await _wholeAnswerAsync(conn, origin)).IsEqualTo(whole);
    await Assert.That(await _adjustmentAsync(conn, origin, "20", "30")).IsEqualTo("nothing");
  }

  [Test]
  public async Task Unexclude_ACountedMark_WhoseLanesEpochWidthChanged_LeavesTheEventHeldAsync() {
    await using var conn = await _openAsync();
    var (origin, excluded) = await _excludedLaneAsync(conn, 1);
    _ = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, excluded[0]), maxPairs: 100_000);
    await _execAsync(conn, $"UPDATE wh_integrity_exclusions SET counted_until = 40 WHERE event_id = '{excluded[0]}'");

    await _unexcludeAsync(conn, excluded);

    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placements")).IsEqualTo(0L)
      .Because("the proof names no epoch of the lane's grid");
    await Assert.That(await _heldCountAsync(conn, origin)).IsEqualTo(1L).Because("it is held again, and placed as any held event is");
  }

  [Test]
  public async Task UnknownBuckets_NamesOnlyTheAskedBucketsHoldingAnUnknownMarkAsync() {
    await using var conn = await _openAsync();
    var (origin, excluded) = await _excludedLaneAsync(conn, 1);
    await using var ctx = CreateDbContext();
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    static StreamDigest bucket(string? tenant, string type) => new() { TenantScope = tenant, EventType = type, StreamId = Guid.Empty, DigestLo = 1, DigestHi = 1, EventCount = 1 };
    StreamDigest[] asked = [bucket(TENANT, TYPE), bucket(null, TYPE), bucket(TENANT, "Other.Type")];

    var found = await coordinator.IntegrityBucketsWithUnknownExclusionsAsync(origin, asked);
    var elsewhere = await coordinator.IntegrityBucketsWithUnknownExclusionsAsync(TrackedGuid.New().Value, asked);
    var outcomes = await coordinator.IntegrityPlaceHeldSubsetsInWindowAsync(origin, 20, 30, [await _answerWithAsync(conn, origin, excluded[0])], BOUND,
      TimeSpan.Zero, SUBSET_CANDIDATES, SUBSET_COMBINATIONS, 100_000);
    var after = await coordinator.IntegrityBucketsWithUnknownExclusionsAsync(origin, asked);

    await Assert.That(found).IsEquivalentTo([(TENANT, TYPE)]);
    await Assert.That(elsewhere).IsEmpty();
    await Assert.That(outcomes.Single()).IsEqualTo(new HeldSubsetOutcome(TENANT, TYPE, "placed", 1, Candidates: 1, Deficit: 1, Excluded: 1));
    await Assert.That(after).IsEmpty().Because("a mark proven counted is unknown no more");
  }

  private static async Task<StreamDigest> _answerWithAsync(NpgsqlConnection conn, Guid origin, Guid counted) {
    var (lo, hi, count) = await _originEpochWithAsync(conn, origin, counted);
    return new StreamDigest { TenantScope = TENANT, EventType = TYPE, StreamId = Guid.Empty, DigestLo = lo, DigestHi = hi, EventCount = count };
  }
}
