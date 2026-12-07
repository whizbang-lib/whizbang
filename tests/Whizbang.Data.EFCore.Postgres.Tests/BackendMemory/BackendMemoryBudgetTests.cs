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
[NotInParallel("backend-memory")]
public class BackendMemoryBudgetTests : EFCoreTestBase {
  private const int HOT_ITERATIONS = 5;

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
