// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2991 (b): the epoch fold reads the placed children's record, and the epoch fold is reached from the inbox drain: an
/// event the drain stores at a position in a sealed epoch touches that epoch, which refolds at commit (592). The read is
/// allowed there only as a bounded read: the chain writes nothing it did not write before, whether the record is empty or
/// populated, it reads the record a fixed number of times per refolded epoch however many rows the drain stores, and
/// with the record empty the refolded epoch is exactly the fold of its events by their own ids, as it was before.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1192_APlacedChildFoldsUnderTheOriginsId.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
[Category("Integration")]
[Category("Shard4")]
public class PlacedChildRefoldChainSqlTests : EFCoreTestBase {
  private const string RECORD = "wh_placed_child_origin_ids";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task ADrainWriteIntoASealedEpoch_WritesNothingMore_AndReadsTheRecordAFixedNumberOfTimes_EmptyOrPopulatedAsync() {
    await using var conn = await PlacedChildSql.OpenAsync(ConnectionString);
    await PlacedChildSql.EpochWidthAsync(conn, 8);
    var empty = await _laneAsync(conn, placeAChild: false);
    await PlacedChildSql.SealAsync(conn);
    await Assert.That(await PlacedChildSql.CountAsync(conn, $"SELECT count(*) FROM {RECORD}")).IsEqualTo(0L)
      .Because("precondition: the record is empty");

    var (emptyWrites, emptyReads) = await _drainIntoTheSealedEpochAsync(conn, empty, count: 1);

    await Assert.That(await _sealedEpochAsync(conn, empty.Origin))
      .IsEqualTo(await _foldOfAsync(conn, [empty.InTheEpoch, empty.Written[0]]))
      .Because("with the record empty, the refolded epoch is the fold of its events by their own ids, as before");

    var populated = await _laneAsync(conn, placeAChild: true);
    await PlacedChildSql.SealAsync(conn);
    await PlacedChildSql.ExecAsync(conn, $"""
      INSERT INTO {RECORD} (event_id, origin_service_id, origin_event_id, origin_commit_sequence, recorded_at)
      SELECT gen_random_uuid(), '{populated.Origin}', gen_random_uuid(), 100 + g, NOW() FROM generate_series(1, 3000) AS g
      """);
    var (populatedWrites, populatedReads) = await _drainIntoTheSealedEpochAsync(conn, populated, count: 1);
    var (_, manyRowReads) = await _drainIntoTheSealedEpochAsync(conn, populated, count: 2);

    await Assert.That(populatedWrites).IsEquivalentTo(emptyWrites)
      .Because("the record is read, never written, on the drain's chain: every table is written as it was with it empty");
    await Assert.That(emptyWrites.Keys).DoesNotContain(RECORD);
    await Assert.That(emptyWrites.ContainsKey("wh_digest_epochs")).IsTrue()
      .Because("precondition: the write refolded the sealed epoch it landed in");
    await Assert.That(populatedReads).IsEqualTo(emptyReads)
      .Because("the record is read the same number of times whatever it holds");
    await Assert.That(manyRowReads).IsEqualTo(populatedReads)
      .Because("and per refolded epoch, never per row the drain stores");
    await Assert.That(await _sealedEpochAsync(conn, populated.Origin))
      .IsEqualTo(await _foldOfAsync(conn, [populated.OriginsId!.Value, .. populated.Written]))
      .Because("the placed child in the refolded epoch folds under the origin's id");
  }

  private sealed record Lane(Guid Origin, Guid Stream, Guid InTheEpoch, Guid? OriginsId) {
    public List<Guid> Written { get; } = [];
  }

