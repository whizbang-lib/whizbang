// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: closing an epoch reads its range once. The closure first asked whether an unsettled event sat in the epoch's
/// range, a read of every event in it, and then folded the epoch, a second read of the same events: at production volume
/// the question cost as much as the fold. The fold now answers it from its own read, so a closure costs one fold of each
/// epoch it closes and a few index probes, whatever the lanes hold.
/// </summary>
/// <remarks>
/// The measure is the blocks each statement reads from the event store, its table and every index on it, from the
/// session's own statistics (<see cref="_storeReadsOfAsync"/>), so catalog reads and other sessions never count. The
/// closure is compared with the fold of the same epochs, read on its own just before, and with the question asked on its
/// own: a closure that still asked it apart from the fold reads a whole question's worth more than the fold.
/// </remarks>
public partial class DigestEpochLaneDiscoverySqlTests {
  /// <summary>An epoch's width: wide enough that one read of an epoch is hundreds of blocks.</summary>
  private const int WIDE = 20_000;

  /// <summary>The events past the last whole epoch, so the settled maximum lies beyond it and it is closable.</summary>
  private const int PAST = 50;

  /// <summary>
  /// An origin's shape: its own lane, one epoch due. The closure reads the epoch once, as its fold, and learns from that
  /// read that no event in it is unsettled.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_OnTheLocalLane_ReadsTheEpochOnce_ItsFoldAnswersWhetherItIsSettledAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, $"""
      INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
      VALUES ('{ZERO}'::uuid, -1, {WIDE}, NOW() - INTERVAL '1 day');
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at)
      SELECT gen_random_uuid(), g.id, g.id, 'Tests.Lanes.LaneAggregate', 'Tests.Lanes.Local, Tests.Lanes',
             jsonb_build_object('t', 'tenant-lanes'), 1, g.seq, 0, NOW() - INTERVAL '2 hours'
      FROM (SELECT gen_random_uuid() AS id, seq FROM generate_series(1, {WIDE + PAST}) seq) g;
      ANALYZE wh_event_store;
      """);
    (string Lane, long Epoch)[] due = [(ZERO, 0)];

    await _assertClosureReadsEachEpochOnceAsync(conn, due);
  }

  /// <summary>
  /// A consumer's shape: a received lane and a local lane whose positions interleave, so the local lane's epochs hold the
  /// received events too. Each due epoch of each lane is read once, as its fold.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_OnAConsumer_ReadsEachEpochOnce_ReceivedAndLocalAsync() {
    await using var conn = await _openAsync();
    await _seedConsumerShapeAsync(conn);
    // The received lane's settled maximum is WIDE + PAST (epoch 1), the local lane's 2 * (WIDE + PAST) (epoch 2).
    (string Lane, long Epoch)[] due = [(LANE_A, 0), (ZERO, 0), (ZERO, 1)];

    await _assertClosureReadsEachEpochOnceAsync(conn, due);
  }

  /// <summary>
  /// Each epoch is read through its range's index, never by a pass over the table, even where its range is a large share of
  /// a small table: the read takes every row of the range, counted by the fold or not, and without the counting rule in its
  /// WHERE the planner costed a pass over this consumer's table (its local epochs' ranges hold the received events too) as
  /// cheaper, so each epoch's read would have grown with the table.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_OnAConsumer_ReadsEachEpochByItsRange_NotAPassOverTheTableAsync() {
    await using var conn = await _openAsync();
    await _seedConsumerShapeAsync(conn);
    var (pass, _) = await _storeReadsOfAsync(conn, "SELECT sum(octet_length(scope::text)) FROM wh_event_store");

    var (closure, _) = await _storeReadsOfAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 1000)");

    var closed = await _frontierClosedThroughAsync(conn);
    await Assert.That((closed[ZERO], closed[LANE_A])).IsEqualTo((1L, 0L))
      .Because("precondition: the local lane's two due epochs and the received lane's one closed");
    Console.WriteLine($"close_digest_epochs: {closure} store blocks for three epochs; one pass over the table {pass}");
    // Through their ranges: the two local epochs hold the table between them (one pass), and the received epoch's events
    // sit on every page of it (one more). A pass over the table for each of the three reads three.
    await Assert.That(closure).IsLessThan(pass * 9 / 4)
      .Because($"three epochs read through their ranges read about two passes ({pass} blocks each); a pass over the "
        + $"table for each reads three. It read {closure}.");
  }

  /// <summary>A consumer's shape: a received lane and a local lane whose positions interleave, one event of each in turn.</summary>
  private static Task _seedConsumerShapeAsync(NpgsqlConnection conn) =>
    _execAsync(conn, $"""
      INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
      VALUES ('{ZERO}'::uuid, -1, {WIDE}, NOW() - INTERVAL '1 day'),
             ('{LANE_A}'::uuid, -1, {WIDE}, NOW() - INTERVAL '1 day');
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      SELECT gen_random_uuid(), g.id, g.id, 'Tests.Lanes.LaneAggregate', 'Tests.Lanes.Arrived, Tests.Lanes',
             jsonb_build_object('t', 'tenant-lanes'), 1, 2 * g.n - 1 + g.local, 0, NOW() - INTERVAL '2 hours',
             CASE WHEN g.local = 0 THEN '{LANE_A}'::uuid END, CASE WHEN g.local = 0 THEN g.n END
      FROM (SELECT gen_random_uuid() AS id, n, local
            FROM generate_series(1, {WIDE + PAST}) n CROSS JOIN generate_series(0, 1) local) g;
      ANALYZE wh_event_store;
      """);

  private static async Task _assertClosureReadsEachEpochOnceAsync(NpgsqlConnection conn, (string Lane, long Epoch)[] due) {
    long folds = 0;
    long questions = 0;
    foreach (var (lane, epoch) in due) {
      folds += (await _storeReadsOfAsync(conn,
        $"SELECT count(*) FROM _wh_epoch_buckets('{lane}'::uuid, {epoch}, {WIDE})")).Blocks;
      questions += (await _storeReadsOfAsync(conn, _unsettledQuestion(lane, epoch))).Blocks;
    }

    var (closure, _) = await _storeReadsOfAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 1000)");

    var closed = await _frontierClosedThroughAsync(conn);
    foreach (var lane in due.Select(d => d.Lane).Distinct()) {
      await Assert.That(closed[lane]).IsEqualTo(due.Where(d => d.Lane == lane).Max(d => d.Epoch))
        .Because($"precondition: the call closed every due epoch of lane {lane}, so it read each of them");
    }
    await Assert.That(questions).IsGreaterThan(100L * due.Length)
      .Because("precondition: asking a due epoch on its own reads its range, hundreds of blocks, so the measure sees it");
    Console.WriteLine($"close_digest_epochs: {closure} store blocks; the folds alone {folds}; the questions alone {questions}");
    await Assert.That(closure - folds).IsLessThan(questions / 2)
      .Because($"the closure reads each epoch once, as its fold ({folds} blocks), and learns from that read whether an "
        + $"unsettled event sits in it; asking apart from the fold reads the ranges again ({questions} blocks). "
        + $"It read {closure}.");
  }

  /// <summary>The question the closure asked apart from its fold before #3087, for one epoch of one lane.</summary>
  private static string _unsettledQuestion(string lane, long epoch) =>
    lane == ZERO
      ? $"""
        SELECT EXISTS (SELECT 1 FROM wh_event_store es
                       WHERE es.origin_service_id IS NULL
                         AND es.commit_sequence >= {epoch * WIDE} AND es.commit_sequence < {(epoch + 1) * WIDE}
                         AND es.created_at >= NOW() - make_interval(secs => 3600))
        """
      : $"""
        SELECT EXISTS (SELECT 1 FROM wh_event_store es
                       WHERE es.origin_service_id = '{lane}'::uuid
                         AND es.origin_commit_sequence >= {epoch * WIDE} AND es.origin_commit_sequence < {(epoch + 1) * WIDE}
                         AND es.created_at >= NOW() - make_interval(secs => 3600))
        """;

  private static async Task<Dictionary<string, long>> _frontierClosedThroughAsync(NpgsqlConnection conn) {
    await using var cmd = new NpgsqlCommand(
      "SELECT origin_service_id::text, closed_through_epoch FROM wh_digest_epoch_frontiers", conn);
    var closed = new Dictionary<string, long>(StringComparer.Ordinal);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      closed[reader.GetString(0)] = reader.GetInt64(1);
    }
    return closed;
  }
}
