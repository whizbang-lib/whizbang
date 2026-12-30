// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3289: the comparison's adjustment read every held mark of its origin and decided the window in a <c>FILTER</c>, so
/// each window compared paid for the origin's whole history of held marks. Held marks are now read by an index range over
/// the window of origin commit sequences, and pending marks at any position as before; the rows it answers are unchanged.
/// </summary>
public partial class IntegrityExclusionSqlTests {
  private const long HELD_MARKS = 20_003;
  private const long WINDOW_FROM = 10_001;
  private const long WINDOW_UNTIL = 10_004;
  private const long IN_WINDOW = WINDOW_UNTIL - WINDOW_FROM;
  private const long PENDING_MARKS = 2;

  // Reading the window and the pending marks touches a few pages; walking the origin's 20,003 held marks, in the index or
  // the table, touches hundreds.
  private const long WINDOWED_READ_BUFFERS = 24;

  [Test]
  public async Task Adjustment_AnswersTheSameRows_ForHeldMarksInsideBeforeAndAfterTheWindow_AndPendingOnesAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var mixed = TrackedGuid.New().Value;
    var pendingOnly = TrackedGuid.New().Value;
    var afterOnly = TrackedGuid.New().Value;
    var before = await _storeAsync(conn, origin, mixed, seq: 5);
    var atStart = await _storeAsync(conn, origin, mixed, seq: 10);
    var inside = await _storeAsync(conn, origin, mixed, seq: 19);
    var atEnd = await _storeAsync(conn, origin, mixed, seq: 20);
    var after = await _storeAsync(conn, origin, mixed, seq: 30);
    var pending = await _storeAsync(conn, origin, pendingOnly, seq: null);
    var lateAfter = await _storeAsync(conn, origin, afterOnly, seq: 25);
    _ = await _excludeAsync(conn, [before, atStart, inside, atEnd, after, pending, lateAfter]);
    var pendingBucket = (0L, 0L, 0, 1);

    var window = await _adjustmentAsync(conn, origin, since: 10, until: 20, byStream: true);
    var open = await _adjustmentAsync(conn, origin, since: 10, until: null, byStream: true);
    var endOnly = await _adjustmentAsync(conn, origin, since: null, until: 20, byStream: true);
    var whole = await _adjustmentAsync(conn, origin, since: null, until: null, byStream: true);
    var empty = await _adjustmentAsync(conn, origin, since: 21, until: 25, byStream: true);
    var typeWindow = await _adjustmentAsync(conn, origin, since: 10, until: 20, byStream: false);

