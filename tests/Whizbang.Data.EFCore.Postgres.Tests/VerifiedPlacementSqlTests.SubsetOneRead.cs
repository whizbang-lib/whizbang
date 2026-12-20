// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3220 item 1: past a cap, <c>wh_verified_placement_place_subset</c> proves a subset of a bucket's held events by their
/// 128-bit digest and places that subset. The proof and the placement must name the same events: an unknown answer
/// another service resolves while the placement runs makes one more event a candidate, and if the function reads the held
/// set once to prove and again to place, on two read-committed snapshots, it places that event without proof. The epoch
/// then counts one event too many and its seal sticks.
/// </summary>
/// <remarks>
/// <para>
/// The interleaving is fixed, not timed. The digest lane helper (<c>_wh_digest_lane</c>) is replaced in the test's own
/// database by the same computation that, for one chosen held event, waits on an advisory lock the test holds the
/// <c>n</c>-th time that event's lane is read. While the placement waits there, the test resolves the late event's last
/// unknown answer and commits, then releases the lock. A placement that reads its candidates fewer than <c>n</c> times
/// finishes first, and the resolve commits after it; either way, no event outside the proof may be placed.
/// </para>
/// <para>
/// The chosen event is the held event with the greatest id, so the bounded candidate read (the first <c>cap + 1</c> ids)
/// never reads it, and every read of the whole held set does.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1530_HeldSubsetPlacementReadsItsHeldSetOnce.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
public partial class VerifiedPlacementSqlTests {
  private const long HELD_READ_LOCK_BASE = 3_220_000;

  /// <summary>Replaces the lane helper with one that waits on lock <c>HELD_READ_LOCK_BASE + n</c> at the n-th lane-0 read
  /// of <paramref name="watched"/>, computing every lane exactly as 336 does.</summary>
  private static Task _watchHeldReadsAsync(NpgsqlConnection conn, Guid watched) => _execAsync(conn, $"""
    CREATE SEQUENCE IF NOT EXISTS held_read_probe;
    CREATE OR REPLACE FUNCTION _wh_digest_lane(p_event_id UUID, p_lane INTEGER) RETURNS BIGINT AS $$
    DECLARE
      v_n BIGINT;
    BEGIN
      IF p_event_id = '{watched}'::uuid AND p_lane = 0 THEN
        v_n := nextval('held_read_probe');
        PERFORM pg_advisory_lock_shared({HELD_READ_LOCK_BASE} + v_n);
        PERFORM pg_advisory_unlock_shared({HELD_READ_LOCK_BASE} + v_n);
      END IF;
      RETURN CASE p_lane
        WHEN 0 THEN hashtextextended(p_event_id::text, 0)
        WHEN 1 THEN hashtextextended(p_event_id::text, 1)
        WHEN 2 THEN ('x' || encode(substring(uuid_send(p_event_id) FROM 1 FOR 8), 'hex'))::bit(64)::bigint
        ELSE ('x' || encode(substring(uuid_send(p_event_id) FROM 9 FOR 8), 'hex'))::bit(64)::bigint
      END;
    END;
    $$ LANGUAGE plpgsql VOLATILE;
    """);

  /// <summary>The greatest of <paramref name="ids"/> in PostgreSQL's uuid order.</summary>
  private static async Task<Guid> _greatestIdAsync(NpgsqlConnection conn, IEnumerable<Guid> ids) =>
    Guid.Parse(await _textAsync(conn,
      $"SELECT max(x::text)::uuid FROM unnest(ARRAY[{string.Join(",", ids.Select(i => $"'{i}'::uuid"))}]) AS x"), CultureInfo.InvariantCulture);

  /// <summary>
  /// Runs the over-cap placement while, at the <paramref name="read"/>-th read of <paramref name="watched"/>'s lane, the
  /// late event's last unknown answer is resolved and committed by another session.
  /// </summary>
  private async Task<(string Outcome, int Placed)> _placeWhileResolvingAsync(Guid origin, Guid watched, Guid late, int read,
      (long Lo, long Hi, int Count) answer) {
    await using var placing = await _openAsync();
    await using var resolving = await _openAsync();
    await _watchHeldReadsAsync(placing, watched);
    var lockKey = HELD_READ_LOCK_BASE + read;
    await _execAsync(resolving, $"SELECT pg_advisory_lock({lockKey})");
    var pid = await _scalarAsync(placing, "SELECT pg_backend_pid()");

    var placement = _placeSubsetAsync(placing, origin, 20, 30, answer, maxCandidates: 4);
    await _untilWaitingOrDoneAsync(resolving, pid, lockKey, placement);

    await _execAsync(resolving, $"""
      SELECT * FROM wh_origin_position_resolve_unknown('{origin}', ARRAY['{late}'::uuid], {BOUND}, NULL,
        '{_now.ToString("O", CultureInfo.InvariantCulture)}'::timestamptz)
      """);
    await _execAsync(resolving, $"SELECT pg_advisory_unlock({lockKey})");
    return await placement;
  }

