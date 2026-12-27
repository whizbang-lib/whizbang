// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The inbox and perspective-work writers under concurrency: instances whose claims, failure flushes, completions,
/// renewals and releases overlap on the same rows never deadlock, and overlapping claims never let a stream's later
/// row out ahead of an earlier one (#3002, #3003, migrations 1710 to 1712).
/// </summary>
/// <remarks>
/// <para>
/// The deadlock rounds run with no instance registered, so every claim takes every stream (the overlap a fleet meets
/// when every heartbeat looks stale), each instance writes its rows in a shuffled order, and each also reports late on
/// rows it held in earlier rounds (a handler that outlived its lease), which by then another instance may hold. Before
/// 1710 two failure flushes that met on two rows in opposite orders lost one of them to 40P01.
/// </para>
/// <para>
/// The order rounds run in map mode, four instances each owning a quarter of the partitions, so a stream has one
/// owner and its order is the owner's to keep. Each round an instance's first claim is left in flight (its rows locked,
/// not yet leased) while a second claim of the same instance runs and its work is drained: the interleaving in which a
/// claim that skips a held row and leases the row behind it puts the later row out first. Deterministic by
/// construction: every step is awaited, nothing depends on timing.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/failure-and-recovery#one-lock-order-per-work-table</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1710_InboxAndPerspectiveWritersLockInOneOrder.sql</code-under-test>
[Category("Shard2")]
public class InboxPerspectiveLockOrderStressSqlTests : EFCoreTestBase {
  private const int INSTANCES = 4;
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const string PERSPECTIVE_A = "Test.PerspectiveA";
  private const string PERSPECTIVE_B = "Test.PerspectiveB";

  // --- never a deadlock ----------------------------------------------------------------------------------

