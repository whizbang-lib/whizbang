// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3007 defect B at the volume it was found at (owner decision 6B): one instance holds 5,400 inbox events whose handler
/// completes about one every ten seconds and whose leases outrun that, while 13,000 interactive commands keep arriving.
/// Neither side may starve the other: the commands complete within a bound while the held set exists, and the held set
/// keeps completing while commands keep arriving.
/// </summary>
/// <remarks>
/// <para>
/// The claim is the real <c>claim_work</c>, asked for the rows the real <see cref="AdaptiveOutstandingBudget"/> allows
/// for this instance's live leases, as the claim loop asks (<c>_acquireRowBound</c>: the headroom, never below one row and
/// one stream). One cycle is ten seconds of the loop. Nothing reads a clock: a lease lapses when the test rewrites its
/// <c>lease_expiry</c> into the past, thirty cycles (the 300-second default lease) after it was taken.
/// </para>
/// <para>
/// Dispatch is modeled as the inbox dispatch worker runs it: eight first-in, first-out queues keyed by stream, each row
/// queued as its lease is taken. A command at a queue's head completes at once; a held event at a head takes the handler,
/// which completes one held event a cycle. A row whose lease lapsed leaves its queue (its hold is gone) and is queued again
/// at the back when it is leased again. Completing a row deletes it, as the completion flush does.
/// </para>
/// </remarks>
/// <docs>operations/workers/claim-worker</docs>
[Category("Integration")]
[Category("Shard5")]
public class HeldSetStarvationVolumeSqlTests : EFCoreTestBase {
  private const int HELD = 5_400;
  private const int FRESH = 13_000;
  private const int FRESH_PER_CYCLE = 100;
  private const int LEASE_CYCLES = 30;
  private const int LEASE_SECONDS = 300;
  private const int QUEUES = 8;
  private const int FRESH_BOUND_CYCLES = 240;
  private const double HELD_MIN_PER_CYCLE = 0.5;

