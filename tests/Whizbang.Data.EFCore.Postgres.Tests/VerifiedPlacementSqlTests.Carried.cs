// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3265: events this service received without the origin's position and then cut are carried, unplaced, with their removal
/// parked at epoch -1, which no window counts. When the origin purged them without keeping positions it answers unknown
/// forever, so no position ever moves them out. The held-subset search considers them beside the events the store still
/// holds, under the same proof (the subset's size is the deficit and its 128-bit digest is the difference) and the same
/// uniqueness rule, and moves the ones it proves from epoch -1 into the epoch, marking each placed by verification.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1574_ACarriedEventTheOriginCannotPositionIsPlacedByItsDigest.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-carried-event-the-origin-cannot-position-is-placed-by-its-digest</docs>
public partial class VerifiedPlacementSqlTests {
  /// <summary>
  /// <see cref="_subsetLaneAsync"/>'s lane with the streams of the events at <paramref name="carry"/> cut: those events leave
  /// the store and are carried, unplaced, at epoch -1, still answered unknown to the bound.
  /// </summary>
  private static async Task<(Guid Origin, Guid[] Held, Guid[] Carried)> _carriedLaneAsync(NpgsqlConnection conn, int events,
      params int[] carry) {
    var (origin, ids) = await _subsetLaneAsync(conn, events);
    var carried = carry.Select(i => ids[i]).ToArray();
    foreach (var id in carried) {
      var stream = await _textAsync(conn, $"SELECT stream_id::text FROM wh_event_store WHERE event_id = '{id}'");
      _ = await _textAsync(conn, $"SELECT archive_status FROM wh_archive_stream('{stream}'::uuid, NULL, 'test://archive')");
      // The walk asks for a carried event as for a held one; the origin, which purged it without its position, answers
      // unknown to the bound again.
      await _execAsync(conn, $"""
        INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers) VALUES ('{id}', '{origin}', NOW(), {BOUND})
        ON CONFLICT (event_id) DO UPDATE SET answers = EXCLUDED.answers
        """);
    }
    var recorded = await _scalarAsync(conn,
      $"SELECT count(*) FROM wh_unplaced_carried_events WHERE origin_service_id = '{origin}' AND placed_position IS NULL");
    if (recorded != carried.Length) {
      throw new InvalidOperationException($"the setup carried {recorded} events unplaced, not {carried.Length}");
    }
    return (origin, [.. ids.Except(carried)], carried);
  }

  /// <summary>What the origin answers for epoch 2 when it holds these events there besides this service's fold of it.</summary>
  private static Task<(long Lo, long Hi, int Count)> _originEpochWithAsync(NpgsqlConnection conn, Guid origin, params Guid[] ids) =>
    _originWindowAsync(conn, origin, 20, 30, ids);

  private static Task<long> _carriedPlacedInEpochTwoAsync(NpgsqlConnection conn, params Guid[] ids) => _scalarAsync(conn, $"""
    SELECT count(*) FROM wh_unplaced_carried_events
    WHERE placed_verified AND placed_position = 20 AND placed_at IS NOT NULL
      AND event_id = ANY(ARRAY[{string.Join(",", ids.Select(i => $"'{i}'::uuid"))}]::uuid[])
    """);

  private static Task<long> _carriedUnplacedOfAsync(NpgsqlConnection conn, params Guid[] ids) => _scalarAsync(conn, $"""
    SELECT count(*) FROM wh_unplaced_carried_events
    WHERE placed_position IS NULL AND NOT placed_verified AND event_id = ANY(ARRAY[{string.Join(",", ids.Select(i => $"'{i}'::uuid"))}]::uuid[])
    """);

  /// <summary>The origin's removed rows, epoch by epoch: count and both lanes, with the positions each says it covers.</summary>
  private static Task<string> _removedRowsAsync(NpgsqlConnection conn, Guid origin) => _textAsync(conn, $"""
    SELECT COALESCE(string_agg(epoch_id || ':' || removed_count || ':' || removed_lo || ':' || removed_hi || ':'
                               || COALESCE(removed_from::text, '-') || '-' || COALESCE(removed_through::text, '-'), ',' ORDER BY epoch_id), '')
    FROM wh_digest_epoch_removed WHERE origin_service_id = '{origin}'
    """);

  private static Task<string> _wholeAnswerAsync(NpgsqlConnection conn, Guid origin) => _textAsync(conn,
    $"SELECT string_agg(digest_lo || ':' || digest_hi || ':' || event_count, ',') FROM compute_type_digests_epoch('{origin}', ARRAY['{TYPE}'], NOW(), 0)");

