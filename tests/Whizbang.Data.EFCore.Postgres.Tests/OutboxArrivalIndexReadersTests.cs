// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Which installed statements read the outbox's intake indexes (#2958, round 6 C7): <c>idx_outbox_owner_intake</c> and
/// <c>idx_outbox_no_intake</c>, the pair that replaces <c>idx_outbox_pending_arrival</c>, whose only reader was the claim's
/// outbox intake window. With the pair built, every statement that reads pending outbox rows is run once over a backlog
/// shaped like a timer service's (rows scheduled days ahead on many streams, half recorded under a peer's intake and half
/// under none, beside rows the instance holds), and the pair's scan count is read after each. Only the claim's window may
/// read them: any other reader of pending outbox rows by arrival would have lost its index when the swap dropped the old one.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
[Category("Shard5")]
public class OutboxArrivalIndexReadersTests : EFCoreTestBase {
  private const string REPLACED = "idx_outbox_pending_arrival";
  private static readonly string[] _intakeIndexes = ["idx_outbox_owner_intake", "idx_outbox_no_intake"];

  [Test]
  public async Task EveryStatementThatReadsPendingOutboxRows_IsMeasuredAgainstTheArrivalIndexAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await MapModeAsync(conn);
    await SeedStoreAsync(conn, """
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
                             stream_id, partition_number, scheduled_for, intake_owner)
      SELECT gen_random_uuid(), 'timers', 'TimerDue', '{}', '{}', 1, 0, NOW() - INTERVAL '1 hour' + g * INTERVAL '1 ms',
             s.id, g % 10000, NOW() + (1 + g % 7) * INTERVAL '1 day', CASE WHEN g % 2 = 0 THEN @b END
      FROM generate_series(1, 120000) g CROSS JOIN LATERAL (SELECT gen_random_uuid() AS id) s;
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
                             stream_id, partition_number, instance_id, lease_expiry)
      SELECT gen_random_uuid(), 'events', 'Held', '{}', '{}', 1, 1, NOW() - INTERVAL '1 minute', s.id, g % 10000, @a,
             NOW() + INTERVAL '5 minutes'
      FROM generate_series(1, 2000) g CROSS JOIN LATERAL (SELECT gen_random_uuid() AS id) s;
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, lease_expiry, last_activity_at)
      SELECT o.stream_id, o.partition_number, @a, NOW() + INTERVAL '5 minutes', NOW() FROM wh_outbox o WHERE o.instance_id = @a
      ON CONFLICT (stream_id) DO NOTHING;
      """, ("a", A), ("b", B));
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table == "wh_outbox")) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
    await ExecAsync(conn, "ANALYZE wh_outbox; ANALYZE wh_active_streams");
    await Assert.That(await ScalarAsync<long>(conn, "SELECT COUNT(*) FROM pg_indexes WHERE indexname = @i", ("i", REPLACED)))
      .IsEqualTo(0L).Because("precondition: the pair replaced the arrival index");
    var held = await ScalarAsync<Guid>(conn, "SELECT stream_id FROM wh_outbox WHERE instance_id = @a LIMIT 1", ("a", A));
    var timer = await ScalarAsync<Guid>(conn, "SELECT stream_id FROM wh_outbox WHERE instance_id IS NULL LIMIT 1");

    var statements = new (string Name, string Sql)[] {
      // The controls: a read each index is built for. Zero here means the measurement, not the readers, is broken.
      ("control: oldest pending row of no intake owner", "SELECT message_id FROM wh_outbox WHERE processed_at IS NULL AND coalesce_group IS NULL AND intake_owner IS NULL ORDER BY created_at, message_id LIMIT 1"),
      ("control: oldest pending row of B's intake", $"SELECT message_id FROM wh_outbox WHERE processed_at IS NULL AND coalesce_group IS NULL AND intake_owner = '{B}' ORDER BY created_at, message_id LIMIT 1"),
      ("claim_work", $"SELECT count(*) FROM claim_work(p_instance_id => '{A}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1, p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)"),
      ("_wh_claim_has_work", "SELECT _wh_claim_has_work()"),
      ("_wh_claim_acquisition_open(0)", "SELECT _wh_claim_acquisition_open(0::smallint, NOW())"),
      ("count_outstanding_work", $"SELECT * FROM count_outstanding_work('{A}')"),
      ("outbox pull source", $"SELECT EXISTS (SELECT 1 FROM wh_outbox o JOIN wh_active_streams s ON s.stream_id = o.stream_id WHERE s.assigned_instance_id = '{A}' AND o.processed_at IS NULL LIMIT 1)"),
      ("notify_scheduled_retry_due", "SELECT count(*) FROM notify_scheduled_retry_due()"),
      ("fetch_outbox_batch", $"SELECT count(*) FROM fetch_outbox_batch(ARRAY['{held}']::uuid[], '{A}')"),
      ("wh_continue_outbox_streams", $"SELECT count(*) FROM wh_continue_outbox_streams('{A}', ARRAY['{held}']::uuid[], ARRAY[NULL]::uuid[])"),
      ("streams with pending messages", $"SELECT o.stream_id FROM wh_outbox o WHERE o.stream_id = ANY(ARRAY['{timer}','{held}']::uuid[]) AND o.processed_at IS NULL"),
      ("service backlog (outbox)", "SELECT count(*) FROM (SELECT 1 FROM wh_outbox WHERE processed_at IS NULL AND (scheduled_for IS NULL OR scheduled_for <= now()) AND priority <= 399 LIMIT 1000) c"),
      ("service backlog (idle band)", "SELECT count(*) FROM (SELECT 1 FROM wh_outbox WHERE processed_at IS NULL AND (scheduled_for IS NULL OR scheduled_for <= now()) AND priority > 399 LIMIT 1000) e"),
      ("wh_release_lapsed_leases", "SELECT wh_release_lapsed_leases(INTERVAL '10 minutes')"),
      ("wh_perform_maintenance", "SELECT count(*) FROM wh_perform_maintenance(NULL)"),
      ("cleanup_completed_streams", $"SELECT cleanup_completed_streams(ARRAY['{timer}','{held}']::uuid[])"),
      ("coalesce group stats", "SELECT coalesce_group, count(*) FROM wh_outbox WHERE coalesce_group IS NOT NULL AND processed_at IS NULL GROUP BY coalesce_group"),
      ("store_outbox_messages", $$"""SELECT count(*) FROM store_outbox_messages('[{"MessageId":"{{(Guid)Whizbang.Core.ValueObjects.TrackedGuid.New()}}","Destination":"t","MessageType":"M","EnvelopeType":"E","Envelope":{"p":{"n":1} },"Metadata":{},"Scope":null,"StreamId":"{{timer}}","IsEvent":false}]'::jsonb, NULL, NULL, NOW(), 10000)"""),
      ("complete_outbox_published", $"SELECT complete_outbox_published(ARRAY(SELECT message_id FROM wh_outbox WHERE instance_id = '{A}' LIMIT 5), FALSE)"),
      // Due unowned rows: the window now takes heads, walks their runs and leases them.
      ("claim_work over due rows", $"UPDATE wh_outbox SET scheduled_for = NULL WHERE message_id IN (SELECT message_id FROM wh_outbox WHERE instance_id IS NULL ORDER BY created_at LIMIT 300); SELECT count(*) FROM claim_work(p_instance_id => '{A}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1, p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)"),
      ("claim_work by an instance owning nothing", $"SELECT count(*) FROM claim_work(p_instance_id => '{B}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1, p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)"),
    };

    var readers = new List<string>();
    foreach (var (name, sql) in statements) {
      var before = await _scansAsync(conn);
      await ExecAsync(conn, sql);
      var after = await _scansAsync(conn);
      Console.WriteLine($"{name}: {after - before} scans of the outbox intake indexes");
      if (after > before) {
        readers.Add(name);
      }
    }

    Console.WriteLine($"readers: {string.Join(", ", readers)}");
    await Assert.That(readers).Contains("control: oldest pending row of no intake owner").Because("the measurement must see each index's own read");
    await Assert.That(readers).Contains("control: oldest pending row of B's intake");
    // The claim's outbox intake window was the arrival index's only reader before the swap, and is the pair's only one by
    // arrival after. The safety sweep (#3440) never read the arrival index: it steps from owner to owner in the owner-led
    // one, and only when that is built.
    await Assert.That(readers.Where(r => !r.StartsWith("control", StringComparison.Ordinal) && !r.StartsWith("claim_work", StringComparison.Ordinal)
        && r != "wh_release_lapsed_leases"))
      .IsEmpty().Because("a reader outside the claim's window lost its index when the pair replaced the arrival index");
  }

  private static async Task<long> _scansAsync(NpgsqlConnection conn) {
    await ExecAsync(conn, "SELECT pg_stat_force_next_flush()");
    await ExecAsync(conn, "SELECT pg_stat_clear_snapshot()");
    return await ScalarAsync<long>(conn,
      "SELECT COALESCE(SUM(idx_scan), 0)::bigint FROM pg_stat_user_indexes WHERE indexrelname = ANY(@i) AND schemaname = current_schema()",
      ("i", _intakeIndexes));
  }
}
