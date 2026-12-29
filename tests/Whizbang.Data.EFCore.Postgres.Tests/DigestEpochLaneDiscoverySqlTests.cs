// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What <c>close_digest_epochs</c> pays to find its lanes, and that it still finds every one of them.
/// </summary>
/// <remarks>
/// <para>
/// The closure used to discover lanes with <c>SELECT DISTINCT COALESCE(origin_service_id, zero)</c> over the whole
/// event store on every call. No index covers that expression, so every maintenance tick read the store end to end
/// to return a handful of values, one per origin service. On a multi-million-row store that was seconds per call,
/// and it was the inner cost of the closure even when there was nothing left to close.
/// </para>
/// <para>
/// A lane is now read from what already records it: the frontier row the closure pins on first contact, the
/// digest buckets the emit chain keeps per origin, the integrity ledger (#515: an origin with ledger history and no
/// local events is still a lane), and the foreign origins of the event store itself through the lane index. Each
/// is a walk of one index entry per lane, so the cost follows the number of lanes and never the number of events.
/// </para>
/// <para>
/// The measure is the blocks the call reads from the event store, its table and every index on it, counted by the
/// session's own statistics for the transaction the call runs in, with the number of sequential scans of the store.
/// The store is sized so that one pass over it costs several times the ceiling; a call that reads it in any form
/// fails, whatever the planner chose to read it with.
/// </para>
/// <para>
/// It is not the whole call's shared buffers (#1916). Those include every catalog page the session reads to rebuild
/// its caches and plans, and every test process on a machine shares one cluster whose invalidation queue their
/// schema passes overflow: a session that falls behind is reset, and its next call read about 1,570 catalog pages
/// while reading the same few store pages as before. The cost test puts its session in that state on purpose.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity</docs>
[Category("Integration")]
[Category("Shard2")]
public partial class DigestEpochLaneDiscoverySqlTests : EFCoreTestBase {
  private const string ZERO = "00000000-0000-0000-0000-000000000000";
  private const string LANE_A = "0a000000-0000-0000-0000-00000000000a";
  private const string LANE_B = "0b000000-0000-0000-0000-00000000000b";

  /// <summary>Streams seeded; half local, a quarter from each foreign lane.</summary>
  private const int STREAMS = 2000;
  /// <summary>Events per stream.</summary>
  private const int DEPTH = 30;

  /// <summary>
  /// Shared buffers one closure call may visit when there is nothing to close. The answer is three lanes, each
  /// found by one index probe and asked for its settled maximum by another. A sequential pass over the seeded store
  /// is about 1,500 pages before any other work, so a call that reads the store fails by a wide margin.
  /// </summary>
  private const long NOTHING_TO_CLOSE_CEILING = 300;

  /// <summary>
  /// A connection to this test's own database, with autovacuum off on the event store before anything is seeded. The
  /// block counts these tests measure assume the heap as the seed left it: a vacuum sets the visibility map, after which
  /// a range read can be answered from its index alone (an epoch's question then read 29 blocks instead of hundreds), so
  /// a vacuum that autovacuum happened to start during a test changed what it measured.
  /// </summary>
  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _execAsync(conn, """
      DO $$
      DECLARE r regclass;
      BEGIN
        FOR r IN
          SELECT c.oid::regclass FROM pg_class c
          WHERE c.relkind = 'r'
            AND (c.oid = 'wh_event_store'::regclass
                 OR c.oid IN (SELECT relid FROM pg_partition_tree('wh_event_store'::regclass)))
        LOOP
          EXECUTE format('ALTER TABLE %s SET (autovacuum_enabled = false)', r);
        END LOOP;
      END $$;
      """);
    return conn;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 300;
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// A settled, fully stamped store: half the streams local, the rest received from two origins. The digest
  /// buckets are folded exactly as the emit chain folds them, because the emit chain is what writes a store.
  /// </summary>
  private static async Task _seedStoreAsync(NpgsqlConnection conn) {
    await _execAsync(conn, $"""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('integrity_epoch_width', '1000', 'integer', 'test epoch width')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;

      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Tests.Lanes.LaneAggregate',
             'Tests.Lanes.SomethingHappened' || (g.seq % 7) || ', Tests.Lanes',
             jsonb_build_object('t', 'tenant-lanes'), v.version, g.seq, 0, NOW() - INTERVAL '2 hours',
             s.origin, CASE WHEN s.origin IS NULL THEN NULL ELSE g.seq END
      FROM (
        SELECT n, gen_random_uuid() AS stream_id,
               CASE n % 4 WHEN 0 THEN '{LANE_A}'::uuid WHEN 1 THEN '{LANE_B}'::uuid ELSE NULL END AS origin
        FROM generate_series(1, {STREAMS}) n
      ) s
      CROSS JOIN LATERAL generate_series(1, {DEPTH}) v(version)
      CROSS JOIN LATERAL (SELECT (v.version - 1) * {STREAMS} + s.n AS seq) g;

      INSERT INTO wh_stream_digests
        (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at)
      SELECT COALESCE(es.origin_service_id, '{ZERO}'::uuid), COALESCE(es.scope ->> 't', ''), es.event_type, es.stream_id,
             bit_xor(hashtextextended(es.event_id::text, 0)), bit_xor(hashtextextended(es.event_id::text, 1)),
             COUNT(*)::int, NOW()
      FROM wh_event_store es
      GROUP BY 1, 2, 3, 4;

      ANALYZE wh_event_store;
      ANALYZE wh_stream_digests;
      """);
  }

