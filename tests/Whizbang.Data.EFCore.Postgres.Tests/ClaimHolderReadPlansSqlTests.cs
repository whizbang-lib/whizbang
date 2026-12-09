// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A claim plans every read keyed by its holder for the holder it reads (#2958, C5). claim_work plans every statement on
/// every call (157), and keeping the plans of more of them was measured as a saving to be had. It is not, for these: the
/// lane probe (367), the own-lease renewal guard (462), the store-pass guard (158) and the outbox re-offer (171) select by
/// instance_id = the caller, and a plan kept for "instance_id = $1" is made for an average holder. Where one instance holds
/// most rows that plan reads its holdings: under plan_cache_mode = force_generic_plan, with a peer holding 20,000 rows and
/// the caller none, the outbox holder probe read about 5,000 buffers (a sequential scan) and the perspective one 3,637.
/// Planned per call, for the caller's own id, each reads the caller's index entries. The remaining candidates for a kept
/// plan, the caller's registration row and the watermark stamp, read by key: their planning measured within the noise of
/// a claim's, so nothing was moved.
/// </summary>
/// <remarks>
/// claim_work's own plan_cache_mode = force_custom_plan overrides a session's, so the generic mode cannot be reached through
/// a claim; the numbers above were measured on the statements prepared under force_generic_plan. This case holds the
/// custom mode to the caller's entries, and fails if a change keeps one of these plans.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#planning</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1016_TheClaimPollKeepsThePlansOfItsProbes.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class ClaimHolderReadPlansSqlTests : EFCoreTestBase {
  private const int WARM_POLLS = 8;

  // Each holder read, by text it carries in claim_work.
  private static readonly (string Statement, string Fragment)[] _holderReads = [
    ("lane probe", "AS l(lane, bucket, is_event)"),
    ("renewal guard", "AND instance_id IS NOT NULL AND instance_id = p_instance_id"),
    ("store-pass guard", "AND i.chain_emitted_at IS NULL LIMIT 1"),
    ("outbox re-offer", "THEN o.message_id ELSE o.stream_id END AS stream_key"),
  ];

  /// <summary>Buffers a holder read may touch: its index's first pages, never a peer's holdings.</summary>
  private const long HOLDER_READ_BUFFERS = 60;

  [Test]
  [Timeout(300000)]
  public async Task BesideAPeerHoldingMostRows_EveryHolderReadOfAClaim_ReadsOnlyTheCallersEntriesAsync(CancellationToken cancellationToken) {
    // Characterization, and the lock on C5's corrected premise: a holder read planned for the caller's own id reads the
    // caller's index entries, however many rows a peer holds. A change that keeps one of these plans would plan it for an
    // average holder and read the peer's holdings here.
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await using (var setup = await _openAsync(cancellationToken)) {
      await _execAsync(setup, $"""
        INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
        VALUES ('{instance}', 'SteadySvc', 'host', 1, NOW(), NOW(), '{"{}"}'::jsonb),
               ('{peer}', 'SteadySvc', 'host', 2, NOW(), NOW(), '{"{}"}'::jsonb);
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
          stream_id, partition_number, instance_id, lease_expiry)
        SELECT gen_random_uuid(), 'topic', 'TestEvent', '{"{}"}', '{"{}"}', 0, 1, NOW(), gen_random_uuid(), g % 10000,
               CASE WHEN g <= 3 THEN '{instance}'::uuid ELSE '{peer}'::uuid END, NOW() + INTERVAL '10 minutes'
        FROM generate_series(1, 20000) g;
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
          SELECT gen_random_uuid(), 'TestHandler', 'TestCommand', '{"{}"}', '{"{}"}', NOW(), gen_random_uuid(), FALSE, 150
          FROM generate_series(1, 20000) g
          RETURNING message_id, stream_id, received_at
        )
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
          instance_id, lease_expiry)
        SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 0, 1, 1,
               CASE WHEN row_number() OVER () <= 3 THEN '{instance}'::uuid ELSE '{peer}'::uuid END, NOW() + INTERVAL '10 minutes'
        FROM m;
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status,
          attempts, created_at, instance_id, lease_expiry)
        SELECT gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), g % 10000, 0, 1, NOW(),
               CASE WHEN g <= 3 THEN '{instance}'::uuid ELSE '{peer}'::uuid END, NOW() + INTERVAL '10 minutes'
        FROM generate_series(1, 20000) g;
        """, cancellationToken);
      await _execAsync(setup, "VACUUM (ANALYZE) wh_outbox, wh_inbox, wh_inbox_state, wh_perspective_events", cancellationToken);
    }
    await using var session = await _openAsync(cancellationToken);
    for (var i = 0; i < WARM_POLLS; i++) {
      await _claimAsync(session, instance, cancellationToken);
    }

    var reads = await _statementBuffersAsync(session, instance, cancellationToken);

    foreach (var (statement, fragment) in _holderReads) {
      var matching = reads.Where(r => r.Text.Contains(fragment, StringComparison.Ordinal)).ToList();
      await Assert.That(matching.Count).IsGreaterThanOrEqualTo(1).Because($"precondition: the claim ran the {statement}");
      foreach (var (_, buffers) in matching) {
        await Assert.That(buffers).IsLessThanOrEqualTo(HOLDER_READ_BUFFERS)
          .Because($"the {statement} read {buffers} buffers for the caller's 3 rows beside a peer's 20,000: planned for an "
            + "average holder, it reads the peer's holdings");
      }
    }
  }

  /// <summary>One claim (rolled back) with the shared buffers of every statement it ran (auto_explain with ANALYZE).</summary>
  private static async Task<List<(string Text, long Buffers)>> _statementBuffersAsync(NpgsqlConnection connection, Guid instance,
      CancellationToken cancellationToken) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _execAsync(connection, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = on;
      SET auto_explain.log_buffers = on;
      SET auto_explain.log_timing = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """, cancellationToken);
    connection.Notice += Collect;
    try {
      await _execAsync(connection, "BEGIN", cancellationToken);
      await _claimAsync(connection, instance, cancellationToken);
      await _execAsync(connection, "ROLLBACK", cancellationToken);
    } finally {
      connection.Notice -= Collect;
      await _execAsync(connection, "SET auto_explain.log_min_duration = -1", cancellationToken);
    }
    var reads = new List<(string, long)>();
    foreach (var notice in notices.Where(n => n.Contains("\"Query Text\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      var plan = document.RootElement.GetProperty("Plan");
      var text = Regex.Replace(document.RootElement.GetProperty("Query Text").GetString() ?? "", @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
      reads.Add((text, plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64()));
    }
    return reads;
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false, CommandTimeout = 300 }.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _claimAsync(NpgsqlConnection connection, Guid instance, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand($"""
      SELECT count(*) FROM claim_work(p_instance_id => '{instance}', p_service_name => 'SteadySvc', p_host_name => 'host',
        p_process_id => 1, p_max_streams => 100, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
      """, connection);
    _ = await cmd.ExecuteScalarAsync(cancellationToken);
  }

  private static async Task _execAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, connection);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }
}