  private static async Task<(long Lo, long Hi, int Count)> _foldOfAsync(NpgsqlConnection conn, params Guid[] ids) {
    long lo = 0, hi = 0;
    foreach (var id in ids) {
      lo ^= await _scalarAsync(conn, $"SELECT _wh_digest_lane('{id}', 0)");
      hi ^= await _scalarAsync(conn, $"SELECT _wh_digest_lane('{id}', 1)");
    }
    return (lo, hi, ids.Length);
  }

  [Test]
  [Arguments(new[] { 2 })]
  [Arguments(new[] { 1, 4 })]
  [Arguments(new[] { 0, 1, 2, 3, 4, 5 })]
  public async Task Subset_CarriedEventsTheOriginCannotPosition_TheOnesTheDifferenceNames_MoveFromEpochMinusOneIntoTheEpochAsync(int[] missing) {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 6, 0, 1, 2, 3, 4, 5);
    var lacked = missing.Select(i => carried[i]).ToArray();
    var answer = await _originEpochWithAsync(conn, origin, lacked);
    var whole = await _wholeAnswerAsync(conn, origin);

    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    await Assert.That(result).IsEqualTo(("placed", missing.Length, carried.Length, (int?)missing.Length))
      .Because("the carried events are searched beside the held ones, and the ones the digest difference names are placed");
    await Assert.That(await _carriedPlacedInEpochTwoAsync(conn, lacked)).IsEqualTo((long)missing.Length)
      .Because("each is marked placed by verification at its epoch's first position, never at a position the origin gave");
    await Assert.That(await _carriedUnplacedOfAsync(conn, [.. carried.Except(lacked)])).IsEqualTo((long)(carried.Length - missing.Length))
      .Because("only the events the digest difference names belong in this epoch");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_verified_placements")).IsEqualTo(0L)
      .Because("a carried event is not in the store: its placement is its removal's, not a held row's");
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer)
      .Because("the epoch's fold here, with their removal moved into it, is the origin's");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 2)).IsTrue().Because("the sealed epoch is refolded with them");
    await Assert.That(await _wholeAnswerAsync(conn, origin)).IsEqualTo(whole)
      .Because("placing moves their removal between epochs: the whole answer never changes");
    var left = carried.Except(lacked).ToArray();
    var expectedLeft = left.Length == 0 ? "" : $"-1:{left.Length}:{(await _foldOfAsync(conn, left)).Lo}:{(await _foldOfAsync(conn, left)).Hi}:---,";
    var (lo, hi, n) = await _foldOfAsync(conn, lacked);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo($"{expectedLeft}2:{n}:{lo}:{hi}:20-29")
      .Because("their part leaves the epoch -1 row (which goes once empty) for the epoch's, which says only that they sat in it");
  }

  [Test]
  public async Task Subset_AHeldEventAndACarriedOne_TheDifferenceNamesBoth_AreEachPlacedTheirWayAsync() {
    await using var conn = await _openAsync();
    var (origin, held, carried) = await _carriedLaneAsync(conn, 5, 1, 3);
    var answer = await _originEpochWithAsync(conn, origin, held[0], carried[1]);

    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    await Assert.That(result).IsEqualTo(("placed", 2, 5, (int?)2));
    await Assert.That(await _placedOfAsync(conn, held[0])).IsEqualTo(1L).Because("the held event is placed as a held row is");
    await Assert.That(await _placedOfAsync(conn, [.. held.Skip(1)])).IsEqualTo(0L);
    await Assert.That(await _carriedPlacedInEpochTwoAsync(conn, carried[1])).IsEqualTo(1L).Because("the carried one by its removal");
    await Assert.That(await _carriedUnplacedOfAsync(conn, carried[0])).IsEqualTo(1L);
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer);
  }

  [Test]
  public async Task Subset_CarriedEventsNoSubsetOfTheDeficitsSizeMatches_PlaceNothing_AndEpochMinusOneStaysAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 4, 0, 1, 2, 3);
    var (lo, hi, count) = await _originEpochWithAsync(conn, origin, carried[0]);
    var before = await _snapshotAsync(conn, origin);
    var removed = await _removedRowsAsync(conn, origin);

    var result = await _placeSubsetBoundedAsync(conn, origin, (lo ^ 5, hi, count), maxPairs: 100_000);

    await Assert.That(result).IsEqualTo(("no-match", 0, 4, (int?)1));
    await Assert.That(await _snapshotAsync(conn, origin)).IsEqualTo(before);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo(removed);
    await Assert.That(await _carriedUnplacedOfAsync(conn, carried)).IsEqualTo(4L);
  }

  [Test]
  public async Task Subset_TwoCarriedSubsetsShareTheDigest_IsAmbiguous_AndPlacesNothingAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 3, 0, 1, 2);
    var answer = await _originEpochWithAsync(conn, origin, carried[0], carried[1]);
    // A third carried event counted under the first one's digest id makes two subsets of two with the difference's digest.
    await _execAsync(conn, $"UPDATE wh_unplaced_carried_events SET digest_id = '{carried[0]}' WHERE event_id = '{carried[2]}'");
    var removed = await _removedRowsAsync(conn, origin);

    var (outcome, placed, _, _) = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    await Assert.That((outcome, placed)).IsEqualTo(("ambiguous", 0))
      .Because("a digest two subsets share proves neither");
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo(removed);
  }

  [Test]
  public async Task Subset_ACarriedEventNotYetAnsweredUnknownToTheBound_IsNoCandidateAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 2, 0, 1);
    await _execAsync(conn, $"UPDATE wh_origin_position_unknown SET answers = {BOUND - 1} WHERE event_id = '{carried[0]}'");
    var answer = await _originEpochWithAsync(conn, origin, carried[0]);

    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    await Assert.That(result).IsEqualTo(("no-match", 0, 1, (int?)1))
      .Because("the origin may still position it: only the other carried event is a candidate, and it is not the difference");
    await Assert.That(await _carriedUnplacedOfAsync(conn, carried)).IsEqualTo(2L);
  }

  [Test]
  public async Task Subset_ACarriedEventArrivedInsideTheSettleWindow_IsNoCandidateAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 1, 0);
    await _execAsync(conn, $"UPDATE wh_unplaced_carried_events SET created_at = '{_now.AddMinutes(-1):O}'::timestamptz WHERE event_id = '{carried[0]}'");
    var (lo, hi, count) = await _originEpochWithAsync(conn, origin, carried[0]);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT outcome || ':' || placed || ':' || candidates FROM wh_verified_placement_place_subset_within(@o, 20, 30, ARRAY[@te], ARRAY[@ty],
        ARRAY[@lo], ARRAY[@hi], ARRAY[@n], @bound, 3600, 24, 4096, @now, 100000)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("te", TENANT);
    cmd.Parameters.AddWithValue("ty", TYPE);
    cmd.Parameters.AddWithValue(nameof(lo), lo);
    cmd.Parameters.AddWithValue(nameof(hi), hi);
    cmd.Parameters.AddWithValue("n", count);
    cmd.Parameters.AddWithValue("bound", BOUND);
    cmd.Parameters.AddWithValue("now", _now);

    await Assert.That((string?)await cmd.ExecuteScalarAsync()).IsEqualTo("no-match:0:0")
      .Because("a carried event received inside the settle window is judged by the one arrival rule, as a held one is");
  }

  [Test]
  public async Task Subset_OverTheCap_CarriedEventsAreSearchedByDigest_AndCountAgainstThePairBoundAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, MANY_HELD, [.. Enumerable.Range(0, MANY_HELD)]);
    var answer = await _originEpochWithAsync(conn, origin, carried[4], carried[9], carried[30]);

    var bounded = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100);
    var wide = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    await Assert.That(bounded).IsEqualTo(("search-over-bound", 0, MANY_HELD, (int?)3))
      .Because("carried events are candidates like held ones, so they count against the pair bound");
    await Assert.That(wide).IsEqualTo(("placed", 3, MANY_HELD, (int?)3));
    await Assert.That(await _carriedPlacedInEpochTwoAsync(conn, carried[4], carried[9], carried[30])).IsEqualTo(3L);
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer);
  }

  [Test]
  public async Task ACarriedEventPlacedByVerification_IsGivenBackFromItsEpochOnRestore_AndALaterPositionPlacesItNowhereElseAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 2, 0, 1);
    var shortEpoch = await _windowAsync(conn, origin, 20, 30);
    var answer = await _originEpochWithAsync(conn, origin, carried[0]);
    _ = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);

    var placedAgain = await _scalarAsync(conn,
      $"SELECT _wh_place_carried_events('{origin}', ARRAY['{carried[0]}'::uuid], ARRAY[25::bigint], '{_now:O}'::timestamptz)");
    var stream = await _textAsync(conn, $"SELECT stream_id::text FROM wh_unplaced_carried_events WHERE event_id = '{carried[0]}'");
    await Assert.That(placedAgain).IsEqualTo(0L).Because("a carried event placed by verification is placed once; a later answer moves nothing");
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer);

    await _execAsync(conn, $"SELECT * FROM wh_restore_archived_stream('{stream}'::uuid)");

    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(shortEpoch)
      .Because("a restored event is held again without its position: the epoch it was placed in gives its part back");
    var (lo, hi, _) = await _foldOfAsync(conn, carried[1]);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo($"-1:1:{lo}:{hi}:---")
      .Because("only the other carried event's removal is left, still at epoch -1");
  }

  [Test]
  public async Task CarriedUnplacedTypeDigests_FoldEachTenantAndTypesSettledUnplacedCarriedEvents_AndNothingElseAsync() {
    await using var conn = await _openAsync();
    var (origin, held, carried) = await _carriedLaneAsync(conn, 4, 0, 1, 2);
    _ = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, carried[2]), maxPairs: 100_000);
    await using var ctx = CreateDbContext();
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var folds = await coordinator.ComputeCarriedUnplacedDigestsAsync(origin, [TYPE, "Other.Type"], TimeSpan.Zero);
    var (lo, hi, n) = await _foldOfAsync(conn, carried[0], carried[1]);

    await Assert.That(folds.Count).IsEqualTo(1);
    await Assert.That((folds[0].TenantScope, folds[0].EventType, folds[0].StreamId, folds[0].DigestLo, folds[0].DigestHi, folds[0].EventCount))
      .IsEqualTo((TENANT, TYPE, Guid.Empty, lo, hi, n))
      .Because("the carried events still unplaced, one row per (tenant, type); the held event and the placed one are not carried unplaced");
    await Assert.That(held.Length).IsEqualTo(1);

    await _execAsync(conn, $"UPDATE wh_unplaced_carried_events SET created_at = NOW() WHERE event_id = '{carried[0]}'");
    var settled = await coordinator.ComputeCarriedUnplacedDigestsAsync(origin, [TYPE], TimeSpan.FromHours(1));
    await Assert.That(settled.Single().EventCount).IsEqualTo(1).Because("one received inside the settle window waits, as a held one does");
    await Assert.That(await coordinator.ComputeCarriedUnplacedDigestsAsync(origin, [], TimeSpan.Zero)).IsEmpty()
      .Because("no type asked, nothing read");
  }

  /// <summary>
  /// #3265: an origin can carry many unplaced events of other types; the search reads a bucket's carried candidates, and the
  /// audit the carried fold of the types it asks, through idx_unplaced_carried_events_bucket, never by scanning the origin's
  /// carried events. Read from the table's own scan counters around both calls.
  /// </summary>
  [Test]
  public async Task TheCarriedReads_ReadTheBucketsCarriedRowsThroughTheirIndex_NotEveryCarriedEventOfTheOriginAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 3, 0, 1, 2);
    const int OTHERS = 5_000;
    await _execAsync(conn, $"""
      INSERT INTO wh_unplaced_carried_events (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at)
      SELECT x.id, x.id, '{origin}', '{TENANT}', 'Other.Type' || (x.g % 7), gen_random_uuid(), TIMESTAMPTZ '2026-10-01 00:00:00+00', NOW()
      FROM (SELECT g, gen_random_uuid() AS id FROM generate_series(1, {OTHERS}) g) x;
      ANALYZE wh_unplaced_carried_events;
      """);
    var answer = await _originEpochWithAsync(conn, origin, carried[1]);
    var (seqBefore, rowsBefore) = await _carriedScansAsync(conn);

    var result = await _placeSubsetBoundedAsync(conn, origin, answer, maxPairs: 100_000);
    _ = await _textAsync(conn, $"SELECT count(*) FROM wh_carried_unplaced_type_digests('{origin}', ARRAY['{TYPE}'], NOW(), 0)");
    var (seqAfter, rowsAfter) = await _carriedScansAsync(conn);

    await Assert.That(result).IsEqualTo(("placed", 1, 3, (int?)1));
    await Assert.That(seqAfter - seqBefore).IsEqualTo(0L)
      .Because($"neither read scans the origin's {OTHERS + 3} carried events");
    await Assert.That(rowsAfter - rowsBefore).IsLessThanOrEqualTo(12L)
      .Because("each read reads the bucket's three carried events through the bucket index, and the placement its three rows by key");
  }

  /// <summary>The scans of wh_unplaced_carried_events so far, flushed from this session first.</summary>
  private static async Task<(long SeqScans, long IndexRows)> _carriedScansAsync(NpgsqlConnection conn) {
    await _execAsync(conn, "SELECT pg_stat_force_next_flush()");
    await _execAsync(conn, "SELECT 1");
    await _execAsync(conn, "SELECT pg_stat_clear_snapshot()");
    var seq = await _scalarAsync(conn, "SELECT COALESCE(seq_scan, 0) FROM pg_stat_user_tables WHERE relname = 'wh_unplaced_carried_events' AND schemaname = current_schema()");
    var idx = await _scalarAsync(conn, "SELECT COALESCE(idx_tup_fetch, 0) FROM pg_stat_user_tables WHERE relname = 'wh_unplaced_carried_events' AND schemaname = current_schema()");
    return (seq, idx);
  }
}
