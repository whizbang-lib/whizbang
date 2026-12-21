// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3243: past its caps, the held-subset search finds the few events a one-epoch window lacks among many held ones by their
/// digest. A consumer can hold many events of one type without the origin's position, one per stream, spread over many
/// epochs; each sealed epoch lacks only the few that belong there. <c>_wh_held_subset_digest_match</c> finds the one subset
/// of the deficit's size whose digest is the difference by hashing (one pass, a hash join, or a hash join of pairs), bounded
/// by the pairs it reads, and <c>wh_verified_placement_place_subset</c> searches a bucket's whole held set with it past a
/// cap, places only a unique match, and records the deficit, the candidates and why anything else placed nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1560_AHeldSubsetIsFoundByItsDigestPastTheCap.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
public partial class VerifiedPlacementSqlTests {
  /// <summary>Held events in the bucket: well past the default candidate cap of 24.</summary>
  private const int MANY_HELD = 40;

  private static async Task<(string Outcome, int Placed, int Candidates, int? Deficit)> _placeSubsetBoundedAsync(NpgsqlConnection conn,
      Guid origin, (long Lo, long Hi, int Count) answer, int maxPairs) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT outcome, placed, candidates, deficit FROM wh_verified_placement_place_subset_within(@o, 20, 30, @te, @ty, @lo, @hi, @n, @bound,
        0, @candidates, @combinations, @now, @pairs)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("te", new[] { TENANT });
    cmd.Parameters.AddWithValue("ty", new[] { TYPE });
    cmd.Parameters.AddWithValue("lo", new[] { answer.Lo });
    cmd.Parameters.AddWithValue("hi", new[] { answer.Hi });
    cmd.Parameters.AddWithValue("n", new[] { answer.Count });
    cmd.Parameters.AddWithValue("bound", BOUND);
    cmd.Parameters.AddWithValue("candidates", SUBSET_CANDIDATES);
    cmd.Parameters.AddWithValue("combinations", SUBSET_COMBINATIONS);
    cmd.Parameters.AddWithValue("now", _now);
    cmd.Parameters.AddWithValue("pairs", maxPairs);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), await reader.IsDBNullAsync(3) ? null : reader.GetInt32(3));
  }

  [Test]
  [Arguments(new[] { 17 })]
  [Arguments(new[] { 3, 31 })]
  [Arguments(new[] { 0, 22, 39 })]
  [Arguments(new[] { 5, 11, 26, 38 })]
  public async Task Subset_OverTheCap_TheFewHeldEventsTheDifferenceNames_AreFoundByDigest_AndPlacedAsync(int[] missing) {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, MANY_HELD);
    var lacked = missing.Select(i => held[i]).ToArray();
    var answer = await _originWindowAsync(conn, origin, 20, 30, lacked);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, answer);

    await Assert.That((outcome, placed)).IsEqualTo(("placed", missing.Length))
      .Because($"{MANY_HELD} held events are past the candidate cap of {SUBSET_CANDIDATES}; the search by digest still finds the {missing.Length} the epoch lacks");
    await Assert.That(await _placedOfAsync(conn, lacked)).IsEqualTo((long)missing.Length);
    await Assert.That(await _placedOfAsync(conn, [.. held.Except(lacked)])).IsEqualTo(0L)
      .Because("only the events the digest difference names belong in this epoch");
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer)
      .Because("the epoch's fold here, with them placed, is the origin's");
    await Assert.That(await _textAsync(conn,
        $"SELECT outcome || ':' || candidates || ':' || deficit FROM wh_verified_placement_subset_outcomes WHERE origin_service_id = '{origin}' AND epoch_id = 2"))
      .IsEqualTo($"placed:{missing.Length}:{missing.Length}");
  }

  [Test]
  public async Task Subset_OverTheCap_NoSubsetOfTheDeficitsSize_PlacesNothing_AndRecordsNoMatchAsync() {
    await using var conn = await _openAsync();
    var (origin, _) = await _subsetLaneAsync(conn, MANY_HELD);
    var (lo, hi, count) = await _windowAsync(conn, origin, 20, 30);
    var before = await _snapshotAsync(conn, origin);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, (lo ^ 7, hi ^ 11, count + 2));

    await Assert.That((outcome, placed)).IsEqualTo(("no-match", 0))
      .Because("the search by digest read every pair and found no two held events whose digest is the difference");
    await Assert.That(await _snapshotAsync(conn, origin)).IsEqualTo(before);
    await Assert.That(await _recordedOutcomeAsync(conn, origin)).IsEqualTo("no-match");
  }

  [Test]
  public async Task Subset_OverTheCap_PastTheWorkBound_PlacesNothing_RecordsWhy_AndStatesItAsAHealthFactAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, MANY_HELD);
    var answer = await _originWindowAsync(conn, origin, 20, 30, held[4], held[9], held[30]);
    var before = await _snapshotAsync(conn, origin);

    // Three missing among 40 reads 780 pairs; the bound allows 100.
    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100);

    await Assert.That(result).IsEqualTo(("search-over-bound", 0, MANY_HELD, (int?)3))
      .Because("past its bound the search places nothing and says how many it would have searched for how many");
    await Assert.That(await _snapshotAsync(conn, origin)).IsEqualTo(before);
    await Assert.That(await _textAsync(conn,
        $"SELECT outcome || ':' || candidates || ':' || deficit FROM wh_verified_placement_subset_outcomes WHERE origin_service_id = '{origin}' AND epoch_id = 2"))
      .IsEqualTo($"search-over-bound:{MANY_HELD}:3");
    await Assert.That(await _scalarAsync(conn,
        $"SELECT value FROM wh_integrity_health_facts WHERE origin_service_id = '{origin}' AND fact = 'held_subset_search_over_bound'"))
      .IsEqualTo(1L).Because("the integrity health report names the pair while its seal has not passed the epoch");

    // A wider bound places them, and the fact falls back to zero.
    var (widenedOutcome, widenedPlaced, _, _) = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 1_000);
    await Assert.That((widenedOutcome, widenedPlaced)).IsEqualTo(("placed", 3));
    await Assert.That(await _scalarAsync(conn,
        $"SELECT value FROM wh_integrity_health_facts WHERE origin_service_id = '{origin}' AND fact = 'held_subset_search_over_bound'"))
      .IsEqualTo(0L);
  }

  [Test]
  public async Task Subset_TheThirteenArgumentCallOfThePreviousRelease_SearchesByDigestWithTheDefaultBoundAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, MANY_HELD);
    var answer = await _originWindowAsync(conn, origin, 20, 30, held[12], held[33]);

    // _placeSubsetAsync makes the call an earlier release makes: thirteen arguments, four columns.
    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, answer);

    await Assert.That((outcome, placed)).IsEqualTo(("placed", 2));
    await Assert.That(await _placedOfAsync(conn, held[12], held[33])).IsEqualTo(2L);
  }

  /// <summary>Spaces the held events' arrivals a minute apart in the order given, oldest first.</summary>
  private static async Task _arriveInOrderAsync(NpgsqlConnection conn, IReadOnlyList<Guid> held) {
    for (var i = 0; i < held.Count; i++) {
      await _execAsync(conn, $"UPDATE wh_event_store SET created_at = TIMESTAMP WITH TIME ZONE '2026-01-01 00:00:00Z' + interval '{i} minutes' WHERE event_id = '{held[i]}'");
    }
  }

  [Test]
  public async Task Subset_OverTheCap_ASubsetLargerThanFourEitherWay_IsStillPlacedByTheChronologicalPrefixAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 12);
    await _arriveInOrderAsync(conn, held);
    var newestSix = held.Skip(6).ToArray();
    var answer = await _originWindowAsync(conn, origin, 20, 30, newestSix);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, answer, maxCandidates: 4);

    await Assert.That((outcome, placed)).IsEqualTo(("placed", 6))
      .Because("six either way is past the search by digest, and the newest six by arrival are the difference");
    await Assert.That(await _placedOfAsync(conn, newestSix)).IsEqualTo(6L);
    await Assert.That(await _placedOfAsync(conn, [.. held.Take(6)])).IsEqualTo(0L);
  }

  [Test]
  public async Task Subset_OverTheCap_PastTheWorkBound_TheOldestPrefixThatIsTheDifference_IsStillPlacedAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, MANY_HELD);
    await _arriveInOrderAsync(conn, held);
    var oldestThree = held.Take(3).ToArray();
    var answer = await _originWindowAsync(conn, origin, 20, 30, oldestThree);

    var (outcome, placed, _, _) = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100);

    await Assert.That((outcome, placed)).IsEqualTo(("placed", 3))
      .Because("a search stopped at its bound leaves the O(N) checks, and the oldest three by arrival are the difference");
    await Assert.That(await _placedOfAsync(conn, oldestThree)).IsEqualTo(3L);
  }

  /// <summary>
  /// #3243: the work coordinator's call passes the pair bound and reads each bucket's candidates and deficit; a window wider
  /// than one epoch searches nothing and reads neither.
  /// </summary>
  [Test]
  public async Task Coordinator_PassesThePairBound_AndReadsEachBucketsCandidatesAndDeficit_NoneOutsideOneEpochAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, MANY_HELD);
    var (lo, hi, count) = await _originWindowAsync(conn, origin, 20, 30, held[4], held[9], held[30]);
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    StreamDigest[] buckets = [new() { TenantScope = TENANT, EventType = TYPE, StreamId = Guid.Empty, DigestLo = lo, DigestHi = hi, EventCount = count }];

    var bounded = await coordinator.IntegrityPlaceHeldSubsetsInWindowAsync(origin, 20, 30, buckets, BOUND, TimeSpan.Zero,
      SUBSET_CANDIDATES, SUBSET_COMBINATIONS, maxPairs: 100);
    var wide = await coordinator.IntegrityPlaceHeldSubsetsInWindowAsync(origin, 10, 30, buckets, BOUND, TimeSpan.Zero,
      SUBSET_CANDIDATES, SUBSET_COMBINATIONS, maxPairs: 100_000);

    await Assert.That(bounded.Single()).IsEqualTo(new HeldSubsetOutcome(TENANT, TYPE, HeldSubsetOutcome.SEARCH_OVER_BOUND, 0, MANY_HELD, 3))
      .Because("the bound reaches the search, and the bucket's candidates and deficit come back with its outcome");
    await Assert.That(wide.Single()).IsEqualTo(new HeldSubsetOutcome(TENANT, TYPE, "not-one-epoch", 0, 0, null))
      .Because("a window wider than one epoch reads no held set and has no deficit");
  }

  // ── the search, over lanes ──────────────────────────────────────────────────────────────────────────────────

  private static async Task<string> _digestMatchAsync(NpgsqlConnection conn, long[] lanes, long target, int size, int maxPairs = 100_000) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT outcome || ':' || COALESCE(array_to_string(picks, ','), '') FROM _wh_held_subset_digest_match(@lo, @hi, @t, @t, @size, @max)";
    cmd.Parameters.AddWithValue("lo", lanes);
    cmd.Parameters.AddWithValue("hi", lanes);
    cmd.Parameters.AddWithValue("t", target);
    cmd.Parameters.AddWithValue(nameof(size), size);
    cmd.Parameters.AddWithValue("max", maxPairs);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Twelve lanes, each one bit, so every subset has its own digest.</summary>
  private static readonly long[] _bits = [.. Enumerable.Range(0, 12).Select(i => 1L << i)];

  private static long _xorOf(IEnumerable<int> picks) => picks.Aggregate(0L, (x, p) => x ^ _bits[p - 1]);

  [Test]
  [Arguments(new int[0])]
  [Arguments(new[] { 7 })]
  [Arguments(new[] { 2, 11 })]
  [Arguments(new[] { 1, 6, 12 })]
  [Arguments(new[] { 3, 4, 8, 10 })]
  [Arguments(new[] { 1, 2, 3, 5, 6, 7, 9, 11 })]
  [Arguments(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 })]
  [Arguments(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 })]
  public async Task DigestMatch_FindsTheOneSubsetOfEachSizeUpToFour_EitherWay_ByHashingAsync(int[] picks) {
    await using var conn = await _openAsync();

    await Assert.That(await _digestMatchAsync(conn, _bits, _xorOf(picks), picks.Length)).IsEqualTo("one:" + string.Join(",", picks))
      .Because("the subset, or the set it leaves out when that is smaller, is found by its digest");
  }

  [Test]
  [Arguments(new long[] { 5, 5, 9 }, 5L, 1)]
  [Arguments(new long[] { 1, 2, 4, 7 }, 3L, 2)]
  [Arguments(new long[] { 1, 2, 4, 8, 9, 6 }, 7L, 3)]
  [Arguments(new long[] { 1, 2, 4, 8, 16, 17, 32, 46 }, 15L, 4)]
  [Arguments(new long[] { 1, 2, 4, 8, 16, 17, 32, 46, 64 }, 79L, 5)]
  public async Task DigestMatch_TwoSubsetsOfTheSizeWithTheDigest_AreAmbiguous_AndPickNoneAsync(long[] lanes, long target, int size) {
    await using var conn = await _openAsync();

    await Assert.That(await _digestMatchAsync(conn, lanes, target, size)).IsEqualTo("ambiguous:")
      .Because("a digest two subsets share proves neither");
  }

  [Test]
  public async Task DigestMatch_NoSubset_LargerThanFourEitherWay_OrPastTheBound_PicksNoneAndSaysWhyAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await _digestMatchAsync(conn, _bits, _xorOf([1, 2]), 3)).IsEqualTo("none:")
      .Because("no three lanes fold to a digest of two");
    await Assert.That(await _digestMatchAsync(conn, _bits, 1, 0)).IsEqualTo("none:")
      .Because("the empty subset folds to zero only");
    await Assert.That(await _digestMatchAsync(conn, _bits, 0, -1)).IsEqualTo("none:");
    await Assert.That(await _digestMatchAsync(conn, _bits, 0, 13)).IsEqualTo("none:");
    await Assert.That(await _digestMatchAsync(conn, _bits, _xorOf([1, 2, 3, 4, 5]), 5)).IsEqualTo("subset-size-over-cap:")
      .Because("five either way is past what hashing pairs can find");
    await Assert.That(await _digestMatchAsync(conn, _bits, _xorOf([1, 2, 3]), 3, maxPairs: 65)).IsEqualTo("search-over-bound:")
      .Because("three among twelve reads 66 pairs");
    await Assert.That(await _digestMatchAsync(conn, _bits, _xorOf([1, 2, 3]), 3, maxPairs: 66)).IsEqualTo("one:1,2,3");
    await Assert.That(await _digestMatchAsync(conn, _bits, _xorOf([4, 9]), 2, maxPairs: 0)).IsEqualTo("one:4,9")
      .Because("one or two missing reads no pairs, so no bound stops it");
    await Assert.That(await _digestMatchAsync(conn, [], 0, 0)).IsEqualTo("one:");
  }
}
