// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census CPU finding (role status per probe, its SQL half): <c>wh_role_assignment_status()</c> evaluates
/// <c>_role_lapse_reason</c> once per role row, a STABLE SQL function holding an <c>EXISTS wh_instance_evictions</c> (and an
/// <c>EXISTS wh_service_instances</c>) that the planner cannot inline, so every status read scans the eviction table once
/// per role. On the census the nested eviction EXISTS ran 8,264 times a minute against 471 status reads a minute, 14.4% of
/// all database time, on tables holding 0 to 24 rows.
/// </summary>
/// <remarks>
/// A statement count, not a timing: the scans of wh_instance_evictions one status read makes, read from the transaction's
/// own statistics (<c>pg_stat_xact_user_tables</c>), which count exactly what this transaction did. Passes only when one
/// status read over eight held roles reads the eviction table at most once (the check joined once per call, not run per
/// row). The status rows are checked too, so a fix that drops the eviction check is caught.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/615_ALapseNeedsASuccessor.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class RoleAssignmentStatusEvictionScansSqlTests : EFCoreTestBase {
  private const int ROLES = 8;
  private static readonly TimeSpan _lease = TimeSpan.FromSeconds(15);

  [Test]
  public async Task OneStatusRead_OverEightHeldRoles_ReadsTheEvictionTableAtMostOnceAsync(CancellationToken cancellationToken) {
    var holder = await _joinAsync(cancellationToken);
    for (var i = 0; i < ROLES; i++) {
      await _electAsync($"role-{i}", holder, cancellationToken);
    }
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var tx = await conn.BeginTransactionAsync(cancellationToken);

    var before = await _evictionScansAsync(conn, tx, cancellationToken);
    long held;
    await using (var status = conn.CreateCommand()) {
      status.Transaction = tx;
      status.CommandText = "SELECT count(*) FILTER (WHERE state = 'held') FROM wh_role_assignment_status()";
      held = (long)(await status.ExecuteScalarAsync(cancellationToken))!;
    }
    var scans = await _evictionScansAsync(conn, tx, cancellationToken) - before;

    await Assert.That(held).IsEqualTo((long)ROLES).Because("precondition: every role is held, so every row needs the eviction check");
    await Assert.That(scans).IsLessThanOrEqualTo(1L)
      .Because($"one status read should check evictions once, not once per role row; it scanned the table {scans} times for {ROLES} roles");
  }

  /// <summary>
  /// #2935: the status reads the tombstones once and judges each row with them passed in; its lapse reason must stay the
  /// one the vote and the fence give the same row through <c>_role_lapse_reason</c>, for a held, a tombstoned and an
  /// unregistered holder alike.
  /// </summary>
  [Test]
  public async Task TheStatus_GivesEachRoleTheLapseReasonTheVoteGivesItAsync(CancellationToken cancellationToken) {
    var held = await _joinAsync(cancellationToken);
    var tombstoned = await _joinAsync(cancellationToken);
    var unregistered = await _joinAsync(cancellationToken);
    await _electAsync("role-held", held, cancellationToken);
    await _electAsync("role-tombstoned", tombstoned, cancellationToken);
    await _electAsync("role-unregistered", unregistered, cancellationToken);
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using (var setup = conn.CreateCommand()) {
      setup.CommandText = """
        INSERT INTO wh_instance_evictions (instance_id, reason) VALUES (@tombstoned, 'test');
        DELETE FROM wh_service_instances WHERE instance_id = @unregistered;
        """;
      setup.Parameters.AddWithValue(nameof(tombstoned), tombstoned);
      setup.Parameters.AddWithValue(nameof(unregistered), unregistered);
      await setup.ExecuteNonQueryAsync(cancellationToken);
    }

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT s.role, COALESCE(s.void_reason, '-'), COALESCE(_role_lapse_reason(r), '-')
      FROM wh_role_assignment_status() s
      JOIN wh_role_assignments r ON r.role = s.role
      ORDER BY s.role
      """;
    var rows = new List<(string Role, string Status, string Vote)>();
    await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken)) {
      while (await reader.ReadAsync(cancellationToken)) {
        rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
      }
    }

    await Assert.That(rows.ConvertAll(r => (r.Role, r.Status)))
      .IsEquivalentTo([("role-held", "-"), ("role-tombstoned", "evicted"), ("role-unregistered", "unregistered")])
      .Because("precondition: the three holders are judged held, tombstoned and unregistered");
    await Assert.That(rows.FindAll(r => r.Status != r.Vote)).IsEmpty()
      .Because("the status and the vote judge a row by the same rule");
  }

  private static async Task<long> _evictionScansAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = """
      SELECT COALESCE(sum(COALESCE(seq_scan, 0) + COALESCE(idx_scan, 0)), 0)::bigint
      FROM pg_stat_xact_user_tables WHERE relid = 'wh_instance_evictions'::regclass
      """;
    return (long)(await cmd.ExecuteScalarAsync(ct))!;
  }

  private async Task<Guid> _joinAsync(CancellationToken ct) {
    var instanceId = (Guid)TrackedGuid.New();
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "role-svc", "role-host", 1), ct);
    return instanceId;
  }

  private async Task _electAsync(string role, Guid instanceId, CancellationToken ct) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT outcome FROM wh_elect_role(@role, @id, @lease, @cooldown, NULL::bigint)";
    cmd.Parameters.AddWithValue(nameof(role), role);
    cmd.Parameters.AddWithValue("id", instanceId);
    cmd.Parameters.AddWithValue("lease", _lease);
    cmd.Parameters.AddWithValue("cooldown", TimeSpan.FromSeconds(5));
    var outcome = (string?)await cmd.ExecuteScalarAsync(ct);
    if (outcome != "granted") {
      throw new InvalidOperationException($"the setup's election of {role} was {outcome}");
    }
  }
}
