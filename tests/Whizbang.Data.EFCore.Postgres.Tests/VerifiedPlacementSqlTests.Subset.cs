// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3071, #3075: a one-epoch window that does not match with every held event of a bucket counted in may still match with a
/// subset of them: one event of a stream the origin purged whole before it kept positions (#3071), or the held starts of
/// streams whose true epochs differ (#3075). <c>wh_verified_placement_place_subset</c> searches for that subset, bounded,
/// and places it only when it is the one subset of the deficit's size whose digest is the difference, through the same
/// exact proof as 1220: the epoch's fold here with it placed equals the origin's. Past any cap, with no match, or with more
/// than one match, it places nothing and records why. <c>_wh_held_subset_match</c> is the search itself, over digest lanes,
/// so its guards are proven with lanes no real event id would produce.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1311_AHeldSubsetTheDigestDifferenceNamesIsPlacedByVerification.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
public partial class VerifiedPlacementSqlTests {
  private const int SUBSET_CANDIDATES = 24;
  private const int SUBSET_COMBINATIONS = 4096;

  /// <summary>An epoch-2 lane ([20, 30)) whose bucket holds <paramref name="held"/> events without positions, each in its own
  /// stream and answered unknown to the bound, beside positioned fillers; epochs 0 to 2 closed.</summary>
  private static async Task<(Guid Origin, Guid[] Held)> _subsetLaneAsync(NpgsqlConnection conn, int held) {
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var origin = TrackedGuid.New().Value;
    var ids = new Guid[held];
    for (var i = 0; i < held; i++) {
      var stream = TrackedGuid.New().Value;
      ids[i] = await _insertAsync(conn, origin, stream, TYPE, 1, position: null);
      await _unknownAsync(conn, ids[i], BOUND);
      await _foldStreamAsync(conn, stream);
    }
    var filler = TrackedGuid.New().Value;
    var version = 1;
    foreach (var position in new long[] { 1, 2, 12, 21, 24, 31 }) {
      _ = await _insertAsync(conn, origin, filler, TYPE, version++, position);
    }
    await _foldStreamAsync(conn, filler);
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
    return (origin, ids);
  }

