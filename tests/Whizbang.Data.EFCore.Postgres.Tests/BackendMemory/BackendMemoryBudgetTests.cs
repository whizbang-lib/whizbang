// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.BackendMemory;

/// <summary>
/// What a PostgreSQL backend that serves W! may hold: a backend that ran only the hot path stays inside its budget and
/// holds no maintenance or integrity function, and the reason heavy work is recycled rather than reset (a reset frees
/// nothing) is locked here, so the design is revisited if PostgreSQL ever changes it.
/// </summary>
[Category("Shard4")]
[NotInParallel("backend-memory")] // reads a backend's memory and cached plans, which other cases' load on the server would skew
public class BackendMemoryBudgetTests : EFCoreTestBase {
  private const int HOT_ITERATIONS = 5;
  private const long HOT_PATH_BUDGET_BYTES = 26L * 1024 * 1024;
  private const int HOT_PATH_FUNCTION_BUDGET = 58;
  private const int HOT_PATH_STATEMENT_BUDGET = 640;

  // Functions only the maintenance pass and the integrity sweep run. A hot-path backend that compiled one of them is a
  // backend the hot path pulled heavy work onto.
  private static readonly string[] _heavyFunctions = [
    "wh_perform_maintenance", "wh_sweep_operational_retention", "reap_unbounded_ledgers", "wh_pending_reclamation",
    "close_digest_epochs", "verify_digest_epochs", "wh_recheck_digest_epochs", "compute_type_digests_epoch",
    "wh_integrity_claim_repair_drain", "wh_integrity_ledger_gauges",
  ];

  [Test]
  public async Task AHotPathOnlyBackend_CompilesNoMaintenanceOrIntegrityFunctionAsync(CancellationToken cancellationToken) {
    await using var session = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken);

    await session.Workload.HotPathAsync(HOT_ITERATIONS, cancellationToken);
    var hot = await session.ReadAsync(cancellationToken);

    await Assert.That(session.Workload.Failures).IsEmpty();
    await Assert.That(hot.CompiledFunctions().Keys.Intersect(_heavyFunctions)).IsEmpty()
      .Because("the hot path's backends are the many pooled ones; heavy work belongs on the maintenance lane's slot");
  }

  /// <summary>
  /// The hot path's per-backend footprint, measured at about 24.4 MB of memory contexts in 55 compiled functions and
  /// about 606 cached statements: every pooled backend that has run the hot path once holds it, so the server's memory
  /// is this figure times its backends. The budget has headroom over the measurement; growth past it is a change that
  /// must say what it costs every backend.
  /// </summary>
  /// <remarks>
  /// The budget was 24 MB, 55 functions and 600 statements, set over a measurement of 19.6 MB. Changes since had brought
  /// the hot path to 23.98 MB, 53 and 598; #3346 added 0.37 MB, 2 functions and 8 statements to every backend: the store
  /// pass writes the inbox in one lock order through two functions, because the planner settings that keep the order hold
  /// for a whole function.
  /// </remarks>
  [Test]
  public async Task AHotPathOnlyBackend_StaysInsideItsMemoryBudgetAsync(CancellationToken cancellationToken) {
    await using var session = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken);

    await session.Workload.HotPathAsync(HOT_ITERATIONS, cancellationToken);
    var hot = await session.ReadAsync(cancellationToken);

    await Assert.That(session.Workload.Failures).IsEmpty();
    await Assert.That(hot.TotalBytes).IsLessThan(HOT_PATH_BUDGET_BYTES);
    await Assert.That(hot.CompiledFunctions().Count).IsLessThanOrEqualTo(HOT_PATH_FUNCTION_BUDGET);
    await Assert.That(hot.CachedStatements).IsLessThanOrEqualTo(HOT_PATH_STATEMENT_BUDGET);
  }

  /// <summary>
  /// The design choice behind <c>LaneConnectionRecyclePolicy</c>: neither <c>DISCARD PLANS</c> nor <c>DISCARD ALL</c>
  /// frees a backend's compiled functions or cached plans (they are invalidated and rebuilt on next use), so the only
  /// way to give heavy work's memory back is to end the backend.
  /// </summary>
  [Test]
  public async Task DiscardAll_FreesNoCompiledFunctionOrCachedPlan_SoHeavyWorkIsRecycledNotResetAsync(CancellationToken cancellationToken) {
    await using var session = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken);
    await session.Workload.MaintenanceAsync(session.Connection, cancellationToken);
    var before = await session.ReadAsync(cancellationToken);

    await session.ExecuteAsync("DISCARD PLANS", cancellationToken);
    await session.ExecuteAsync("DISCARD ALL", cancellationToken);
    var after = await session.ReadAsync(cancellationToken);

    await Assert.That(after.CompiledFunctions().ContainsKey("wh_perform_maintenance")).IsTrue();
    await Assert.That(after.BytesOf(BackendMemorySnapshot.PLPGSQL_FUNCTION)).IsEqualTo(before.BytesOf(BackendMemorySnapshot.PLPGSQL_FUNCTION));
    await Assert.That(after.TotalBytes).IsGreaterThan(before.TotalBytes * 95 / 100)
      .Because("a reset that freed the heavy work's memory would make recycling the lane slot unnecessary");
  }
}