  [Test]
  public async Task AHeldSetThatOutrunsItsLeases_AndFreshCommandsArrivingBesideIt_NeitherStarvesTheOtherAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _executeAsync(conn, $$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT md5('held' || g)::uuid, 'Projection', 'Held.Event', '{}', '{}', NOW() - INTERVAL '1 hour',
               md5('held-stream' || (g % 540))::uuid, TRUE, 150
        FROM generate_series(1, {{HELD}}) g
        RETURNING message_id, stream_id, received_at)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 0, 1, compute_partition(m.stream_id, 10000),
             '{{instance}}', NOW() + INTERVAL '300 seconds'
      FROM m
      """);
    var budget = new AdaptiveOutstandingBudget(LEASE_SECONDS, ceiling: 10_000);
    var queues = Enumerable.Range(0, QUEUES).Select(_ => new LinkedList<(Guid Id, bool Held)>()).ToArray();
    var leasedAt = new Dictionary<Guid, int>();
    var heldIds = new HashSet<Guid>();
    await _seedHeldQueuesAsync(conn, instance, queues, leasedAt, heldIds);

    var freshArrived = 0;
    var freshDone = 0;
    var heldDone = 0;
    var heldDoneWhileFreshPending = 0;
    var cyclesWithFreshPending = 0;
    var freshFinishedAt = -1;
    for (var cycle = 1; cycle <= FRESH_BOUND_CYCLES && (freshDone < FRESH || heldDone < HELD); cycle++) {
      if (freshArrived < FRESH) {
        await _arriveAsync(conn, freshArrived, FRESH_PER_CYCLE);
        freshArrived += FRESH_PER_CYCLE;
      }
      var freshPending = freshArrived - freshDone > 0;
      // Leases taken thirty cycles ago lapse: the rows leave their queues, and the claim may take them again.
      var lapsed = leasedAt.Where(l => cycle - l.Value >= LEASE_CYCLES).Select(l => l.Key).ToArray();
      if (lapsed.Length > 0) {
        await _executeAsync(conn, "UPDATE wh_inbox_state SET lease_expiry = NOW() - INTERVAL '1 second' WHERE message_id = ANY(@ids)", lapsed);
        foreach (var id in lapsed) {
          leasedAt.Remove(id);
          foreach (var q in queues) {
            _ = q.Remove(q.FirstOrDefault(e => e.Id == id));
          }
        }
      }

      var outstanding = (int)await _scalarAsync(conn,
        $"SELECT count(*) FROM wh_inbox_state WHERE instance_id = '{instance}' AND lease_expiry > NOW() AND processed_at IS NULL");
      var rows = Math.Max(1, Math.Min(budget.Headroom(outstanding), 10_000));
      await _claimAsync(conn, instance, rows);
      // What the claim leased (or renewed) and no queue holds yet joins the back of its stream's queue.
      foreach (var (id, stream, isEvent) in await _liveLeasesAsync(conn, instance)) {
        if (leasedAt.ContainsKey(id)) {
          continue;
        }
        leasedAt[id] = cycle;
        queues[(stream.GetHashCode() & int.MaxValue) % QUEUES].AddLast((id, isEvent));
      }

      // Dispatch: commands at a head complete at once; the handler completes one held event a cycle.
      var completed = new List<Guid>();
      var handlerFree = true;
      foreach (var q in queues) {
        while (q.First is { } head && (!head.Value.Held || handlerFree)) {
          if (head.Value.Held) {
            handlerFree = false;
            heldDone++;
            if (freshPending) {
              heldDoneWhileFreshPending++;
            }
          } else {
            freshDone++;
          }
          completed.Add(head.Value.Id);
          leasedAt.Remove(head.Value.Id);
          q.RemoveFirst();
        }
      }
      if (completed.Count > 0) {
        await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids); DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", [.. completed]);
      }
      budget.Observe(completed.Count, TimeSpan.FromSeconds(10));
      if (freshPending) {
        cyclesWithFreshPending++;
      }
      if (freshDone >= FRESH && freshFinishedAt < 0) {
        freshFinishedAt = cycle;
      }
    }

    await Assert.That(freshDone).IsEqualTo(FRESH)
      .Because($"every command completes within {FRESH_BOUND_CYCLES} cycles while the held set exists; {freshDone} did");
    await Assert.That(heldDoneWhileFreshPending).IsGreaterThanOrEqualTo((int)(cyclesWithFreshPending * HELD_MIN_PER_CYCLE))
      .Because($"the held set keeps completing while commands keep arriving: {heldDoneWhileFreshPending} held events in "
        + $"{cyclesWithFreshPending} cycles with commands pending");
  }

  private static async Task _seedHeldQueuesAsync(NpgsqlConnection conn, Guid instance,
      LinkedList<(Guid Id, bool Held)>[] queues, Dictionary<Guid, int> leasedAt, HashSet<Guid> heldIds) {
    foreach (var (id, stream, _) in await _liveLeasesAsync(conn, instance)) {
      leasedAt[id] = 0;
      heldIds.Add(id);
      queues[(stream.GetHashCode() & int.MaxValue) % QUEUES].AddLast((id, true));
    }
  }

  private static Task _arriveAsync(NpgsqlConnection conn, int from, int count) => _executeAsync(conn, $$"""
    WITH m AS (
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
      SELECT md5('fresh' || g)::uuid, 'CommandHandler', 'Fresh.Command', '{}', '{}', NOW(), md5('fresh-stream' || g)::uuid, FALSE, 50
      FROM generate_series({{from + 1}}, {{from + count}}) g
      RETURNING message_id, stream_id, received_at)
    INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
    SELECT m.message_id, m.stream_id, m.received_at, 50, FALSE, 0, 0, compute_partition(m.stream_id, 10000) FROM m
    """);

  private static async Task<List<(Guid Id, Guid Stream, bool IsEvent)>> _liveLeasesAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      SELECT message_id, stream_id, is_event FROM wh_inbox_state
      WHERE instance_id = '{instance}' AND lease_expiry > NOW() AND processed_at IS NULL
      ORDER BY received_at, message_id
      """;
    var rows = new List<(Guid, Guid, bool)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetBoolean(2)));
    }
    return rows;
  }

  private static async Task _claimAsync(NpgsqlConnection conn, Guid instance, int rows) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM claim_work(
        p_instance_id => @inst, p_service_name => 'volume', p_host_name => 'volume-host', p_process_id => 1,
        p_max_streams => @rows, p_partition_count => 10000, p_lease_seconds => @lease, p_max_rows => @rows,
        p_allow_steal => FALSE, p_acquire_inbox => TRUE, p_drain_stores => TRUE)
      """;
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue(nameof(rows), rows);
    cmd.Parameters.AddWithValue("lease", LEASE_SECONDS);
    await cmd.ExecuteScalarAsync();
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, Guid[]? ids = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    if (ids is not null) {
      cmd.Parameters.AddWithValue(nameof(ids), ids);
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
