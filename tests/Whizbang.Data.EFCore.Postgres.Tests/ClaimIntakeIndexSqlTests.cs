// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// In map mode with several instances, a claim reads its inbox intake through the owner-led indexes and never walks
/// another owner's backlog (#2958, C7). Each arrival lane (standard, background, idle events) reads two ranges of its
/// owner-led index, the claimer's own intake and the rows of no recorded owner, and the idle band's admission probe
/// (_wh_claim_idle_oldest) reads the head of each range of the idle index. A peer's backlog of thousands of rows in its own
/// partitions costs the claimer nothing.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1121_AnInstanceThatOwnsEveryPartitionReadsNoOwnershipSet.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
[NotInParallel("claim-plan-cache")] // reads the server's index counters, which other cases' claims would add to
public class ClaimIntakeIndexSqlTests : EFCoreTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const int PEER_ROWS_PER_BAND = 2000;
  /// <summary>Index entries the claimer's claim may read: its own few rows, its windows' heads, its probes.</summary>
  private const long READ_BUDGET = 150;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");
  // Each lane's index is split in two: the rows with an intake owner by owner, and the rows with none by arrival.
  private static readonly string[] _intakeIndexes = [
    "idx_inbox_state_owner_intake_standard", "idx_inbox_state_no_intake_standard",
    "idx_inbox_state_owner_intake_background", "idx_inbox_state_no_intake_background",
    "idx_inbox_state_owner_intake_idle", "idx_inbox_state_no_intake_idle"];
  private static readonly (int Priority, string Band)[] _bands = [(150, "standard"), (250, "background"), (450, "idle")];

  [Test]
  [Timeout(300000)]
  public async Task AClaimBesideAPeersBacklog_ReadsItsIntakeThroughTheOwnerLedIndexes_AndNoPeerRowAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _mapModeAsync(conn);
    foreach (var (priority, _) in _bands) {
      await _eventsAsync(conn, partition: 1, intakeOwner: _b, priority, PEER_ROWS_PER_BAND, cancellationToken);
      await _eventsAsync(conn, partition: 2, intakeOwner: _a, priority, 2, cancellationToken);
    }
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table == "wh_inbox_state")) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300, cancellationToken: cancellationToken);
    }
    await _execAsync(conn, "VACUUM (ANALYZE) wh_inbox, wh_inbox_state", cancellationToken);
    var before = await _inboxEntriesReadAsync(conn, cancellationToken);

    var plans = await _claimPlansAsync(conn, _a, cancellationToken);

    var read = await _inboxEntriesReadAsync(conn, cancellationToken) - before;
    await Assert.That(await _heldByAsync(conn, _a)).IsEqualTo(6L).Because("precondition: A acquired its own rows of every band");
    await Assert.That(read).IsLessThanOrEqualTo(READ_BUDGET)
      .Because($"A's claim read {read} inbox index entries beside B's {PEER_ROWS_PER_BAND * _bands.Length} rows in B's partitions; "
        + "its intake windows and its idle probe read only its own ranges and the ranges of no recorded owner");
    var window = plans.Single(p => !p.Text.Contains("claim_orphaned_inbox(", StringComparison.Ordinal)
      && p.Text.Contains("claimable AS MATERIALIZED", StringComparison.Ordinal));
    foreach (var index in _intakeIndexes) {
      await Assert.That(window.Plan).Contains(index).Because($"a lane reads its own owner range and the no-owner range: {index}");
    }
    var idleProbe = plans.Single(p => p.Text.Contains("MIN(i.received_at)", StringComparison.Ordinal));
    await Assert.That(idleProbe.Plan).Contains("idx_inbox_state_owner_intake_idle")
      .Because("the idle band's admission reads the head of the claimer's own range");
    await Assert.That(idleProbe.Plan).Contains("idx_inbox_state_no_intake_idle")
      .Because("and the head of the no-owner range");
  }

  // --- helpers -----------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false, CommandTimeout = 300 }.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  /// <summary>Map mode with A and B live and the map [A, B]: even partitions A's, odd B's.</summary>
  private static async Task _mapModeAsync(NpgsqlConnection conn) {
    await _execAsync(conn, $"SELECT record_heartbeat('{_a}', 'test', 'test-host', 1, '{SUPPORTS_MAP}'::jsonb, NULL, NULL, NULL, 'pooled')", default);
    await _execAsync(conn, $"SELECT record_heartbeat('{_b}', 'test', 'test-host', 1, '{SUPPORTS_MAP}'::jsonb, NULL, NULL, NULL, 'pooled')", default);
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
      """, default);
  }

  /// <summary>Unowned pending events of one band in the partition, recorded under its intake owner as the store writes them.</summary>
  private static Task _eventsAsync(NpgsqlConnection conn, int partition, Guid intakeOwner, int priority, int count,
      CancellationToken cancellationToken) =>
    _execAsync(conn, $"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestEvent', '{"{}"}', '{"{}"}', NOW() - INTERVAL '1 hour' + g * INTERVAL '1 millisecond',
               gen_random_uuid(), TRUE, {priority}
        FROM generate_series(1, {count}) g
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        intake_owner, chain_emitted_at)
      SELECT m.message_id, m.stream_id, m.received_at, {priority}, TRUE, 0, 0, {partition}, '{intakeOwner}', NOW() FROM m
      """, cancellationToken);

  /// <summary>One claim by <paramref name="instance"/> (the idle band admitted), with each statement's text and its plan.</summary>
  private static async Task<List<(string Text, string Plan)>> _claimPlansAsync(NpgsqlConnection conn, Guid instance,
      CancellationToken cancellationToken) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _execAsync(conn, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """, cancellationToken);
    conn.Notice += Collect;
    try {
      await _execAsync(conn, $"""
        SELECT count(*) FROM claim_work(
          p_instance_id => '{instance}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 25, p_idle_settled => TRUE)
        """, cancellationToken);
    } finally {
      conn.Notice -= Collect;
      await _execAsync(conn, "SET auto_explain.log_min_duration = -1", cancellationToken);
    }
    var plans = new List<(string, string)>();
    foreach (var notice in notices.Where(n => n.Contains("\"Query Text\"", StringComparison.Ordinal))) {
      var json = notice[notice.IndexOf('{', StringComparison.Ordinal)..];
      using var document = JsonDocument.Parse(json);
      plans.Add((document.RootElement.GetProperty("Query Text").GetString() ?? string.Empty, json));
    }
    return plans;
  }

  /// <summary>Index entries read on wh_inbox_state so far, plus sequential tuples, with this session's counters flushed.</summary>
  private async Task<long> _inboxEntriesReadAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await _execAsync(conn, "SELECT pg_stat_force_next_flush()", cancellationToken);
    await using var observer = await _openAsync(cancellationToken);
    await using var cmd = observer.CreateCommand();
    cmd.CommandText = """
      SELECT (SELECT coalesce(seq_tup_read, 0) FROM pg_stat_user_tables WHERE relname = 'wh_inbox_state')
           + (SELECT coalesce(sum(idx_tup_read), 0) FROM pg_stat_user_indexes WHERE relname = 'wh_inbox_state')::bigint
      """;
    return (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  private static async Task<long> _heldByAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_inbox_state WHERE instance_id = '{instance}'";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }
}