  [Test]
  public async Task ConcurrentInboxClaimsFailuresCompletionsRenewalsAndReleases_NeverDeadlockAsync() {
    var instances = _instances();
    await using var setup = await _openAsync();
    await _seedInboxAsync(setup, streams: 30, rowsPerStream: 12, owners: null);

    var deadlocks = new ConcurrentBag<string>();
    var late = instances.ToDictionary(i => i, _ => new List<Guid>());
    for (var round = 0; round < 40; round++) {
      await Task.WhenAll(instances.Select((instance, n) => _guardAsync(deadlocks, $"round {round}, instance {n}", async () => {
        var random = new Random((round * 31) + n);
        await using var conn = await _openAsync();
        await _claimWorkAsync(conn, instance, maxRows: 40);
        var held = await _idsAsync(conn, "SELECT message_id FROM wh_inbox_state WHERE instance_id = @inst", instance);
        var rows = _shuffle(held.Concat(late[instance]).Distinct(), random);
        late[instance] = [.. held];
        var parts = _split(rows, 4);
        await Task.WhenAll(
          _withAsync(c => _inboxFailuresAsync(c, parts[0])),
          _withAsync(c => _commitAsync(c, instance, parts[1])),
          _withAsync(c => _execAsync(c, "SELECT wh_renew_held_leases('inbox', @inst, @ids, 300)", instance, parts[2])),
          _withAsync(c => _execAsync(c, "SELECT release_unprocessed_inbox(@inst, @ids)", instance, parts[3])));
      })));
      // Between rounds, with nothing in flight: failed rows come due and a fifth of the leases lapse.
      await _execAsync(setup, """
        UPDATE wh_inbox_state SET scheduled_for = NULL,
          lease_expiry = CASE WHEN instance_id IS NOT NULL AND get_byte(uuid_send(message_id), 15) % 5 = 0
                              THEN NOW() - INTERVAL '1 second' ELSE lease_expiry END
        """);
    }

    await Assert.That(deadlocks).IsEmpty()
      .Because("every waiting writer of wh_inbox_state takes its rows in message_id order, so no two can wait on each other");

    // Nothing is stranded: with completions only, the queue drains.
    for (var round = 0; round < 60 && await _scalarAsync(setup, "SELECT count(*) FROM wh_inbox_state WHERE processed_at IS NULL") > 0; round++) {
      await _execAsync(setup, "UPDATE wh_inbox_state SET scheduled_for = NULL, lease_expiry = NOW() - INTERVAL '1 second' WHERE instance_id IS NOT NULL OR scheduled_for IS NOT NULL");
      await _claimWorkAsync(setup, instances[0], maxRows: 400);
      await _commitAsync(setup, instances[0], await _idsAsync(setup, "SELECT message_id FROM wh_inbox_state WHERE instance_id = @inst", instances[0]));
    }
    await Assert.That(await _scalarAsync(setup, "SELECT count(*) FROM wh_inbox_state WHERE processed_at IS NULL")).IsEqualTo(0)
      .Because("no row is left that a claim cannot take");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ConcurrentPerspectiveClaimsFailuresCompletionsRenewalsAndReleases_NeverDeadlockAsync(bool indexesBuilt) {
    var instances = _instances();
    await using var setup = await _openAsync();
    if (indexesBuilt) {
      await _buildIndexesAsync(setup);
    }
    await _seedPerspectiveAsync(setup, streams: 30, eventsPerStream: 6, owners: null);

    var deadlocks = new ConcurrentBag<string>();
    var late = instances.ToDictionary(i => i, _ => new List<Guid>());
    for (var round = 0; round < 40; round++) {
      await Task.WhenAll(instances.Select((instance, n) => _guardAsync(deadlocks, $"round {round}, instance {n}", async () => {
        var random = new Random((round * 31) + n);
        await using var conn = await _openAsync();
        await _claimWorkAsync(conn, instance, maxRows: 40);
        var held = await _idsAsync(conn, "SELECT event_work_id FROM wh_perspective_events WHERE instance_id = @inst", instance);
        var rows = _shuffle(held.Concat(late[instance]).Distinct(), random);
        late[instance] = [.. held];
        var parts = _split(rows, 6);
        await Task.WhenAll(
          _withAsync(c => _perspectiveFailuresAsync(c, parts[0])),
          _withAsync(c => _execAsync(c, "SELECT flush_completions(NULL::uuid[], NULL::jsonb, @ids, NULL::jsonb)", null, parts[1])),
          _withAsync(c => _execAsync(c, "SELECT complete_perspective_events(@ids)", null, parts[2])),
          _withAsync(c => _execAsync(c, "SELECT wh_renew_held_leases('perspective_event', @inst, @ids, 300)", instance, parts[3])),
          _withAsync(c => _execAsync(c, """
            SELECT release_unstarted_leases(@inst, ARRAY[]::uuid[],
              ARRAY(SELECT DISTINCT stream_id FROM wh_perspective_events WHERE event_work_id = ANY(@ids)))
            """, instance, parts[4])),
          _withAsync(c => _execAsync(c, """
            SELECT complete_perspective_cursor_work(p.stream_id, p.perspective_name::text, p.events[1], to_jsonb(p.events), 2::smallint)
            FROM (SELECT stream_id, perspective_name, array_agg(event_id ORDER BY event_id DESC) AS events
                  FROM wh_perspective_events WHERE event_work_id = ANY(@ids) GROUP BY 1, 2 ORDER BY 1, 2) p
            """, null, parts[5])));
      })));
      await _execAsync(setup, """
        UPDATE wh_perspective_events SET scheduled_for = NULL,
          lease_expiry = CASE WHEN instance_id IS NOT NULL AND get_byte(uuid_send(stream_id), 15) % 5 = 0
                              THEN NOW() - INTERVAL '1 second' ELSE lease_expiry END
        WHERE processed_at IS NULL
        """);
    }

    await Assert.That(deadlocks).IsEmpty()
      .Because("every waiting writer of wh_perspective_events takes its rows in (stream_id, perspective_name, event_id) order");

    // Drained by every instance in turn: a stream another live instance holds in the ledger is that instance's to claim,
    // not the first instance's (the claim's ownership rule), so a drain by one instance alone leaves the others' streams.
    for (var round = 0; round < 60 && await _scalarAsync(setup, "SELECT count(*) FROM wh_perspective_events WHERE processed_at IS NULL") > 0; round++) {
      foreach (var instance in instances) {
        await _execAsync(setup, "UPDATE wh_perspective_events SET scheduled_for = NULL, lease_expiry = NOW() - INTERVAL '1 second' WHERE processed_at IS NULL AND (instance_id IS NOT NULL OR scheduled_for IS NOT NULL)");
        await _claimWorkAsync(setup, instance, maxRows: 400);
        await _execAsync(setup, "SELECT complete_perspective_events(@ids)", null,
          await _idsAsync(setup, "SELECT event_work_id FROM wh_perspective_events WHERE instance_id = @inst AND processed_at IS NULL", instance));
      }
    }
    await Assert.That(await _scalarAsync(setup, "SELECT count(*) FROM wh_perspective_events WHERE processed_at IS NULL")).IsEqualTo(0)
      .Because("no row is left that a claim cannot take");
  }

  // --- order, end to end -----------------------------------------------------------------------------------

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Inbox_OverlappingClaimsAndLapsingLeases_DispatchEveryStreamInOrderAsync(bool injectFailures) {
    var instances = _instances();
    await using var setup = await _openAsync();
    await _mapModeAsync(setup, instances);
    var streams = await _seedInboxAsync(setup, streams: 40, rowsPerStream: 6, owners: instances);
    var total = streams.Values.Sum(s => s.Count);

    // Per stream, the rows dispatched so far; a row may go out only when every earlier row of its stream has.
    var position = streams.SelectMany(s => s.Value.Select((id, i) => (id, s.Key, i))).ToDictionary(x => x.id, x => (Stream: x.Key, Index: x.i));
    var dispatched = new ConcurrentDictionary<Guid, int>();
    var violations = new ConcurrentBag<string>();
    var deadlocks = new ConcurrentBag<string>();

    async Task DrainAsync(Guid instance) {
      await using var conn = await _openAsync();
      var batch = await _idsAsync(conn, """
        SELECT f.message_id
        FROM fetch_inbox_batch_in_stream_order(
          ARRAY(SELECT DISTINCT s.stream_id FROM wh_inbox_state s WHERE s.instance_id = @inst AND s.lease_expiry > NOW()), @inst) f
        ORDER BY f.stream_id, f.stream_position
        """, instance);
      var done = new List<Guid>();
      var failed = new List<Guid>();
      foreach (var id in batch) {
        var (stream, index) = position[id];
        var first = dispatched.AddOrUpdate(id, 1, (_, n) => n + 1) == 1;
        if (first) {
          var missing = streams[stream].Take(index).Where(earlier => !dispatched.ContainsKey(earlier)).ToList();
          if (missing.Count > 0) {
            violations.Add($"row {index} of a stream was dispatched before its row(s) {string.Join(", ", missing.Select(m => position[m].Index))}");
          }
        }
        // Every seventh row is left in flight on its first dispatch (a slow handler): it is completed when the drain
        // sees it again, under its live lease or after the lease lapsed and the claim took it back. With failures
        // injected, every ninth row fails its first attempt and is retried.
        if (first && id.GetHashCode() % 7 == 3) {
          continue;
        }
        (injectFailures && first && id.GetHashCode() % 9 == 0 ? failed : done).Add(id);
      }
      await _commitAsync(conn, instance, done);
      await _inboxFailuresAsync(conn, failed);
    }

    // Until every row is completed, not merely dispatched once: a row left in flight (a slow handler) or failed on its
    // first dispatch is completed on a later round, and stopping at the first dispatch of the last row left those.
    for (var round = 0; round < 80 && await _scalarAsync(setup, "SELECT count(*) FROM wh_inbox_state") > 0; round++) {
      foreach (var instance in instances) {
        await _heartbeatAsync(setup, instance);
      }
      await Task.WhenAll(instances.Select((instance, n) => _guardAsync(deadlocks, $"round {round}, instance {n}", async () => {
        // The first claim stays in flight: its rows are locked and not yet leased while the second claim runs.
        await using var inFlight = await _openAsync();
        await using var tx = await inFlight.BeginTransactionAsync();
        await _claimWorkAsync(inFlight, instance, maxRows: 5, tx);
        await using var second = await _openAsync();
        await _claimWorkAsync(second, instance, maxRows: 60);
        await DrainAsync(instance);
        await tx.CommitAsync();
        await DrainAsync(instance);
      })));
      // Between rounds, with nothing in flight: failed rows come due and a fifth of the streams' leases lapse.
      await _execAsync(setup, """
        UPDATE wh_inbox_state SET scheduled_for = NULL,
          lease_expiry = CASE WHEN instance_id IS NOT NULL AND get_byte(uuid_send(stream_id), 15) % 5 = 0
                              THEN NOW() - INTERVAL '1 second' ELSE lease_expiry END
        """);
    }

    await Assert.That(deadlocks).IsEmpty();
    await Assert.That(violations).IsEmpty()
      .Because("a stream's rows go out in its order: a claim never leases a row past one another session holds; "
        + $"{violations.Count} out of order, for example: {violations.FirstOrDefault()}");
    await Assert.That(dispatched.Count).IsEqualTo(total).Because("every row was dispatched: a skipped row is taken later, never stranded");
    await Assert.That(await _scalarAsync(setup, "SELECT count(*) FROM wh_inbox_state")).IsEqualTo(0).Because("and completed");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Perspective_OverlappingClaimsAndLapsingLeases_LeaseEveryPairInOrderAsync(bool injectFailures) {
    var instances = _instances();
    await using var setup = await _openAsync();
    await _mapModeAsync(setup, instances);
    // One perspective: a claim in flight then holds its streams whole, so the second claim, which leases nothing past a
    // held row, touches none of the first one's streams (their ledger rows are the first claim's until it commits).
    await _seedPerspectiveAsync(setup, streams: 40, eventsPerStream: 4, owners: instances, perspectives: [PERSPECTIVE_A]);
    var total = await _scalarAsync(setup, "SELECT count(*) FROM wh_perspective_events");

    var violations = new ConcurrentBag<string>();
    var deadlocks = new ConcurrentBag<string>();
    var failedOnce = new ConcurrentDictionary<Guid, bool>();
    var completed = 0L;

    // What the instance holds, checked against the committed state: a held row with an earlier row of its stream and
    // perspective that is neither held by the instance nor done was leased out of order.
    async Task WorkAsync(Guid instance) {
      await using var conn = await _openAsync();
      var outOfOrder = await _scalarAsync(conn, """
        SELECT count(*) FROM wh_perspective_events l
        WHERE l.instance_id = @inst AND l.lease_expiry > NOW() AND l.processed_at IS NULL
          AND EXISTS (SELECT 1 FROM wh_perspective_events e
                      WHERE e.stream_id = l.stream_id AND e.perspective_name = l.perspective_name
                        AND e.stream_version < l.stream_version AND e.processed_at IS NULL
                        AND NOT (e.instance_id IS NOT DISTINCT FROM @inst AND e.lease_expiry > NOW()))
        """, instance);
      if (outOfOrder > 0) {
        violations.Add($"{outOfOrder} row(s) leased while an earlier row of their stream and perspective was not held");
      }
      var held = await _idsAsync(conn, "SELECT event_work_id FROM wh_perspective_events WHERE instance_id = @inst AND lease_expiry > NOW() AND processed_at IS NULL", instance);
      var failed = injectFailures ? held.Where(id => id.GetHashCode() % 9 == 0 && failedOnce.TryAdd(id, true)).ToList() : [];
      var done = held.Except(failed).ToList();
      await _perspectiveFailuresAsync(conn, failed);
      await _execAsync(conn, "SELECT flush_completions(NULL::uuid[], NULL::jsonb, @ids, NULL::jsonb)", null, done);
      Interlocked.Add(ref completed, done.Count);
    }

    for (var round = 0; round < 80 && Interlocked.Read(ref completed) < total; round++) {
      foreach (var instance in instances) {
        await _heartbeatAsync(setup, instance);
      }
      await Task.WhenAll(instances.Select((instance, n) => _guardAsync(deadlocks, $"round {round}, instance {n}", async () => {
        await using var inFlight = await _openAsync();
        await using var tx = await inFlight.BeginTransactionAsync();
        await _claimWorkAsync(inFlight, instance, maxRows: 5, tx);
        await using var second = await _openAsync();
        await _claimWorkAsync(second, instance, maxRows: 60);
        await WorkAsync(instance);
        await tx.CommitAsync();
        await WorkAsync(instance);
      })));
      // Between rounds, with nothing in flight: failed rows come due and a fifth of the streams' leases lapse.
      await _execAsync(setup, """
        UPDATE wh_perspective_events SET scheduled_for = NULL,
          lease_expiry = CASE WHEN instance_id IS NOT NULL AND get_byte(uuid_send(stream_id), 15) % 5 = 0
                              THEN NOW() - INTERVAL '1 second' ELSE lease_expiry END
        """);
    }

    await Assert.That(deadlocks).IsEmpty();
    await Assert.That(violations).IsEmpty()
      .Because("a stream's perspective is leased in its order: a claim never leases a row past one another session holds; "
        + $"for example: {violations.FirstOrDefault()}");
    await Assert.That(await _scalarAsync(setup, "SELECT count(*) FROM wh_perspective_events")).IsEqualTo(0)
      .Because("every row was leased and completed: a skipped row is taken later, never stranded");
  }

  // --- helpers ---------------------------------------------------------------------------------------

  private Task<NpgsqlConnection> _openAsync() => WorkTableLockOrder.OpenAsync(ConnectionString);

  private static Guid[] _instances() => [.. Enumerable.Range(0, INSTANCES).Select(_ => TrackedGuid.New().Value)];

  private async Task _withAsync(Func<NpgsqlConnection, Task> action) {
    await using var conn = await _openAsync();
    await action(conn);
  }

  /// <summary>Runs an actor, recording a deadlock it loses instead of throwing; anything else propagates.</summary>
  private static async Task _guardAsync(ConcurrentBag<string> deadlocks, string who, Func<Task> actor) {
    try {
      await actor();
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
      deadlocks.Add($"{who}: {ex.MessageText} {ex.Detail} {ex.Where}");
    }
  }

  private static List<Guid> _shuffle(IEnumerable<Guid> ids, Random random) {
    var list = ids.ToList();
    for (var i = list.Count - 1; i > 0; i--) {
      var j = random.Next(i + 1);
      (list[i], list[j]) = (list[j], list[i]);
    }
    return list;
  }

  /// <summary>Deals the rows into <paramref name="parts"/> overlapping hands: each row goes to two writers.</summary>
  private static List<List<Guid>> _split(List<Guid> rows, int parts) {
    var hands = Enumerable.Range(0, parts).Select(_ => new List<Guid>()).ToList();
    for (var i = 0; i < rows.Count; i++) {
      hands[i % parts].Add(rows[i]);
      hands[(i + 1) % parts].Insert(0, rows[i]);
    }
    return hands;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, Guid? instance = null, List<Guid>? ids = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    if (instance is { } inst) {
      cmd.Parameters.AddWithValue(nameof(inst), inst);
    }
    if (ids is not null) {
      cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, Guid? instance = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    if (instance is { } inst) {
      cmd.Parameters.AddWithValue(nameof(inst), inst);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<List<Guid>> _idsAsync(NpgsqlConnection conn, string sql, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue("inst", instance);
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  private static async Task _claimWorkAsync(NpgsqlConnection conn, Guid instance, int maxRows, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = @"SELECT count(*) FROM claim_work(
      p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
      p_max_streams => @rows, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => @rows,
      p_drain_stores => TRUE)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("rows", maxRows);
    await cmd.ExecuteScalarAsync();
  }

  private static Task _inboxFailuresAsync(NpgsqlConnection conn, List<Guid> ids) => _failuresAsync(conn, "inbox", ids);

  private static Task _perspectiveFailuresAsync(NpgsqlConnection conn, List<Guid> ids) => _failuresAsync(conn, "perspective_event", ids);

  /// <summary>A failure flush, as the batched flusher sends it.</summary>
  private static async Task _failuresAsync(NpgsqlConnection conn, string category, List<Guid> ids) {
    if (ids.Count == 0) {
      return;
    }
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT flush_completions(NULL::uuid[], NULL::jsonb, NULL::uuid[], @f::jsonb)";
    cmd.Parameters.AddWithValue("f", JsonSerializer.Serialize(new[] {
      new { Category = category, Items = ids.Select(id => new { MessageId = id, CompletedStatus = 0, Error = "failed", Reason = 1 }) },
    }));
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _commitAsync(NpgsqlConnection conn, Guid instance, List<Guid> ids) {
    if (ids.Count == 0) {
      return;
    }
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM commit_handler_batch(@r::jsonb)";
    cmd.Parameters.AddWithValue("r", JsonSerializer.Serialize(ids.Select(id => new {
      handler_id = Guid.NewGuid(),
      instance_id = instance,
      inbox_completion = new { MessageId = id, Status = 2 },
    })));
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("metadata", SUPPORTS_MAP);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _buildIndexesAsync(NpgsqlConnection conn) {
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table is "wh_inbox_state" or "wh_outbox" or "wh_perspective_events")) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
  }

  /// <summary>
  /// Ownership by map over the instances, each owning its share of the partitions, with the indexes a running service
  /// builds after the migrations.
  /// </summary>
  private static async Task _mapModeAsync(NpgsqlConnection conn, Guid[] instances) {
    await _buildIndexesAsync(conn);
    foreach (var instance in instances) {
      await _heartbeatAsync(conn, instance);
    }
    long epoch;
    await using (var vote = conn.CreateCommand()) {
      vote.CommandText = "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '1 hour', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'";
      vote.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      vote.Parameters.AddWithValue("a", instances[0]);
      epoch = Convert.ToInt64(await vote.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
    await using (var publish = conn.CreateCommand()) {
      publish.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '1 hour')";
      publish.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      publish.Parameters.AddWithValue("a", instances[0]);
      publish.Parameters.AddWithValue(nameof(epoch), epoch);
      publish.Parameters.AddWithValue("members", instances);
      await publish.ExecuteNonQueryAsync();
    }
    await _execAsync(conn, """
      UPDATE wh_partition_ownership
      SET owner_instance_id = next_owner_instance_id, epoch = epoch + 1, state = 'active',
          next_owner_instance_id = NULL, handover_deadline = NULL
      WHERE state = 'handing_over'
      """);
    await using var open = conn.CreateCommand();
    open.CommandText = "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)";
    open.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
    open.Parameters.AddWithValue("a", instances[0]);
    open.Parameters.AddWithValue(nameof(epoch), epoch);
    var answer = (string)(await open.ExecuteScalarAsync())!;
    if (answer != "opened") {
      throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
    }
    // Each instance has claimed before: its notify watermarks exist. An instance's very first claim inserts them, and a
    // second claim of the same instance in flight beside it would wait on that insert, which is not what is under test.
    await using var primed = conn.CreateCommand();
    primed.CommandText = """
      INSERT INTO wh_notify_state (instance_id, payload_kind, last_work_at)
      SELECT i, k, NOW() FROM unnest(@instances) AS i CROSS JOIN (VALUES ('outbox'), ('inbox'), ('perspective')) AS kinds(k)
      ON CONFLICT DO NOTHING
      """;
    primed.Parameters.AddWithValue(nameof(instances), instances);
    await primed.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Pending commands on new streams, interleaved in arrival order. With <paramref name="owners"/> (map mode) each row
  /// carries its partition and that partition's owner as its intake owner, as the store writes them. Returns each
  /// stream's rows in order.
  /// </summary>
  private static async Task<Dictionary<Guid, List<Guid>>> _seedInboxAsync(
      NpgsqlConnection conn, int streams, int rowsPerStream, Guid[]? owners) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH s AS (SELECT k, gen_random_uuid() AS stream_id FROM generate_series(1, @streams) k),
      m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestCommand', '{}', '{}',
               TIMESTAMPTZ '2026-01-01' + ((r * @streams) + s.k) * INTERVAL '1 millisecond', s.stream_id, FALSE, 150
        FROM generate_series(1, @rows) r CROSS JOIN s
        RETURNING message_id, stream_id, received_at),
      st AS (
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, intake_owner)
        SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 1, 0,
               CASE WHEN @map THEN compute_partition(m.stream_id, 10000) ELSE 0 END,
               (SELECT o.owner_instance_id FROM wh_partition_ownership o
                WHERE @map AND o.partition_number = compute_partition(m.stream_id, 10000) % 10000)
        FROM m)
      SELECT m.stream_id, m.message_id FROM m ORDER BY m.stream_id, m.received_at, m.message_id
      """;
    cmd.Parameters.AddWithValue(nameof(streams), streams);
    cmd.Parameters.AddWithValue("rows", rowsPerStream);
    cmd.Parameters.AddWithValue("map", owners is not null);
    var byStream = new Dictionary<Guid, List<Guid>>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      if (!byStream.TryGetValue(reader.GetGuid(0), out var rows)) {
        byStream[reader.GetGuid(0)] = rows = [];
      }
      rows.Add(reader.GetGuid(1));
    }
    return byStream;
  }

  /// <summary>
  /// Pending work for two perspectives (or the ones named) on new streams, the events interleaved in time and versioned in their stream's
  /// order. With <paramref name="owners"/> (map mode) each row carries its partition and that partition's owner.
  /// </summary>
  private static async Task _seedPerspectiveAsync(
      NpgsqlConnection conn, int streams, int eventsPerStream, Guid[]? owners, string[]? perspectives = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH s AS (SELECT k, gen_random_uuid() AS stream_id FROM generate_series(1, @streams) k)
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
                                         created_at, priority, stream_version, intake_owner)
      SELECT gen_random_uuid(), s.stream_id, p.name,
             ('01900000-0000-7000-8000-' || lpad(to_hex((e * @streams) + s.k), 12, '0'))::uuid,
             CASE WHEN @map THEN compute_partition(s.stream_id, 10000) ELSE 0 END, 0, 0, NOW(), 150, e,
             (SELECT o.owner_instance_id FROM wh_partition_ownership o
              WHERE @map AND o.partition_number = compute_partition(s.stream_id, 10000) % 10000)
      FROM generate_series(1, @events) e CROSS JOIN s CROSS JOIN unnest(@names) p(name)
      """;
    cmd.Parameters.AddWithValue(nameof(streams), streams);
    cmd.Parameters.AddWithValue("events", eventsPerStream);
    cmd.Parameters.AddWithValue("map", owners is not null);
    cmd.Parameters.AddWithValue("names", perspectives ?? [PERSPECTIVE_A, PERSPECTIVE_B]);
    await cmd.ExecuteNonQueryAsync();
  }
}