    await Assert.That(window.Keys).IsEquivalentTo([mixed, pendingOnly]);
    await Assert.That(window[mixed]).IsEqualTo(_held(atStart, inside))
      .Because("the window's start is inside it and its end is not");
    await Assert.That(window[pendingOnly]).IsEqualTo(pendingBucket).Because("a pending mark leaves every window undecided");
    await Assert.That(open.Keys).IsEquivalentTo([mixed, pendingOnly, afterOnly]);
    await Assert.That(open[mixed]).IsEqualTo(_held(atStart, inside, atEnd, after)).Because("a window with no end runs to the last mark");
    await Assert.That(open[afterOnly]).IsEqualTo(_held(lateAfter));
    await Assert.That(endOnly[mixed]).IsEqualTo(_held(before, atStart, inside, atEnd, after))
      .Because("without a start there is no window, whatever the end: every held mark counts, as it always did");
    await Assert.That(endOnly[afterOnly]).IsEqualTo(_held(lateAfter));
    await Assert.That(whole).IsEquivalentTo(endOnly);
    await Assert.That(empty.Keys).IsEquivalentTo([pendingOnly])
      .Because("a window holding no held mark answers only the buckets a pending mark leaves undecided");
    await Assert.That(typeWindow.Keys).IsEquivalentTo([Guid.Empty]);
    var (lo, idLo, count, _) = _held(atStart, inside);
    await Assert.That(typeWindow[Guid.Empty]).IsEqualTo((lo, idLo, count, 1))
      .Because("a type bucket counts its held marks in the window, and its pending mark leaves it undecided");
  }

  [Test]
  [Arguments(true, false)]
  [Arguments(false, false)]
  [Arguments(true, true)]
  [Arguments(false, true)]
  public async Task Adjustment_ReadsOnlyTheHeldMarksInsideTheWindow_AndThePendingOnesAsync(bool namesTypes, bool genericPlan) {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_exclusions
        (event_id, origin_service_id, tenant_scope, event_type, stream_id, origin_state, origin_commit_sequence,
         local_present, reason, marked_by, marked_at)
      SELECT gen_random_uuid(), $1, '', $2, gen_random_uuid(), 1, g, true, 'seed', 'seed', $3
      FROM generate_series(1::bigint, $4) g
      UNION ALL
      SELECT gen_random_uuid(), $1, '', $2, gen_random_uuid(), 0, NULL, true, 'seed', 'seed', $3
      FROM generate_series(1::bigint, $5)
      """, origin, TYPE, _t0, HELD_MARKS, PENDING_MARKS);
    await _executeAsync(conn, "ANALYZE wh_integrity_exclusions");

    var (rows, plan) = await _explainAdjustmentAsync(conn, origin, namesTypes, genericPlan);
    using var explained = plan;
    var (nodes, rowsRead, buffers) = _marksRead(plan.RootElement[0].GetProperty("Plan"));

    await Assert.That(rows).IsEqualTo(IN_WINDOW + PENDING_MARKS)
      .Because("the answer still counts the three held marks in the window and the two pending ones");
    await Assert.That(nodes).IsGreaterThan(0)
      .Because($"the function is inlined, so its reads of the marks are plan nodes of the call (plan: {plan.RootElement})");
    await Assert.That(rowsRead).IsEqualTo(IN_WINDOW + PENDING_MARKS)
      .Because($"the held marks before and after the window are never read (plan: {plan.RootElement})");
    await Assert.That(buffers).IsLessThanOrEqualTo(WINDOWED_READ_BUFFERS)
      .Because($"the window is an index range, not a walk of the origin's held marks (plan: {plan.RootElement})");
  }

  /// <summary>The lanes and count of held marks, with no pending one: the adjustment of a bucket holding exactly them.</summary>
  private static (long Lo, long IdLo, int Count, int Pending) _held(params Guid[] marks) =>
    (marks.Aggregate(0L, (lanes, mark) => lanes ^ _lane(mark, 0)), marks.Aggregate(0L, (lanes, mark) => lanes ^ _lane(mark, 2)),
     marks.Length, 0);

  /// <summary>
  /// The adjustment of the window as the comparison calls it, run under EXPLAIN ANALYZE: planned for the call's values, or
  /// (<paramref name="genericPlan"/>) as a prepared statement's generic plan, the plan an auto-prepared call settles on.
  /// Answers the marks the call counted (held and pending) and the plan.
  /// </summary>
  private static async Task<(long Rows, JsonDocument Plan)> _explainAdjustmentAsync(
      NpgsqlConnection conn, Guid origin, bool namesTypes, bool genericPlan) {
    var types = namesTypes ? new[] { TYPE } : null;
    NpgsqlCommand cmd;
    if (genericPlan) {
      await _executeAsync(conn, """
        PREPARE adjustment_probe(uuid, text[], uuid[], bigint, bigint, boolean) AS
          SELECT tenant_scope, event_type, stream_id, digest_lo, digest_hi, id_lo, id_hi, event_count, pending_count
          FROM wh_integrity_exclusion_adjustment($1, $2, $3, $4, $5, $6)
        """);
      await _executeAsync(conn, "SET plan_cache_mode = force_generic_plan");
      // EXECUTE takes its arguments as literals; every value here is the test's own.
      var typeArgument = namesTypes ? $"ARRAY['{TYPE}']" : "NULL";
      cmd = _command(conn, "EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) EXECUTE adjustment_probe("
        + $"'{origin}', {typeArgument}, NULL, {WINDOW_FROM}, {WINDOW_UNTIL}, false)");
    } else {
      cmd = _command(conn, """
        EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON)
        SELECT tenant_scope, event_type, stream_id, digest_lo, digest_hi, id_lo, id_hi, event_count, pending_count
        FROM wh_integrity_exclusion_adjustment($1, $2, NULL, $3, $4, false)
        """, origin, (object?)types ?? DBNull.Value, WINDOW_FROM, WINDOW_UNTIL);
      cmd.Parameters[1].NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
    }
    JsonDocument plan;
    await using (cmd) {
      plan = JsonDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
    }
    await using var count = _command(conn, """
      SELECT COALESCE(sum(event_count + pending_count), 0)::bigint
      FROM wh_integrity_exclusion_adjustment($1, $2, NULL, $3, $4, false)
      """, origin, (object?)types ?? DBNull.Value, WINDOW_FROM, WINDOW_UNTIL);
    count.Parameters[1].NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
    var counted = (long)(await count.ExecuteScalarAsync())!;
    return (counted, plan);
  }

  /// <summary>
  /// What the plan's nodes over the marks read: the rows its scans of the table fetched (returned, or removed by a filter or
  /// a recheck), and the shared buffers the nodes over the table and its indexes touched themselves.
  /// </summary>
  private static (int Nodes, long Rows, long Buffers) _marksRead(JsonElement node) {
    var nodes = 0;
    long rows = 0, buffers = 0, children = 0;
    if (node.TryGetProperty("Plans", out var plans)) {
      foreach (var child in plans.EnumerateArray()) {
        children += _buffersOf(child);
        var (n, r, b) = _marksRead(child);
        nodes += n;
        rows += r;
        buffers += b;
      }
    }
    var onTable = node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "wh_integrity_exclusions";
    var onIndex = node.TryGetProperty("Index Name", out var index)
      && index.GetString()!.StartsWith("idx_integrity_exclusions", StringComparison.Ordinal);
    if (onTable) {
      rows += (_long(node, "Actual Rows") * _long(node, "Actual Loops")) + _long(node, "Rows Removed by Filter")
        + _long(node, "Rows Removed by Index Recheck");
    }
    if (onTable || onIndex) {
      nodes++;
      buffers += Math.Max(0, _buffersOf(node) - children);
    }
    return (nodes, rows, buffers);
  }

  private static long _buffersOf(JsonElement node) => _long(node, "Shared Hit Blocks") + _long(node, "Shared Read Blocks");

  private static long _long(JsonElement node, string property) =>
    node.TryGetProperty(property, out var value) ? (long)value.GetDouble() : 0;
}