  /// <summary>
  /// One origin's stream, epoch width 8: an event at 1 and 2, one at 9 (a composite child placed there by correspondence
  /// when <paramref name="placeAChild"/>, else an ordinary event), and the head at 20, so [0, 8) and [8, 16) are sealed.
  /// </summary>
  private async Task<Lane> _laneAsync(NpgsqlConnection conn, bool placeAChild) {
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var inTheEpoch = TrackedGuid.New().Value;
    await PlacedChildSql.ReceiveAsync(conn, origin, stream,
      [(TrackedGuid.New().Value, 1), (TrackedGuid.New().Value, 2), (inTheEpoch, placeAChild ? null : 9), (TrackedGuid.New().Value, 20)]);
    if (!placeAChild) {
      return new Lane(origin, stream, inTheEpoch, null);
    }
    var originsId = TrackedGuid.New().Value;
    _ = await PlacedChildSql.Store(ConnectionString).FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      Positions = [new OriginPosition(inTheEpoch, 9) { OriginEventId = originsId }],
    }, _t0, CancellationToken.None);
    return new Lane(origin, stream, inTheEpoch, originsId);
  }

  /// <summary>
  /// The drain stores <paramref name="count"/> events of the lane at positions 10 onward, in the sealed epoch [8, 16), and
  /// the commit's refold runs (SET CONSTRAINTS ALL IMMEDIATE). Returns the rows each table was written in that span, and
  /// how many times the record was scanned.
  /// </summary>
  private static async Task<(Dictionary<string, long> Writes, long Reads)> _drainIntoTheSealedEpochAsync(
      NpgsqlConnection conn, Lane lane, int count) {
    (Guid Id, long? Sequence)[] events = [.. Enumerable.Range(0, count).Select(i => (TrackedGuid.New().Value, (long?)(10 + lane.Written.Count + i)))];
    var (before, after) = await _measuredDrainAsync(conn, lane, events);
    lane.Written.AddRange(events.Select(e => e.Id));
    var writes = new Dictionary<string, long>(StringComparer.Ordinal);
    foreach (var (table, (w, _)) in after) {
      var delta = w - (before.TryGetValue(table, out var b) ? b.Writes : 0);
      if (delta != 0) {
        writes[table] = delta;
      }
    }
    var scansBefore = before.TryGetValue(RECORD, out var rb) ? rb.Scans : 0;
    var reads = after.TryGetValue(RECORD, out var r) ? r.Scans - scansBefore : 0;
    await PlacedChildSql.SettleAsync(conn, events);
    return (writes, reads);
  }

  /// <summary>The drain and the commit's refold in one transaction, with this transaction's table statistics around them.</summary>
  private static async Task<(Dictionary<string, (long Writes, long Scans)> Before, Dictionary<string, (long Writes, long Scans)> After)>
      _measuredDrainAsync(NpgsqlConnection conn, Lane lane, (Guid Id, long? Sequence)[] events) {
    var instance = TrackedGuid.New().Value;
    await using var tx = await conn.BeginTransactionAsync();
    await PlacedChildSql.StoreInInboxAsync(conn, lane.Origin, lane.Stream, events, instance);
    var before = await _statsAsync(conn);
    await PlacedChildSql.DrainAsync(conn, instance);
    await PlacedChildSql.ExecAsync(conn, "SET CONSTRAINTS ALL IMMEDIATE");
    var after = await _statsAsync(conn);
    await tx.CommitAsync();
    return (before, after);
  }

  /// <summary>This transaction's rows written (inserted, updated, deleted) and scans, per table.</summary>
  private static async Task<Dictionary<string, (long Writes, long Scans)>> _statsAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT relname, n_tup_ins + n_tup_upd + n_tup_del, COALESCE(seq_scan, 0) + COALESCE(idx_scan, 0)
      FROM pg_stat_xact_user_tables WHERE schemaname = 'public'
      """;
    var stats = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      stats[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
    }
    return stats;
  }

  private static async Task<(long Lo, long Hi, long Count)> _sealedEpochAsync(NpgsqlConnection conn, Guid origin) =>
    await _foldAsync(conn, $"""
      SELECT COALESCE(bit_xor(digest_lo), 0), COALESCE(bit_xor(digest_hi), 0), COALESCE(SUM(event_count), 0)
      FROM wh_digest_epochs WHERE origin_service_id = '{origin}' AND epoch_id = 1
      """);

  private static async Task<(long Lo, long Hi, long Count)> _foldOfAsync(NpgsqlConnection conn, IEnumerable<Guid> ids) {
    var array = "{" + string.Join(',', ids) + "}";
    return await _foldAsync(conn, $"""
      SELECT bit_xor(_wh_digest_lane(i, 0)), bit_xor(_wh_digest_lane(i, 1)), count(*)
      FROM unnest('{array}'::uuid[]) AS i
      """);
  }

  private static async Task<(long Lo, long Hi, long Count)> _foldAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
      Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
  }
}