  private static async Task<(string Outcome, int Placed)> _placeSubsetAsync(NpgsqlConnection conn, Guid origin, long since, long until,
      (long Lo, long Hi, int Count) answer, int maxCandidates = SUBSET_CANDIDATES, int maxCombinations = SUBSET_COMBINATIONS) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT outcome, placed FROM wh_verified_placement_place_subset(@o, @since, @until, @te, @ty, @lo, @hi, @n, @bound, 0,
        @candidates, @combinations, @now)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue(nameof(since), since);
    cmd.Parameters.AddWithValue(nameof(until), until);
    cmd.Parameters.AddWithValue("te", new[] { TENANT });
    cmd.Parameters.AddWithValue("ty", new[] { TYPE });
    cmd.Parameters.AddWithValue("lo", new[] { answer.Lo });
    cmd.Parameters.AddWithValue("hi", new[] { answer.Hi });
    cmd.Parameters.AddWithValue("n", new[] { answer.Count });
    cmd.Parameters.AddWithValue("bound", BOUND);
    cmd.Parameters.AddWithValue("candidates", maxCandidates);
    cmd.Parameters.AddWithValue("combinations", maxCombinations);
    cmd.Parameters.AddWithValue("now", _now);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.GetString(0), reader.GetInt32(1));
  }

  private static Task<long> _placedOfAsync(NpgsqlConnection conn, params Guid[] ids) =>
    _scalarAsync(conn, $"SELECT count(*) FROM wh_verified_placements WHERE epoch_id = 2 AND event_id = ANY(ARRAY[{string.Join(",", ids.Select(i => $"'{i}'::uuid"))}])");

  private static Task<string> _recordedOutcomeAsync(NpgsqlConnection conn, Guid origin) =>
    _textAsync(conn, $"SELECT string_agg(outcome, ',') FROM wh_verified_placement_subset_outcomes WHERE origin_service_id = '{origin}' AND epoch_id = 2");

  [Test]
  public async Task Subset_TheOneHeldEventTheDifferenceNames_IsPlacedInTheEpoch_AndTheOthersStayHeldAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 5);
    var answer = await _originWindowAsync(conn, origin, 20, 30, held[2]);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, answer);

    await Assert.That(outcome).IsEqualTo("placed");
    await Assert.That(placed).IsEqualTo(1);
    await Assert.That(await _placedOfAsync(conn, held[2])).IsEqualTo(1L);
    await Assert.That(await _placedOfAsync(conn, held[0], held[1], held[3], held[4])).IsEqualTo(0L)
      .Because("only the event the digest difference names belongs in this epoch");
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer)
      .Because("the epoch's fold here, with it placed, is the origin's: the same proof 1220 places by");
    await Assert.That(await _recordedOutcomeAsync(conn, origin)).IsEqualTo("placed");
  }

  [Test]
  public async Task Subset_AllButOneHeldEvent_IsPlacedByTheOneItLeavesOutAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 5);
    var answer = await _originWindowAsync(conn, origin, 20, 30, held[0], held[1], held[3], held[4]);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, answer);

    await Assert.That((outcome, placed)).IsEqualTo(("placed", 4));
    await Assert.That(await _placedOfAsync(conn, held[2])).IsEqualTo(0L).Because("its true epoch is another (#3075)");
  }

  [Test]
  public async Task Subset_NoSubsetTheDifferenceNames_PlacesNothing_AndRecordsWhyAsync() {
    await using var conn = await _openAsync();
    var (origin, _) = await _subsetLaneAsync(conn, 5);
    var (lo, hi, count) = await _windowAsync(conn, origin, 20, 30);
    var before = await _snapshotAsync(conn, origin);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, (lo ^ 7, hi ^ 11, count + 1));

    await Assert.That((outcome, placed)).IsEqualTo(("no-match", 0));
    await Assert.That(await _snapshotAsync(conn, origin)).IsEqualTo(before);
    await Assert.That(await _recordedOutcomeAsync(conn, origin)).IsEqualTo("no-match");
  }

  [Test]
  public async Task Subset_ADigestMatchOfAnotherSize_IsRejected_AndPlacesNothingAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 5);
    // The digest of two held events, with the count of one: the count is part of the proof.
    var (lo, hi, count) = await _originWindowAsync(conn, origin, 20, 30, held[1], held[3]);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, (lo, hi, count - 1));

    await Assert.That((outcome, placed)).IsEqualTo(("no-match", 0));
  }

  /// <summary>
  /// Past the candidate cap nothing is placed on a guess: since #3243 the bucket's whole held set is searched by digest, and
  /// a difference no subset of the deficit's size names places nothing and records why (before #3243 the cap alone did).
  /// </summary>
  [Test]
  public async Task Subset_MoreCandidatesThanTheCap_PlacesNothing_AndRecordsWhyAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 5);
    var (lo, hi, count) = await _originWindowAsync(conn, origin, 20, 30, held[2]);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, (lo ^ 7, hi ^ 11, count), maxCandidates: 4);

    await Assert.That((outcome, placed)).IsEqualTo(("no-match", 0)).Because("never a partial guess past a cap");
    await Assert.That(await _placedOfAsync(conn, held)).IsEqualTo(0L);
    await Assert.That(await _recordedOutcomeAsync(conn, origin)).IsEqualTo("no-match");
  }

  /// <summary>
  /// #3243: a bucket holding more candidates than the cap is no longer skipped: its whole held set is searched by digest,
  /// and the one event the difference names is placed (before #3243 it placed nothing and recorded candidates-over-cap).
  /// </summary>
  [Test]
  public async Task Subset_MoreCandidatesThanTheCap_IsSearchedByDigest_AndPlacesTheOneTheDifferenceNamesAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 5);
    var answer = await _originWindowAsync(conn, origin, 20, 30, held[2]);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, answer, maxCandidates: 4);

    await Assert.That((outcome, placed)).IsEqualTo(("placed", 1)).Because("past the cap the search is by digest, never a guess");
    await Assert.That(await _placedOfAsync(conn, held[2])).IsEqualTo(1L);
    await Assert.That(await _placedOfAsync(conn, held[0], held[1], held[3], held[4])).IsEqualTo(0L);
    await Assert.That(await _recordedOutcomeAsync(conn, origin)).IsEqualTo("placed");
  }

  [Test]
  public async Task Subset_OverCap_PlacesUnambiguousTotalOrChronologicalPrefix_By128BitDigestProofAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 6);

    // 1. All bound-reached candidates together match deficit over cap (e.g., maxCandidates lowered to 4 with deficit=6).
    var allAnswer = await _originWindowAsync(conn, origin, 20, 30, held);
    var (allOutcome, allPlaced) = await _placeSubsetAsync(conn, origin, 20, 30, allAnswer, maxCandidates: 4);
    await Assert.That((allOutcome, allPlaced)).IsEqualTo(("placed", 6));

    // 2. Chronological newest prefix of size 4 (> 3 subset cap) matches over cap cleanly.
    var (origin2, held2) = await _subsetLaneAsync(conn, 8);
    // Space created_at monotonically so oldest 4 and newest 4 are strictly ordered.
    for (var i = 0; i < held2.Length; i++) {
      await _execAsync(conn, $"UPDATE wh_event_store SET created_at = TIMESTAMP WITH TIME ZONE '2026-01-01 00:00:00Z' + interval '{i} minutes' WHERE event_id = '{held2[i]}'");
    }
    var newestFour = held2.Skip(4).ToArray();
    var newestAnswer = await _originWindowAsync(conn, origin2, 20, 30, newestFour);
    var (newOutcome, newPlaced) = await _placeSubsetAsync(conn, origin2, 20, 30, newestAnswer, maxCandidates: 4);
    await Assert.That((newOutcome, newPlaced)).IsEqualTo(("placed", 4));
    await Assert.That(await _placedOfAsync(conn, newestFour)).IsEqualTo(4L);
    await Assert.That(await _placedOfAsync(conn, [.. held2.Take(4)])).IsEqualTo(0L);
  }

  [Test]
  public async Task Subset_AWindowWiderThanOneEpoch_PlacesNothingAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 3);
    var answer = await _originWindowAsync(conn, origin, 10, 30, held[0]);

    await Assert.That(await _placeSubsetAsync(conn, origin, 10, 30, answer)).IsEqualTo(("not-one-epoch", 0));
  }

  // ── the search, over lanes ──────────────────────────────────────────────────────────────────────────────────

  private static async Task<string> _matchAsync(NpgsqlConnection conn, long[] lo, long[] hi, long targetLo, long targetHi, int size,
      int maxCombinations = SUBSET_COMBINATIONS) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT outcome || ':' || COALESCE(array_to_string(picks, ','), '') FROM _wh_held_subset_match(@lo, @hi, @tlo, @thi, @size, @max)";
    cmd.Parameters.AddWithValue(nameof(lo), lo);
    cmd.Parameters.AddWithValue(nameof(hi), hi);
    cmd.Parameters.AddWithValue("tlo", targetLo);
    cmd.Parameters.AddWithValue("thi", targetHi);
    cmd.Parameters.AddWithValue(nameof(size), size);
    cmd.Parameters.AddWithValue("max", maxCombinations);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  [Test]
  public async Task Match_TwoSubsetsOfTheSizeWithTheDigest_IsAmbiguous_AndPicksNoneAsync() {
    await using var conn = await _openAsync();
    // 1^2 = 3^0 ... lanes chosen so {1,2} and {3,0} both XOR to the target 3.
    long[] lanes = [1, 2, 3, 0, 8];

    await Assert.That(await _matchAsync(conn, lanes, lanes, 3, 3, 2)).IsEqualTo("ambiguous:")
      .Because("two subsets of the deficit's size carry the digest: placing either would be a guess");
    await Assert.That(await _matchAsync(conn, lanes, lanes, 8, 8, 1)).IsEqualTo("one:5");
  }

  [Test]
  public async Task Match_ASubsetLargerThanThreeEitherWay_IsOverTheCap_AndPicksNoneAsync() {
    await using var conn = await _openAsync();
    long[] lanes = [1, 2, 4, 8, 16, 32, 64, 128];

    await Assert.That(await _matchAsync(conn, lanes, lanes, 15, 15, 4)).IsEqualTo("subset-size-over-cap:")
      .Because("only subsets of three or fewer, or of all but three or fewer, are searched");
    await Assert.That(await _matchAsync(conn, lanes, lanes, 255 ^ 128 ^ 64, 255 ^ 128 ^ 64, 6)).IsEqualTo("one:1,2,3,4,5,6")
      .Because("six of eight is all but two: the two left out are searched");
  }

  [Test]
  public async Task Match_MoreCombinationsThanTheCap_PicksNoneAsync() {
    await using var conn = await _openAsync();
    long[] lanes = [1, 2, 4, 8, 16, 32];

    await Assert.That(await _matchAsync(conn, lanes, lanes, 3, 3, 2, maxCombinations: 14)).IsEqualTo("combinations-over-cap:")
      .Because("six choose two is fifteen combinations, one past the cap");
    await Assert.That(await _matchAsync(conn, lanes, lanes, 3, 3, 2, maxCombinations: 15)).IsEqualTo("one:1,2");
  }
}