  /// <summary>
  /// Holds a transaction open on <paramref name="conn"/> while another session commits enough catalog changes to
  /// overflow the shared invalidation queue, so <paramref name="conn"/>'s session is reset when its transaction ends.
  /// </summary>
  private async Task _fallBehindTheInvalidationQueueAsync(NpgsqlConnection conn) {
    await using var tx = await conn.BeginTransactionAsync();
    await using (var hold = new NpgsqlCommand("SELECT 1", conn, tx)) {
      await hold.ExecuteScalarAsync();
    }
    await using var other = await _openAsync();
    await _execAsync(other, """
      DO $$
      BEGIN
        FOR i IN 1..1500 LOOP
          EXECUTE format('CREATE TABLE invalidation_flood_%s (id int)', i);
          EXECUTE format('DROP TABLE invalidation_flood_%s', i);
        END LOOP;
      END $$;
      """);
    await tx.CommitAsync();
  }

  private static async Task<int> _closeAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT close_digest_epochs(NOW(), 3600, 1000)";
    cmd.CommandTimeout = 300;
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<List<string>> _frontierLanesAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_service_id::text FROM wh_digest_epoch_frontiers ORDER BY 1";
    var lanes = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      lanes.Add(reader.GetString(0));
    }
    return lanes;
  }

  /// <summary>
  /// With every epoch already closed, a closure call costs what its lanes cost: it may not read the event store to
  /// learn which lanes exist.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_NothingLeftToClose_CostFollowsTheLanesNotTheStoreAsync() {
    await using var conn = await _openAsync();
    await _seedStoreAsync(conn);

    var closed = await _closeAsync(conn);
    await Assert.That(closed).IsGreaterThan(0)
      .Because("the first call has to fold the settled epochs, or the measured call below has nothing it skips");

    // Every test process on the machine shares the cluster, and their schema passes flood its invalidation queue
    // while this session is busy (#1916). A session that falls that far behind is told to reset, and rebuilds every
    // catalog cache and cached plan on its next statement. The test puts this session in that state itself: other
    // sessions' DDL fills the queue while this one holds a transaction open.
    await _fallBehindTheInvalidationQueueAsync(conn);

    var (storeBlocks, storeSequentialScans) = await _storeReadsOfAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 1000)");

    await Assert.That(storeSequentialScans).IsEqualTo(0L)
      .Because("finding the lanes and their settled maxima never takes a pass over the event store");
    await Assert.That(storeBlocks).IsLessThanOrEqualTo(NOTHING_TO_CLOSE_CEILING)
      .Because("each lane costs a few index probes; one pass over the store is about 1,500 blocks");
    await Assert.That(storeBlocks).IsGreaterThan(0L)
      .Because("the lane probes read the store's indexes, so a measure that counted nothing would read zero");

    // The measure sees a pass over the store when there is one, or the two assertions above prove nothing.
    var (passBlocks, passScans) = await _storeReadsOfAsync(conn, "SELECT sum(octet_length(scope::text)) FROM wh_event_store");
    await Assert.That(passScans).IsEqualTo(1L);
    await Assert.That(passBlocks).IsGreaterThan(NOTHING_TO_CLOSE_CEILING);
  }

  /// <summary>
  /// The blocks <paramref name="sql"/> reads from the event store and its indexes, and its sequential scans of the
  /// store, from the session's statistics, with no parallel workers. Catalog reads, and anything another session does,
  /// are not counted.
  /// </summary>
  /// <remarks>
  /// A session's statistics accumulate until it next reports them, which it does only when idle outside a
  /// transaction, so the counters are read before and after the statement inside one transaction and the difference
  /// is the statement's alone.
  /// </remarks>
  private static async Task<(long Blocks, long SequentialScans)> _storeReadsOfAsync(NpgsqlConnection conn, string sql) {
    await using var tx = await conn.BeginTransactionAsync();
    // A parallel worker's reads are counted in its own statistics, not this session's, so none is used.
    await using (var serial = new NpgsqlCommand("SET LOCAL max_parallel_workers_per_gather = 0", conn, tx)) {
      await serial.ExecuteNonQueryAsync();
    }
    var (blocksBefore, scansBefore) = await _storeCountersAsync(conn, tx);
    await using (var call = new NpgsqlCommand(sql, conn, tx)) {
      call.CommandTimeout = 300;
      await call.ExecuteScalarAsync();
    }
    var (blocksAfter, scansAfter) = await _storeCountersAsync(conn, tx);
    await tx.CommitAsync();
    return (blocksAfter - blocksBefore, scansAfter - scansBefore);
  }

  /// <summary>The session's pending block reads of the event store and its indexes, and its sequential scans of it.</summary>
  private static async Task<(long Blocks, long SequentialScans)> _storeCountersAsync(NpgsqlConnection conn, NpgsqlTransaction tx) {
    // The store itself, and its partitions if it is partitioned (pg_partition_tree returns nothing for a plain table).
    await using var count = new NpgsqlCommand("""
      WITH store AS (
        SELECT 'wh_event_store'::regclass::oid AS relid
        UNION
        SELECT relid::oid FROM pg_partition_tree('wh_event_store'::regclass)
      ), relations AS (
        SELECT relid FROM store
        UNION
        SELECT i.indexrelid FROM pg_index i WHERE i.indrelid IN (SELECT relid FROM store)
      )
      SELECT COALESCE(SUM(pg_stat_get_xact_blocks_fetched(r.relid)), 0)::bigint,
             COALESCE((SELECT SUM(pg_stat_get_xact_numscans(s.relid)) FROM store s), 0)::bigint
      FROM relations r
      """, conn, tx);
    await using var reader = await count.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  /// <summary>Every lane of the store is still found: the local lane and each origin it has received from.</summary>
  [Test]
  public async Task CloseDigestEpochs_FindsTheLocalLaneAndEveryReceivedLaneAsync() {
    await using var conn = await _openAsync();
    await _seedStoreAsync(conn);

    await _closeAsync(conn);

    var lanes = await _frontierLanesAsync(conn);
    await Assert.That(lanes).IsEquivalentTo([ZERO, LANE_A, LANE_B])
      .Because("lane discovery changed how it reads, not what it finds: one frontier per origin the store holds");
  }

  /// <summary>
  /// A received lane whose events carry no digest bucket (written by a path that does not fold one) is still a lane:
  /// the event store's own foreign origins are read through the lane index.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_ReceivedLaneWithoutDigestBuckets_IsStillALaneAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, $"""
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      VALUES (gen_random_uuid(), '{LANE_A}'::uuid, '{LANE_A}'::uuid, 'Tests.Lanes.LaneAggregate',
              'Tests.Lanes.Arrived, Tests.Lanes', 'null'::jsonb, 1, nextval('wh_commit_seq'), 0,
              NOW() - INTERVAL '2 hours', '{LANE_B}'::uuid, 5)
      """);

    await _closeAsync(conn);

    var lanes = await _frontierLanesAsync(conn);
    await Assert.That(lanes).Contains(LANE_B);
  }

  /// <summary>
  /// The decision 193 records, pinned so it stays one: local events written by a path that folds no digest bucket
  /// (the integrity sweep reports such a path as drift and heals the bucket) do not make a lane until a bucket
  /// exists. Proving that no local row exists without one would need an index over every local row.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_LocalEventsWithoutABucket_BecomeALaneOnceFoldedAsync() {
    await using var conn = await _openAsync();
    var stream = Guid.NewGuid();
    var first = Guid.NewGuid();
    await _execAsync(conn, $"""
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at)
      VALUES ('{first}'::uuid, '{stream}'::uuid, '{stream}'::uuid, 'Tests.Lanes.LaneAggregate',
              'Tests.Lanes.Local, Tests.Lanes', 'null'::jsonb, 1, 1, 0, NOW() - INTERVAL '2 hours')
      """);

    await _closeAsync(conn);
    var beforeFold = await _frontierLanesAsync(conn);
    await EmitChainDigestFold.FoldAsync(conn, first);
    await _closeAsync(conn);
    var afterFold = await _frontierLanesAsync(conn);

    await Assert.That(beforeFold).DoesNotContain(ZERO)
      .Because("nothing records the local lane yet: no frontier, no bucket, and the lane index holds only "
        + "received events");
    await Assert.That(afterFold).Contains(ZERO)
      .Because("the bucket the emit chain (or the sweep's heal) folds is what names the local lane");
  }

  /// <summary>
  /// A lane already registered by an earlier closure keeps being visited even when nothing else names it any more,
  /// so a registered lane can never silently fall out of the closure.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_ARegisteredLane_IsVisitedFromItsFrontierAloneAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, $"""
      INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
      VALUES ('{ZERO}'::uuid, -1, 10, NOW() - INTERVAL '1 day');
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at)
      SELECT gen_random_uuid(), '{LANE_B}'::uuid, '{LANE_B}'::uuid, 'Tests.Lanes.LaneAggregate',
             'Tests.Lanes.Local, Tests.Lanes', 'null'::jsonb, v, v, 0, NOW() - INTERVAL '2 hours'
      FROM generate_series(1, 25) v;
      """);

    var closed = await _closeAsync(conn);

    await Assert.That(closed).IsEqualTo(2)
      .Because("the local lane is registered at width 10 with a settled maximum of 25, so epochs 0 and 1 lie "
        + "below the open epoch. No digest bucket names the lane, so only its frontier row can have led the "
        + "closure to it.");
  }
}