  /// <summary>
  /// Waits for the server's own report that session <paramref name="pid"/> waits on advisory lock
  /// <paramref name="lockKey"/>, or for <paramref name="running"/> to finish (it read the event fewer times). Bounded.
  /// </summary>
  private static async Task _untilWaitingOrDoneAsync(NpgsqlConnection conn, long pid, long lockKey, Task running) {
    var guard = System.Diagnostics.Stopwatch.StartNew(); // review-checks:allow: a hang guard only; nothing waits on elapsed time or asserts it
    while (guard.Elapsed < TimeSpan.FromSeconds(60)) {
      if (running.IsCompleted) {
        return;
      }
      if (await _scalarAsync(conn,
            $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND pid = {pid} AND objid = {lockKey}") > 0) {
        return;
      }
    }
    throw new TimeoutException($"The placement neither waited on lock {lockKey} nor finished within a minute.");
  }

  [Test]
  [Arguments(1)]
  [Arguments(2)]
  [Arguments(3)]
  public async Task Subset_OverCap_AnEventResolvedWhileAllHeldEventsAreProven_IsNotPlacedWithoutProofAsync(int read) {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 6);
    var answer = await _originWindowAsync(conn, origin, 20, 30, held);
    var lateStream = TrackedGuid.New().Value;
    var late = await _insertAsync(conn, origin, lateStream, TYPE, 1, position: null);
    await _unknownAsync(conn, late, BOUND - 1);
    await _foldStreamAsync(conn, lateStream);
    var watched = await _greatestIdAsync(conn, held);

    var (outcome, placed) = await _placeWhileResolvingAsync(origin, watched, late, read, answer);

    await Assert.That(await _placedOfAsync(conn, late)).IsEqualTo(0L)
      .Because("the late event was not a candidate when the six were proven; placing it is a placement without proof");
    await Assert.That((outcome, placed)).IsEqualTo(("placed", 6))
      .Because("the six held events together are the epoch's difference, read and proven on one snapshot");
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer)
      .Because("the epoch's fold with the placement equals the origin's, and counts no event too many");
  }

  [Test]
  [Arguments(1)]
  [Arguments(2)]
  [Arguments(3)]
  public async Task Subset_OverCap_AnEventResolvedWhileTheUniqueStreamIsProven_IsNotPlacedWithoutProofAsync(int read) {
    await using var conn = await _openAsync();
    var (origin, singles) = await _subsetLaneAsync(conn, 4);
    var stream = TrackedGuid.New().Value;
    var first = await _insertAsync(conn, origin, stream, TYPE, 1, position: null);
    var second = await _insertAsync(conn, origin, stream, TYPE, 2, position: null);
    var late = await _insertAsync(conn, origin, stream, TYPE, 3, position: null);
    await _unknownAsync(conn, first, BOUND);
    await _unknownAsync(conn, second, BOUND);
    await _unknownAsync(conn, late, BOUND - 1);
    await _foldStreamAsync(conn, stream);
    var answer = await _originWindowAsync(conn, origin, 20, 30, first, second);
    var watched = await _greatestIdAsync(conn, [.. singles, first, second]);

    var (outcome, placed) = await _placeWhileResolvingAsync(origin, watched, late, read, answer);

    await Assert.That(await _placedOfAsync(conn, late)).IsEqualTo(0L)
      .Because("the late event was not a candidate when the stream's two were proven; placing it is a placement without proof");
    await Assert.That((outcome, placed)).IsEqualTo(("placed", 2))
      .Because("the one stream whose held events are the epoch's difference is placed, as read when it was proven");
    await Assert.That(await _placedOfAsync(conn, singles)).IsEqualTo(0L);
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer);
  }

  [Test]
  public async Task Subset_OverCap_TheOldestPrefixOfAHeldSet_IsPlacedFromTheOneReadAsync() {
    await using var conn = await _openAsync();
    var (origin, held) = await _subsetLaneAsync(conn, 8);
    for (var i = 0; i < held.Length; i++) {
      await _execAsync(conn, $"UPDATE wh_event_store SET created_at = TIMESTAMP WITH TIME ZONE '2026-01-01 00:00:00Z' + interval '{i} minutes' WHERE event_id = '{held[i]}'");
    }
    var oldestFour = held.Take(4).ToArray();
    var answer = await _originWindowAsync(conn, origin, 20, 30, oldestFour);

    var (outcome, placed) = await _placeSubsetAsync(conn, origin, 20, 30, answer, maxCandidates: 4);

    await Assert.That((outcome, placed)).IsEqualTo(("placed", 4));
    await Assert.That(await _placedOfAsync(conn, oldestFour)).IsEqualTo(4L);
    await Assert.That(await _placedOfAsync(conn, [.. held.Skip(4)])).IsEqualTo(0L);
    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(answer);
  }
}
