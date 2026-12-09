// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A claim says how many inbox rows its acquisition leased (#2958, C9): <c>whizbang.inbox_acquired=N</c>, raised only when
/// N is above zero, as <c>whizbang.outbox_acquisition_full</c> is (171). The claim loop logged "took unowned work" from
/// whether the claim returned inbox streams, which counted streams it merely re-offered; the count rides the claim's
/// response, from rows the claim already aggregates, so nothing is read or written for it.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-claim-runs-only-what-can-find-work</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1120_AClaimAsksOnlyForWorkItCouldTakeNow.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class ClaimInboxAcquiredNoticeSqlTests : EFCoreTestBase {
  private const string NOTICE_PREFIX = "whizbang.inbox_acquired=";

  [Test]
  public async Task AClaimThatLeasesInboxRows_SaysHowManyAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _inboxRowsAsync(conn, count: 3, holder: null);

    var notices = await _claimNoticesAsync(conn, instance);

    await Assert.That(notices).Contains(NOTICE_PREFIX + "3");
  }

  [Test]
  public async Task AClaimThatOnlyReOffersHeldInboxRows_SaysNothingAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _inboxRowsAsync(conn, count: 2, holder: instance);

    var notices = await _claimNoticesAsync(conn, instance);

    await Assert.That(notices.Any(n => n.StartsWith(NOTICE_PREFIX, StringComparison.Ordinal))).IsFalse()
      .Because("a re-offer of held rows acquires nothing, so the claim loop must not read it as taken work");
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task<List<string>> _claimNoticesAsync(NpgsqlConnection conn, Guid instance) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    conn.Notice += Collect;
    try {
      await _execAsync(conn, $"""
        SELECT count(*) FROM claim_work(
          p_instance_id => '{instance}', p_service_name => 'NoticeSvc', p_host_name => 'host', p_process_id => 1,
          p_max_streams => 100, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
        """);
    } finally {
      conn.Notice -= Collect;
    }
    return notices;
  }

  private static Task _registerAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, $$"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ('{{instance}}', 'NoticeSvc', 'host', 1, NOW(), NOW(), '{}'::jsonb)
      """);

  private static Task _inboxRowsAsync(NpgsqlConnection conn, int count, Guid? holder) =>
    _execAsync(conn, $$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestCommand', '{}', '{}', NOW() - INTERVAL '1 minute', gen_random_uuid(), FALSE, 150
        FROM generate_series(1, {{count}}) g
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 0, {{(holder is null ? 0 : 1)}}, 1,
             {{(holder is null ? "NULL" : $"'{holder}'")}}, {{(holder is null ? "NULL" : "NOW() + INTERVAL '5 minutes'")}}
      FROM m
      """);

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
  }
}
