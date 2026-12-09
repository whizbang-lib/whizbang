// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A claim that skips an acquisition never skips work that acquisition would take (#2958, I15). The empty-call
/// short-circuit (150) and each acquisition's guard (158) may open for nothing, which costs a poll, but a guard that stays
/// shut over a row its acquisition would lease loses that row until something else changes. Checked as a property over
/// generated fixtures, without reference to how the guards are written: whenever a claim does not run an acquisition it was
/// free to run, that acquisition, called directly with the arguments the claim passes it, leases nothing; and whenever a
/// claim ends at its short-circuit, the caller holds nothing the claim would re-offer, renew or store.
/// </summary>
/// <remarks>
/// Each fixture is one to five rows over the three queues, every attribute a guard could look at drawn at random: who
/// holds the row (nobody, the caller, a live peer), whether its lease ran out, whether it is due, its priority band, its
/// kind, its partition; and per claim whether the idle band reads settled and whether the caller's working set is full.
/// Fixed seeds, so a failure names its fixture and replays. Run in both ownership modes with the caller and one live peer.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#the-claim-runs-only-what-can-find-work</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1120_AClaimAsksOnlyForWorkItCouldTakeNow.sql</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class ClaimGuardSoundnessPropertyTests : EFCoreTestBase {
  private const int FIXTURES = 150;
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const string PAST_THE_SHORT_CIRCUIT = "wh_refresh_stale_queue_statistics()";
  private static readonly Guid _me = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _peer = new("00000000-0000-0000-0000-00000000000b");
  private static readonly string[] _acquisitions = ["claim_orphaned_outbox(", "claim_orphaned_inbox(", "claim_orphaned_perspective_events("];
  private static readonly int[] _priorities = [50, 150, 250, 450];

  [Test]
  [Arguments(false, false)]
  [Arguments(true, false)]
  [Arguments(true, true)]
  [Timeout(600000)]
  public async Task AGuardThatStaysShut_NeverHidesWorkItsAcquisitionWouldTakeAsync(bool map, bool sweepFresh,
      CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    if (map) {
      await _mapModeAsync(conn);
    } else {
      await _heartbeatAsync(conn, _me, "{}");
      await _heartbeatAsync(conn, _peer, "{}");
    }
    if (sweepFresh) {
      // The safety sweep's mark (1140), fresh: in map mode the guards and the acquisitions then leave another holder's
      // lapsed lease to the sweep (C6), and the property must hold for the narrowed pair as for the full one.
      await _execAsync(conn, """
        INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
        VALUES ('lapsed_lease_sweep_at', NOW()::text, 'string', 'test'),
               ('lapsed_lease_sweep_grace_seconds', '600', 'integer', 'test')
        ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
        """);
    }
    var seed = 29580 + (map ? 1 : 0) + (sweepFresh ? 1 : 0);
    var random = new Random(seed);
    var violations = new List<string>();

    for (var fixture = 0; fixture < FIXTURES; fixture++) {
      await _execAsync(conn, "DELETE FROM wh_outbox; DELETE FROM wh_inbox_state; DELETE FROM wh_inbox; DELETE FROM wh_perspective_events; DELETE FROM wh_active_streams");
      var described = new StringBuilder().Append(CultureInfo.InvariantCulture, $"fixture {fixture}:");
      var rows = random.Next(1, 6);
      for (var r = 0; r < rows; r++) {
        described.Append(' ').Append(await _seedAsync(conn, random));
      }
      var idleSettled = random.Next(4) == 0;
      var acquireInbox = random.Next(5) != 0;
      described.Append(CultureInfo.InvariantCulture, $" settled={idleSettled} acquireInbox={acquireInbox}");

      var statements = await _claimStatementsAsync(conn, idleSettled, acquireInbox);
      var pastShortCircuit = statements.Any(s => s.Contains(PAST_THE_SHORT_CIRCUIT, StringComparison.Ordinal));
      if (!pastShortCircuit && await _heldAsync(conn) > 0) {
        violations.Add($"{described}: ended at the short-circuit while the caller holds work the claim re-offers");
      }
      for (short queue = 0; queue < 3; queue++) {
        if (queue == 1 && !acquireInbox) {
          continue;
        }
        if (statements.Any(s => s.Contains(_acquisitions[queue], StringComparison.Ordinal))) {
          continue;
        }
        var leased = await _acquireDirectlyAsync(conn, queue, idleSettled);
        if (leased > 0) {
          violations.Add($"{described}: skipped {_acquisitions[queue]}...) which would have leased {leased} row(s)");
        }
      }
    }

    await Assert.That(violations).IsEmpty()
      .Because("a guard may open for nothing but never stay shut over takeable work: " + string.Join(" | ", violations));
  }

  /// <summary>One row in a random queue with random attributes; returns how it was drawn.</summary>
  private static async Task<string> _seedAsync(NpgsqlConnection conn, Random random) {
    var queue = random.Next(3);
    var holder = random.Next(3) switch { 0 => "NULL", 1 => $"'{_me}'", _ => $"'{_peer}'" };
    var lapsed = random.Next(2) == 0;
    var lease = "NULL";
    if (holder != "NULL") {
      lease = lapsed ? "NOW() - INTERVAL '1 second'" : "NOW() + INTERVAL '5 minutes'";
    }
    var scheduled = random.Next(3) switch { 0 => "NULL", 1 => "NOW() - INTERVAL '1 second'", _ => "NOW() + INTERVAL '1 day'" };
    var priority = _priorities[random.Next(_priorities.Length)];
    var isEvent = random.Next(2) == 0;
    var partition = random.Next(10);
    var age = random.Next(3) switch { 0 => "INTERVAL '1 minute'", 1 => "INTERVAL '31 minutes'", _ => "INTERVAL '5 hours'" };
    var sql = queue switch {
      0 => $$"""
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
          stream_id, partition_number, instance_id, lease_expiry, scheduled_for)
        VALUES (gen_random_uuid(), 'topic', 'TestEvent', '{}', '{}', 0, 0, NOW() - {{age}}, gen_random_uuid(), {{partition}},
          {{holder}}, {{lease}}, {{scheduled}})
        """,
      1 => $$"""
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
          VALUES (gen_random_uuid(), 'TestHandler', 'TestMessage', '{}', '{}', NOW() - {{age}}, gen_random_uuid(), {{isEvent}}, {{priority}})
          RETURNING message_id, stream_id, received_at
        )
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
          instance_id, lease_expiry, scheduled_for, chain_emitted_at)
        SELECT m.message_id, m.stream_id, m.received_at, {{priority}}, {{isEvent}}, 0, 0, {{partition}}, {{holder}}, {{lease}}, {{scheduled}}, NOW()
        FROM m
        """,
      _ => $"""
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
          created_at, priority, instance_id, lease_expiry, scheduled_for)
        VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), {partition}, 0, 0, NOW() - {age}, {priority},
          {holder}, {lease}, {scheduled})
        """,
    };
    await _execAsync(conn, sql);
    var name = queue switch { 0 => "outbox", 1 => "inbox", _ => "perspective" };
    return $"[{name} holder={holder} lease={lease} scheduled={scheduled} "
      + $"priority={priority} event={isEvent} partition={partition} age={age}]";
  }

  private static async Task<List<string>> _claimStatementsAsync(NpgsqlConnection conn, bool idleSettled, bool acquireInbox) {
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
          p_instance_id => '{_me}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 100, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100,
          p_idle_settled => {idleSettled}, p_acquire_inbox => {acquireInbox})
        """);
      await _execAsync(conn, "ROLLBACK");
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

  /// <summary>
  /// The acquisition of one queue called directly with the arguments claim_work passes it (rank and count as it ranks in
  /// the legacy mode, the idle band's admission as it decides it, for the inbox and, since Q10, the perspective events),
  /// rolled back; returns the rows it leased.
  /// </summary>
  private static async Task<long> _acquireDirectlyAsync(NpgsqlConnection conn, short queue, bool idleSettled) {
    var call = queue switch {
      0 => """
        SELECT count(*) FROM claim_orphaned_outbox(@me, r.rank_out, r.count_out, NOW() + INTERVAL '300 seconds', NOW(), 10000,
          NOW() - INTERVAL '30 seconds', 100, 1, 100, TRUE, NULL::SMALLINT[])
        """,
      1 => """
        SELECT count(*) FROM claim_orphaned_inbox(@me, r.rank_out, r.count_out, NOW() + INTERVAL '300 seconds', NOW(), 10000,
          NOW() - INTERVAL '30 seconds', 100, FALSE,
          (SELECT CASE WHEN a.oldest IS NULL THEN 0
                       WHEN @settled OR a.oldest >= INTERVAL '4 hours' THEN NULL
                       WHEN a.oldest >= INTERVAL '30 minutes' THEN 10
                       ELSE 0 END
           FROM (SELECT _wh_claim_idle_oldest(@me, NOW()) AS oldest) a),
          TRUE, NULL::SMALLINT[], NULL::SMALLINT)
        """,
      _ => """
        SELECT count(*) FROM claim_orphaned_perspective_events(@me, NOW() + INTERVAL '300 seconds', NOW(), 100, r.rank_out,
          r.count_out, 100, TRUE, NULL::SMALLINT[],
          (SELECT a.oldest IS NOT NULL AND (@settled OR a.oldest >= INTERVAL '30 minutes')
           FROM (SELECT _wh_claim_idle_oldest(@me, NOW()) AS oldest) a))
        """,
    };
    await _execAsync(conn, "BEGIN");
    try {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = $"""
        WITH r AS MATERIALIZED (
          SELECT CASE WHEN wh_partition_ownership_by_map() THEN NULL ELSE k.rank_out END AS rank_out,
                 CASE WHEN wh_partition_ownership_by_map() THEN NULL ELSE k.count_out END AS count_out
          FROM _wh_claim_rank(@me) k
        )
        SELECT (SELECT x.count FROM ({call}) x) FROM r
        """;
      cmd.Parameters.AddWithValue("me", _me);
      cmd.Parameters.AddWithValue("settled", idleSettled);
      return (long)(await cmd.ExecuteScalarAsync())!;
    } finally {
      await _execAsync(conn, "ROLLBACK");
    }
  }

  /// <summary>Pending rows the caller holds in any queue (what the claim re-offers, renews or stores).</summary>
  private static async Task<long> _heldAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      SELECT (SELECT count(*) FROM wh_outbox WHERE instance_id = '{_me}' AND processed_at IS NULL AND coalesce_group IS NULL)
           + (SELECT count(*) FROM wh_inbox_state WHERE instance_id = '{_me}' AND processed_at IS NULL)
           + (SELECT count(*) FROM wh_perspective_events WHERE instance_id = '{_me}' AND processed_at IS NULL)
      """;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Map mode with the caller and its peer as the map's members: even partitions the caller's, odd the peer's.</summary>
  private static async Task _mapModeAsync(NpgsqlConnection conn) {
    await _heartbeatAsync(conn, _me, SUPPORTS_MAP);
    await _heartbeatAsync(conn, _peer, SUPPORTS_MAP);
    long epoch;
    await using (var vote = conn.CreateCommand()) {
      vote.CommandText = "SELECT epoch FROM wh_vote_role(@role, @me, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'";
      vote.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      vote.Parameters.AddWithValue("me", _me);
      epoch = Convert.ToInt64(await vote.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
    await _publishAsync(conn, epoch, [_me]);
    await using (var open = conn.CreateCommand()) {
      open.CommandText = "SELECT wh_open_partition_ownership_by_map(@role, @me, @epoch)";
      open.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      open.Parameters.AddWithValue("me", _me);
      open.Parameters.AddWithValue("epoch", epoch);
      var answer = (string?)await open.ExecuteScalarAsync();
      if (answer != "opened") {
        throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
      }
    }
    await _publishAsync(conn, epoch, [_me, _peer]);
  }

  private static async Task _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) {
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT wh_publish_partition_assignment(@role, @me, @epoch, @members, INTERVAL '1 hour')";
      cmd.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      cmd.Parameters.AddWithValue("me", _me);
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

  private static async Task _heartbeatAsync(NpgsqlConnection conn, Guid instance, string metadata) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue(nameof(metadata), metadata);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
  }
}
