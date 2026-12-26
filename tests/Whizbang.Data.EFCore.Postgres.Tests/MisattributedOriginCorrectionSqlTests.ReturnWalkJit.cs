// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

public partial class MisattributedOriginCorrectionSqlTests {
  /// <summary>
  /// #3148: a call of the return walk compiles none of its statements. The walk turns sequential scans off so it reads its
  /// page through the commit sequence index, and the planner then prices every table it can read no other way far above
  /// <c>jit_above_cost</c>, so each call spent several hundred milliseconds compiling statements that read a few buffers.
  /// </summary>
  /// <remarks>
  /// Runs with JIT on at its default thresholds, against the deployed schema after every migration, so a later definition
  /// of the walk that drops the setting fails it.
  /// </remarks>
  [Test]
  public async Task ReturnWalk_WithJitOnAtItsDefaults_CompilesNoneOfItsStatementsAsync() {
    await using var conn = await _openAsync();
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, 5_000);
    await _writtenHereBodiesAsync(conn, every: 20);
    var plans = new List<string>();
    conn.Notice += (_, e) => plans.Add(e.Notice.MessageText);
    await _executeAsync(conn, """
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

    await _executeAsync(conn, "SELECT * FROM wh_integrity_return_to_writers_page(ARRAY[@type], 1000, 1000, 'jit')", ("type", ORDERS_TYPE));

    await Assert.That(await _scalarAsync<bool>(conn, "SELECT pg_jit_available()")).IsTrue()
      .Because("precondition: a server that cannot compile would pass whatever the walk's plan costs");
    await Assert.That(plans.Count(p => p.Contains("idx_event_store_commit_sequence", StringComparison.Ordinal))).IsGreaterThan(0)
      .Because("precondition: the walk's own statements were explained, and its page is read through the index");
    await Assert.That(plans.Where(p => p.Contains("JIT:", StringComparison.Ordinal)).ToList()).IsEmpty()
      .Because("the walk reads one page of the lane, which is never worth a compilation");
  }
}
