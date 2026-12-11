// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// In map mode a claim leaves another holder's lapsed lease to the safety sweep while the sweep is running (#2958, C6).
/// Only a partition's owner may take its rows, so another holder's lease that ran out on the claimer's partition is a
/// release that failed or has not run yet; the maintainer's sweep (wh_release_lapsed_leases, 1140) releases it within two
/// of its graces. While the sweep's mark is fresh (wh_lapsed_lease_sweep_is_fresh) the claim's guards and expired-lease
/// lanes read only the claimer's own lapsed leases, charged and stamped as before; with no fresh mark (an older
/// maintainer, or none) and in the legacy mode, every holder's lapsed lease is reclaimed per poll, as before.
/// </summary>
/// <remarks>
/// Instances A and B sort in that order, so in the map [A, B] even partitions are A's and odd ones B's. B holds a row on
/// A's partition under a lease that ran out (a partition that moved from B to A while B held it).
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#recovery</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1121_AnInstanceThatOwnsEveryPartitionReadsNoOwnershipSet.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class ClaimMapModeExpiredLeaseSqlTests : EFCoreTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const int A_PARTITION = 2;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");
  private static readonly string[] _acquisitions = ["claim_orphaned_outbox(", "claim_orphaned_inbox(", "claim_orphaned_perspective_events("];

  // --- while the sweep runs: another holder's lapsed lease is the sweep's --------------------------------

  [Test]
  public async Task WhileTheSweepRuns_AnotherHoldersLapsedLease_IsLeftToIt_AndOpensNoGuardAsync() {
    await using var conn = await _openAsync();
    await _mapModeAsync(conn);
    await _sweptAsync(conn, "NOW()");
    var rows = await _lapsedRowsAsync(conn, _b);

    var statements = await _claimAsync(conn, _a);

    foreach (var acquisition in _acquisitions) {
      await Assert.That(statements.Count(s => s.Contains(acquisition, StringComparison.Ordinal))).IsEqualTo(0)
        .Because($"only B's lapsed lease is there, and the sweep releases it: {acquisition}...) has nothing of A's to take");
    }
    foreach (var (table, key, id) in rows) {
      await Assert.That(await _holderAsync(conn, table, key, id)).IsEqualTo(_b).Because($"the {table} row is left to the sweep");
    }
  }

  [Test]
  public async Task WhileTheSweepRuns_TheClaimersOwnLapsedLease_IsStillTaken_ChargedAndStampedAsync() {
    await using var conn = await _openAsync();
    await _mapModeAsync(conn);
    await _sweptAsync(conn, "NOW()");
    var rows = await _lapsedRowsAsync(conn, _a);

    _ = await _claimAsync(conn, _a, commit: true);

    foreach (var (table, key, id) in rows.Where(r => r.Table != "wh_perspective_events")) {
      await Assert.That(await _attemptsAsync(conn, table, key, id)).IsEqualTo(2)
        .Because($"the sweep leaves a holder's lapsed lease on a partition it owns; A's {table} acquisition takes it, charged");
    }
    var (perspectiveTable, perspectiveKey, perspectiveId) = rows.Single(r => r.Table == "wh_perspective_events");
    await Assert.That(await _holderAsync(conn, perspectiveTable, perspectiveKey, perspectiveId)).IsEqualTo(_a)
      .Because("A's perspective acquisition takes its own lapsed lease");
    await Assert.That(await _attemptsAsync(conn, perspectiveTable, perspectiveKey, perspectiveId)).IsEqualTo(1)
      .Because("#3008 F5: a perspective row the claimer still holds is re-taken without another attempt");
    await Assert.That(await _inboxFailureReasonAsync(conn, rows[1].Id)).IsEqualTo(6)
      .Because("an attempt that ended without a report is stamped LeaseExpired (740)");
  }

  // --- without a fresh sweep, and in the legacy mode: as before ------------------------------------------

  [Test]
  [Arguments(null)]
  [Arguments("NOW() - INTERVAL '1 hour'")]
  public async Task WithoutAFreshSweep_AnotherHoldersLapsedLease_IsReclaimedPerPoll_AsBeforeAsync(string? sweptAt) {
    await using var conn = await _openAsync();
    await _mapModeAsync(conn);
    if (sweptAt is not null) {
      await _sweptAsync(conn, sweptAt);
    }
    var rows = await _lapsedRowsAsync(conn, _b);

    _ = await _claimAsync(conn, _a, commit: true);

    foreach (var (table, key, id) in rows) {
      await Assert.That(await _holderAsync(conn, table, key, id)).IsEqualTo(_a)
        .Because($"no sweep ran within two of its graces, so the claim recovers B's lapsed {table} lease itself");
      await Assert.That(await _attemptsAsync(conn, table, key, id)).IsEqualTo(2);
    }
    await Assert.That(await _inboxFailureReasonAsync(conn, rows[1].Id)).IsEqualTo(6);
  }

  [Test]
  public async Task InTheLegacyMode_AnotherHoldersLapsedLease_IsReclaimed_WhateverTheSweepAsync() {
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _a, "{}");
    await _sweptAsync(conn, "NOW()");
    var dead = Guid.CreateVersion7();
    var rows = await _lapsedRowsAsync(conn, dead);

    _ = await _claimAsync(conn, _a, commit: true);

    foreach (var (table, key, id) in rows) {
      await Assert.That(await _holderAsync(conn, table, key, id)).IsEqualTo(_a)
        .Because($"the legacy mode never leaves a lapsed {table} lease to the sweep");
    }
  }

  // --- helpers -----------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>The safety sweep's mark, as wh_release_lapsed_leases records it, with a grace of a minute.</summary>
  private static Task _sweptAsync(NpgsqlConnection conn, string at) =>
    _execAsync(conn, $"""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('lapsed_lease_sweep_at', ({at})::text, 'string', 'test'),
             ('lapsed_lease_sweep_grace_seconds', '60', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);

  /// <summary>One pending row in each queue on A's partition, held by <paramref name="holder"/> under a lease that ran out.</summary>
  private static async Task<List<(string Table, string Key, Guid Id)>> _lapsedRowsAsync(NpgsqlConnection conn, Guid holder) {
    var outbox = Guid.CreateVersion7();
    var inbox = Guid.CreateVersion7();
    var perspective = Guid.CreateVersion7();
    await _execAsync(conn, $$"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, instance_id, lease_expiry)
      VALUES ('{{outbox}}', 'topic', 'TestEvent', '{}', '{}', 0, 1, NOW() - INTERVAL '10 minutes', gen_random_uuid(),
        {{A_PARTITION}}, '{{holder}}', NOW() - INTERVAL '1 minute');
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES ('{{inbox}}', 'TestHandler', 'TestCommand', '{}', '{}', NOW() - INTERVAL '10 minutes', gen_random_uuid(), FALSE, 150)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 0, 1, {{A_PARTITION}}, '{{holder}}', NOW() - INTERVAL '1 minute' FROM m;
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
        created_at, instance_id, lease_expiry)
      VALUES ('{{perspective}}', gen_random_uuid(), 'TestPerspective', gen_random_uuid(), {{A_PARTITION}}, 0, 1, NOW() - INTERVAL '10 minutes',
        '{{holder}}', NOW() - INTERVAL '1 minute');
      """);
    return [("wh_outbox", "message_id", outbox), ("wh_inbox_state", "message_id", inbox), ("wh_perspective_events", "event_work_id", perspective)];
  }

  /// <summary>Map mode with A and B live and the map [A, B]: even partitions A's, odd B's.</summary>
  private static async Task _mapModeAsync(NpgsqlConnection conn) {
    await _heartbeatAsync(conn, _a, SUPPORTS_MAP);
    await _heartbeatAsync(conn, _b, SUPPORTS_MAP);
    long epoch;
    await using (var vote = conn.CreateCommand()) {
      vote.CommandText = "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'";
      vote.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      vote.Parameters.AddWithValue("a", _a);
      epoch = Convert.ToInt64(await vote.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
    await _publishAsync(conn, epoch, [_a]);
    await using (var open = conn.CreateCommand()) {
      open.CommandText = "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)";
      open.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      open.Parameters.AddWithValue("a", _a);
      open.Parameters.AddWithValue(nameof(epoch), epoch);
      var answer = (string?)await open.ExecuteScalarAsync();
      if (answer != "opened") {
        throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
      }
    }
    await _publishAsync(conn, epoch, [_a, _b]);
  }

  private static async Task _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) {
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '1 hour')";
      cmd.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      cmd.Parameters.AddWithValue("a", _a);
      cmd.Parameters.AddWithValue(nameof(epoch), epoch);
      cmd.Parameters.Add(new NpgsqlParameter(nameof(members), NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = members });
      await cmd.ExecuteNonQueryAsync();
    }
    await _execAsync(conn, """
      UPDATE wh_partition_ownership
      SET owner_instance_id = next_owner_instance_id, epoch = epoch + 1, state = 'active',
          next_owner_instance_id = NULL, handover_deadline = NULL
      WHERE state = 'handing_over'
      """);
  }

  private static Task _heartbeatAsync(NpgsqlConnection conn, Guid instance, string metadata) =>
    _execAsync(conn, $"SELECT record_heartbeat('{instance}', 'test', 'test-host', 1, '{metadata}'::jsonb, NULL, NULL, NULL, 'pooled')");

  /// <summary>One claim, rolled back unless asked, with the text of every statement it ran (auto_explain, nested statements).</summary>
  private static async Task<List<string>> _claimAsync(NpgsqlConnection conn, Guid instance, bool commit = false) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _execAsync(conn, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """);
    conn.Notice += Collect;
    try {
      await _execAsync(conn, "BEGIN");
      await _execAsync(conn, $"""
        SELECT count(*) FROM claim_work(
          p_instance_id => '{instance}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
        """);
      await _execAsync(conn, commit ? "COMMIT" : "ROLLBACK");
    } finally {
      conn.Notice -= Collect;
      await _execAsync(conn, "SET auto_explain.log_min_duration = -1");
    }
    var statements = new List<string>();
    foreach (var notice in notices.Where(n => n.Contains("\"Query Text\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      statements.Add(document.RootElement.GetProperty("Query Text").GetString() ?? string.Empty);
    }
    return statements;
  }

  private static async Task<Guid?> _holderAsync(NpgsqlConnection conn, string table, string key, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT instance_id FROM {table} WHERE {key} = '{id}'";
    return await cmd.ExecuteScalarAsync() is Guid holder ? holder : null;
  }

  private static async Task<int> _attemptsAsync(NpgsqlConnection conn, string table, string key, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT attempts FROM {table} WHERE {key} = '{id}'";
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<int?> _inboxFailureReasonAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT failure_reason FROM wh_inbox_state WHERE message_id = '{id}'";
    return await cmd.ExecuteScalarAsync() is int reason ? reason : null;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
  }
}
