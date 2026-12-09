// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// In map mode only a partition's owner may take its unowned work, so a peer's backlog must never hide the claimer's own
/// due rows from the claimer's acquisition (#2958, C7). The inbox acquisition reads each band through a window of its
/// oldest unowned rows, whoever owns their partitions, and tests ownership after reading: a peer that stops acquiring
/// (its working set at its byte budget, #1853) leaves a backlog of older unowned rows in its own partitions, and when that
/// backlog is wider than the window the claimer's newer row never enters it. Nothing else takes the row: map mode never
/// steals.
/// </summary>
/// <remarks>
/// Instances <c>A</c> and <c>B</c> sort in that order, so in the map [A, B] even partitions are A's and odd ones B's. B's
/// backlog is one row wider than the window a claim of <see cref="MAX_ROWS"/> rows and streams reads (eight times its rows
/// or streams, in every queue). The owner ruled (2026-12-08) that the fix covers all three queues.
/// </remarks>
/// <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/740_ARetryKeepsTheIdsItsFirstRunDerived.sql</code-under-test>
[Category("Shard5")]
public class MapModeStarvationSqlTests : EFCoreTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const int MAX_ROWS = 10;
  private const int WINDOW = MAX_ROWS * 8;
  private const int A_PARTITION = 2;
  private const int B_PARTITION = 1;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");

  [Test]
  public async Task APeerBacklogOlderThanTheWindow_DoesNotHideTheClaimersDueRowAsync() {
    await using var conn = await _openAsync();
    var epoch = await _mapModeAsync(conn);
    await _publishAsync(conn, epoch, [_a, _b]);
    await _inboxCommandsAsync(conn, B_PARTITION, WINDOW + 1, "INTERVAL '10 minutes'");
    var mine = (Guid)TrackedGuid.New();
    await _inboxCommandsAsync(conn, A_PARTITION, 1, "INTERVAL '1 minute'", mine);

    await _claimAsync(conn, _a);

    await Assert.That(await _holderAsync(conn, mine)).IsEqualTo(_a)
      .Because($"A owns partition {A_PARTITION} and its row is due; B's {WINDOW + 1} older unowned rows are in B's partitions, "
        + "and only B may take them, so they must not fill the window A's acquisition reads");
  }

  [Test]
  public async Task APeerBacklogInsideTheWindow_LeavesTheClaimersDueRowToItAsync() {
    await using var conn = await _openAsync();
    var epoch = await _mapModeAsync(conn);
    await _publishAsync(conn, epoch, [_a, _b]);
    await _inboxCommandsAsync(conn, B_PARTITION, WINDOW - 1, "INTERVAL '10 minutes'");
    var mine = (Guid)TrackedGuid.New();
    await _inboxCommandsAsync(conn, A_PARTITION, 1, "INTERVAL '1 minute'", mine);

    await _claimAsync(conn, _a);

    await Assert.That(await _holderAsync(conn, mine)).IsEqualTo(_a)
      .Because("with the peer's backlog narrower than the window, A's row is inside it and A takes it");
    await Assert.That(await _heldByAsync(conn, _a)).IsEqualTo(1L).Because("A takes nothing in B's partitions");
  }

  [Test]
  public async Task ARowOfNoRecordedOwner_IsStillTakenByThePartitionsOwnerAsync() {
    // An older writer stored no intake owner; every claimer reads such a row through the window as before, and only the
    // partition's owner takes it.
    await using var conn = await _openAsync();
    var epoch = await _mapModeAsync(conn);
    await _publishAsync(conn, epoch, [_a, _b]);
    var mine = (Guid)TrackedGuid.New();
    await _inboxCommandsAsync(conn, A_PARTITION, 1, "INTERVAL '1 minute'", intakeOwner: null, firstId: mine);

    await _claimAsync(conn, _b);
    await _claimAsync(conn, _a);

    await Assert.That(await _holderAsync(conn, mine)).IsEqualTo(_a);
  }

  [Test]
  public async Task Outbox_APeerBacklogOlderThanTheWindow_DoesNotHideTheClaimersDueRowAsync() {
    await using var conn = await _openAsync();
    var epoch = await _mapModeAsync(conn);
    await _publishAsync(conn, epoch, [_a, _b]);
    await _outboxRowsAsync(conn, B_PARTITION, WINDOW + 1, "INTERVAL '10 minutes'");
    var mine = (Guid)TrackedGuid.New();
    await _outboxRowsAsync(conn, A_PARTITION, 1, "INTERVAL '1 minute'", mine);

    await _claimAsync(conn, _a);

    await Assert.That(await _holderOfAsync(conn, "wh_outbox", "message_id", mine)).IsEqualTo(_a)
      .Because($"A's due outbox row must not sit behind B's {WINDOW + 1} older unowned rows in B's partitions");
  }

  [Test]
  public async Task Perspective_APeerBacklogAheadOfTheWindow_DoesNotHideTheClaimersEventAsync() {
    await using var conn = await _openAsync();
    var epoch = await _mapModeAsync(conn);
    await _publishAsync(conn, epoch, [_a, _b]);
    await _perspectiveEventsAsync(conn, B_PARTITION, WINDOW + 1, "00000000");
    var mine = (Guid)TrackedGuid.New();
    await _perspectiveEventsAsync(conn, A_PARTITION, 1, "ffffffff", mine);

    await _claimAsync(conn, _a);

    await Assert.That(await _holderOfAsync(conn, "wh_perspective_events", "event_work_id", mine)).IsEqualTo(_a)
      .Because($"A's event must not sit behind B's {WINDOW + 1} unowned events in B's partitions that the window reads first");
  }

  [Test]
  public async Task OutboxAndPerspective_ARowOfNoRecordedOwner_IsStillTakenByThePartitionsOwnerAsync() {
    // An older writer, a dead-letter recovery or a rewind queued the row with no intake owner; every claimer reads such a
    // row through the range of no recorded owner, and only the partition's owner takes it.
    await using var conn = await _openAsync();
    var epoch = await _mapModeAsync(conn);
    await _publishAsync(conn, epoch, [_a, _b]);
    var outbox = (Guid)TrackedGuid.New();
    var perspective = (Guid)TrackedGuid.New();
    await _outboxRowsAsync(conn, A_PARTITION, 1, "INTERVAL '1 minute'", outbox);
    await _perspectiveEventsAsync(conn, A_PARTITION, 1, "ffffffff", perspective);
    await _execAsync(conn, "UPDATE wh_outbox SET intake_owner = NULL WHERE message_id = @id", ("id", outbox));
    await _execAsync(conn, "UPDATE wh_perspective_events SET intake_owner = NULL WHERE event_work_id = @id", ("id", perspective));

    await _claimAsync(conn, _b);
    await _claimAsync(conn, _a);

    await Assert.That(await _holderOfAsync(conn, "wh_outbox", "message_id", outbox)).IsEqualTo(_a);
    await Assert.That(await _holderOfAsync(conn, "wh_perspective_events", "event_work_id", perspective)).IsEqualTo(_a);
  }

  [Test]
  public async Task OutboxAndPerspective_APeerBacklogInsideTheWindow_LeavesTheClaimersRowsToItAsync() {
    await using var conn = await _openAsync();
    var epoch = await _mapModeAsync(conn);
    await _publishAsync(conn, epoch, [_a, _b]);
    await _outboxRowsAsync(conn, B_PARTITION, WINDOW - 1, "INTERVAL '10 minutes'");
    await _perspectiveEventsAsync(conn, B_PARTITION, WINDOW - 1, "00000000");
    var outbox = (Guid)TrackedGuid.New();
    var perspective = (Guid)TrackedGuid.New();
    await _outboxRowsAsync(conn, A_PARTITION, 1, "INTERVAL '1 minute'", outbox);
    await _perspectiveEventsAsync(conn, A_PARTITION, 1, "ffffffff", perspective);

    await _claimAsync(conn, _a);

    await Assert.That(await _holderOfAsync(conn, "wh_outbox", "message_id", outbox)).IsEqualTo(_a);
    await Assert.That(await _holderOfAsync(conn, "wh_perspective_events", "event_work_id", perspective)).IsEqualTo(_a);
  }

  /// <summary>
  /// <paramref name="count"/> pending, unowned outbox rows, one stream each, in the partition, created <paramref name="age"/>
  /// ago (oldest first by a microsecond each), under the partition's owner as their intake owner as the store writes them
  /// (1143); the first one's id is <paramref name="firstId"/> when given.
  /// </summary>
  private static Task _outboxRowsAsync(NpgsqlConnection conn, int partition, int count, string age, Guid? firstId = null) =>
    _execAsync(conn, $$"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, intake_owner)
      SELECT CASE WHEN g = 1 AND @first::uuid IS NOT NULL THEN @first::uuid ELSE gen_random_uuid() END,
             'topic', 'TestEvent', '{}', '{}', 0, 0, NOW() - {{age}} + g * INTERVAL '1 microsecond', gen_random_uuid(), @partition,
             @owner
      FROM generate_series(1, @count) g
      """, ("partition", partition), ("count", count), ("first", (object?)firstId ?? DBNull.Value), ("owner", _ownerOf(partition)));

  /// <summary>
  /// <paramref name="count"/> pending, unowned perspective events of one priority, one stream each, in the partition, under
  /// the partition's owner as their intake owner as the store writes them (1143). The
  /// window orders by priority, then event id, so each event's id leads with <paramref name="idPrefix"/> (eight hex
  /// digits) and counts up; the first one's work id is <paramref name="firstId"/> when given.
  /// </summary>
  private static Task _perspectiveEventsAsync(NpgsqlConnection conn, int partition, int count, string idPrefix, Guid? firstId = null) =>
    _execAsync(conn, """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
        created_at, priority, intake_owner)
      SELECT CASE WHEN g = 1 AND @first::uuid IS NOT NULL THEN @first::uuid ELSE gen_random_uuid() END,
             gen_random_uuid(), 'TestPerspective', (@prefix || '-0000-7000-8000-' || lpad(g::text, 12, '0'))::uuid,
             @partition, 0, 0, NOW(), 150, @owner
      FROM generate_series(1, @count) g
      """, ("partition", partition), ("count", count), ("prefix", idPrefix), ("first", (object?)firstId ?? DBNull.Value),
      ("owner", _ownerOf(partition)));

  private static async Task<Guid?> _holderOfAsync(NpgsqlConnection conn, string table, string key, Guid id) =>
    await _scalarAsync<object>(conn, $"SELECT instance_id FROM {table} WHERE {key} = @id", ("id", id)) is Guid holder ? holder : null;

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>
  /// Registers A and B live and supporting ownership by map, elects A, publishes [A], turns the switch on, and builds the
  /// indexes a running service builds after the migrations: the intake windows read by owner only once their split indexes
  /// are valid (_wh_intake_indexes_ready); before that the claim keeps its earlier, bounded window
  /// (ClaimIntakeIndexSqlTests.BeforeTheIntakeIndexesAreBuilt_AClaimReadsItsWindowsAsBefore_BoundedAsync).
  /// </summary>
  private static async Task<long> _mapModeAsync(NpgsqlConnection conn) {
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table is "wh_inbox_state" or "wh_outbox" or "wh_perspective_events")) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _b);
    var epoch = Convert.ToInt64(await _scalarAsync<object>(conn,
      "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'",
      ("role", PartitionAssignerOptions.ROLE), ("a", _a)), CultureInfo.InvariantCulture);
    await _publishAsync(conn, epoch, [_a]);
    var answer = await _scalarAsync<string>(conn, "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)",
      ("role", PartitionAssignerOptions.ROLE), ("a", _a), ("epoch", epoch));
    if (answer != "opened") {
      throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
    }
    return epoch;
  }

  private static Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')",
      ("inst", instance), ("metadata", SUPPORTS_MAP));

  /// <summary>Publishes the map and completes every handover it started, as the protocol's flip writes it.</summary>
  private static async Task _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) {
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '90 seconds')";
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

  /// <summary>
  /// <paramref name="count"/> pending, unowned standard commands, one stream each, in the partition, received
  /// <paramref name="age"/> ago (oldest first by a microsecond each); the first one's message id is <paramref name="firstId"/>
  /// when given.
  /// </summary>
  private static Task _inboxCommandsAsync(NpgsqlConnection conn, int partition, int count, string age, Guid? firstId = null) =>
    _inboxCommandsAsync(conn, partition, count, age, _ownerOf(partition), firstId);

  /// <summary>
  /// As above, recording <paramref name="intakeOwner"/> as the row's intake owner (1141): in map mode the store writes the
  /// owner of the row's partition; NULL is a row an older writer stored.
  /// </summary>
  private static Task _inboxCommandsAsync(NpgsqlConnection conn, int partition, int count, string age, Guid? intakeOwner,
      Guid? firstId) =>
    _execAsync(conn, $$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT CASE WHEN g = 1 AND @first::uuid IS NOT NULL THEN @first::uuid ELSE gen_random_uuid() END,
               'TestHandler', 'TestCommand', '{}', '{}', NOW() - {{age}} + g * INTERVAL '1 microsecond', gen_random_uuid(),
               FALSE, 150
        FROM generate_series(1, @count) g
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id, lease_expiry,
         intake_owner)
      SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 0, 0, @partition, NULL, NULL, @owner::uuid
      FROM m
      """, ("partition", partition), ("count", count), ("first", (object?)firstId ?? DBNull.Value),
      ("owner", (object?)intakeOwner ?? DBNull.Value));

  /// <summary>The owner of a partition in the map [A, B]: even partitions A's, odd ones B's.</summary>
  private static Guid _ownerOf(int partition) => partition % 2 == 0 ? _a : _b;

  private static Task _claimAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, """
      SELECT count(*) FROM claim_work(
        p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => @rows, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => @rows,
        p_max_outbox_rows => @rows, p_max_perspective_streams => @rows)
      """, ("inst", instance), ("rows", MAX_ROWS));

  private static async Task<Guid?> _holderAsync(NpgsqlConnection conn, Guid messageId) =>
    await _scalarAsync<object>(conn, "SELECT instance_id FROM wh_inbox_state WHERE message_id = @id", ("id", messageId)) is Guid holder
      ? holder : null;

  private static Task<long> _heldByAsync(NpgsqlConnection conn, Guid instance) =>
    _scalarAsync<long>(conn, "SELECT count(*) FROM wh_inbox_state WHERE instance_id = @inst", ("inst", instance));

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
