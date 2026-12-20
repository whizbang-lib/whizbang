// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

public partial class OriginPositionFillSqlTests {
  /// <summary>
  /// #3217: one ask of the position walk on a large held set is planned honestly, so it is not JIT-compiled. The walk-row
  /// selection in <c>wh_origin_position_ask</c> checks whether a parked walk woke through
  /// <c>_wh_origin_held_fingerprint</c>, a SQL function the planner inlined into the scan: it costed the aggregate over the
  /// origin's held totals and pending changes for every walk row it guessed, about 16 million on a held set of 500,000
  /// rows, far over <c>jit_above_cost</c>, although the check runs only for a parked walk. Each ask then spent about 400 ms
  /// compiling a statement that ran in well under a millisecond, while the ask's real reads took about 6 ms; a tick of ten
  /// asks spent about five seconds of database time. With JIT on at its default thresholds, the ask's statements are
  /// compiled by none, and the wake check is not read inside the walk's scan.
  /// </summary>
  /// <remarks>
  /// The check runs against the deployed schema after every migration, so a later definition that inlines the wake check
  /// again (or reads the held set inside the walk's scan) fails it.
  /// </remarks>
  [Test]
  public async Task Ask_OnALargeHeldSet_WithJitOnAtItsDefaults_CompilesNothing_AndTheWakeCheckIsNotReadInsideTheWalksScanAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _heldRowsAsync(conn, origin, 50_000);
    var notices = new List<string>();
    conn.Notice += (_, e) => notices.Add(e.Notice.MessageText);
    // JIT on at its default thresholds, and every statement the ask runs explained with its plan.
    await _execWithAsync(conn, """
      SET jit = on;
      RESET jit_above_cost;
      RESET jit_inline_above_cost;
      RESET jit_optimize_above_cost;
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_analyze = on;
      SET client_min_messages = log;
      """);

    var clock = Stopwatch.StartNew();
    var asked = await _askOnAsync(conn);
    var elapsed = clock.Elapsed;

    var plans = string.Join("\n----\n", notices);
    await Assert.That(asked).IsEqualTo(500).Because("setup: the ask takes a full batch of the held rows");
    await Assert.That(notices.Where(n => n.Contains("JIT:", StringComparison.Ordinal)).ToList()).IsEmpty()
      .Because($"no statement of one ask costs enough to compile; the ask took {elapsed.TotalMilliseconds:F0} ms. Plans:\n{plans}");
    var walkSelection = notices.Single(n => n.Contains("wh_origin_position_walk w", StringComparison.Ordinal)
      && n.Contains("SKIP LOCKED", StringComparison.Ordinal));
    await Assert.That(walkSelection).DoesNotContain("wh_unsequenced_digest_changes")
      .Because($"the wake check of a parked walk is a call the planner costs as one, not an aggregate it inlines per walk row:\n{walkSelection}");
  }

  // One ask, on `conn`, with the step's default arguments.
  private static async Task<int> _askOnAsync(NpgsqlConnection conn) {
    await using var command = new NpgsqlCommand(
      "SELECT cardinality(event_ids) FROM wh_origin_position_ask($1, $2, $3, $4, $5, $6, $7, $8)", conn);
    command.Parameters.AddWithValue(500);
    command.Parameters.AddWithValue(TimeSpan.FromMinutes(30));
    command.Parameters.AddWithValue(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    command.Parameters.AddWithValue(TimeSpan.FromDays(1));
    command.Parameters.AddWithValue(2_000);
    command.Parameters.AddWithValue(3);
    command.Parameters.AddWithValue(2.0);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = DBNull.Value });
    return (int)(await command.ExecuteScalarAsync())!;
  }
}
