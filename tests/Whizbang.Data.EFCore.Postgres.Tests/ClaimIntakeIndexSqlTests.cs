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
    var (_, windowPlan) = plans.Single(p => !p.Text.Contains("claim_orphaned_inbox(", StringComparison.Ordinal)
      && p.Text.Contains("claimable AS MATERIALIZED", StringComparison.Ordinal));
    foreach (var index in _intakeIndexes) {
      await Assert.That(windowPlan).Contains(index).Because($"a lane reads its own owner range and the no-owner range: {index}");
    }
    var (_, idlePlan) = plans.Single(p => p.Text.Contains("MIN(i.received_at)", StringComparison.Ordinal));
    await Assert.That(idlePlan).Contains("idx_inbox_state_owner_intake_idle")
      .Because("the idle band's admission reads the head of the claimer's own range");
    await Assert.That(idlePlan).Contains("idx_inbox_state_no_intake_idle")
      .Because("and the head of the no-owner range");
  }

  /// <summary>
  /// The outbox and perspective intake windows (#2958, C7, 1143) read the claimer's own range through the owner-led index
  /// (idx_outbox_owner_intake, idx_perspective_event_owner_intake) and the range of no recorded owner through its
  /// arrival-led twin (idx_outbox_no_intake, idx_perspective_event_no_intake), each once per claim and never once per row
  /// of an outer read: a window run as a parameterized inner scan repeats its walk for every
  /// outer row (a deployed database counted about 22 scans of the outbox arrival index per claim). Forced to nested loops
  /// (<paramref name="nestedLoopsOnly"/>), the bound still holds, because no window lane takes an outer row.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  [Timeout(300000)]
  public async Task OutboxAndPerspectiveWindows_ReadEachOwnerRangeOnce_AndNoPeerRowAsync(bool nestedLoopsOnly, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _mapModeAsync(conn);
    await _outboxAndPerspectiveAsync(conn, partition: 1, intakeOwner: _b, PEER_ROWS, cancellationToken);
    await _outboxAndPerspectiveAsync(conn, partition: 2, intakeOwner: _a, OWN_ROWS, cancellationToken);
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table is "wh_outbox" or "wh_perspective_events")) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300, cancellationToken: cancellationToken);
    }
    await _execAsync(conn, "VACUUM (ANALYZE) wh_outbox, wh_perspective_events", cancellationToken);
    if (nestedLoopsOnly) {
      await _execAsync(conn, "SET enable_hashjoin = off; SET enable_mergejoin = off; SET enable_seqscan = off", cancellationToken);
    }
    var before = await _countersAsync(conn, cancellationToken);

    var plans = await _claimPlansAsync(conn, _a, maxOutboxRows: CLAIM, maxPerspectiveStreams: CLAIM, analyze: true, cancellationToken);

    var after = await _countersAsync(conn, cancellationToken);
    await Assert.That(await _heldByAsync(conn, "wh_outbox", _a)).IsEqualTo((long)CLAIM)
      .Because("precondition: A acquired a claim's worth of its own outbox rows beside B's older backlog");
    await Assert.That(await _heldByAsync(conn, "wh_perspective_events", _a)).IsEqualTo((long)CLAIM)
      .Because("precondition: A acquired a claim's worth of its own perspective events beside B's backlog ahead of them");
    foreach (var (table, budget) in new[] { ("wh_outbox", OUTBOX_READ_BUDGET), ("wh_perspective_events", PERSPECTIVE_READ_BUDGET) }) {
      var read = after[table + ":rows"] - before[table + ":rows"];
      await Assert.That(read).IsLessThanOrEqualTo(budget)
        .Because($"A's claim visited {read} rows and index entries of {table} beside B's {PEER_ROWS} rows in B's partitions");
    }
    foreach (var index in _ownerLedWindowIndexes) {
      var scans = after.GetValueOrDefault(index + ":scans") - before.GetValueOrDefault(index + ":scans");
      await Assert.That(scans).IsLessThanOrEqualTo(2L)
        .Because($"{index} is read for its range once per claim, never once per outer row ({scans} scans)");
      var loops = _loopsOver(plans, index);
      await Assert.That(loops).IsNotEmpty().Because($"the claim's window reads {index}");
      await Assert.That(loops.All(l => l == 1)).IsTrue()
        .Because($"no window lane over {index} is an inner scan repeated per outer row (loops: {string.Join(", ", loops)})");
    }
  }

  /// <summary>
  /// The range of no recorded owner is read in order too (#2958, C7): legacy mode records no intake owner, nor does an older
  /// writer, a dead-letter recovery or a rewind, so there that range is all the work there is. A claim over a large backlog
  /// of such rows reads its windows' bounds and its idle probe's head, in every queue, not the backlog: an index whose leading
  /// key is the intake owner gives no order under <c>intake_owner IS NULL</c> (only an equality fixes a leading key), and a
  /// window read through it sorts every such row on every claim.
  /// </summary>
  [Test]
  [Timeout(300000)]
  public async Task ABacklogOfNoRecordedOwner_IsReadToItsWindowsBoundsAndNoFurtherAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _execAsync(conn, $"SELECT record_heartbeat('{_a}', 'test', 'test-host', 1, '{SUPPORTS_MAP}'::jsonb, NULL, NULL, NULL, 'pooled')", cancellationToken);
    foreach (var (priority, _) in _bands) {
      await _eventsAsync(conn, partition: 1, intakeOwner: null, priority, UNOWNED_ROWS_PER_BAND, cancellationToken);
    }
    await _outboxAndPerspectiveAsync(conn, partition: 1, intakeOwner: null, PEER_ROWS, cancellationToken);
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table is "wh_inbox_state" or "wh_outbox" or "wh_perspective_events")) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300, cancellationToken: cancellationToken);
    }
    await _execAsync(conn, "VACUUM (ANALYZE) wh_inbox, wh_inbox_state, wh_outbox, wh_perspective_events", cancellationToken);
    var before = await _countersAsync(conn, cancellationToken);

    _ = await _claimPlansAsync(conn, _a, maxOutboxRows: CLAIM, maxPerspectiveStreams: CLAIM, analyze: false, cancellationToken);

    var after = await _countersAsync(conn, cancellationToken);
    await Assert.That(await _heldByAsync(conn, "wh_outbox", _a)).IsEqualTo((long)CLAIM)
      .Because("precondition: the claim took a claim's worth of outbox rows");
    await Assert.That(await _heldByAsync(conn, "wh_perspective_events", _a)).IsEqualTo((long)CLAIM)
      .Because("precondition: the claim took a claim's worth of perspective events");
    await Assert.That(await _heldByAsync(conn, "wh_inbox_state", _a)).IsGreaterThan(0L)
      .Because("precondition: the claim took inbox events");
    using (Assert.Multiple()) {
      foreach (var (table, budget) in new[] {
          ("wh_inbox_state", INBOX_UNOWNED_READ_BUDGET), ("wh_outbox", OUTBOX_READ_BUDGET), ("wh_perspective_events", PERSPECTIVE_READ_BUDGET) }) {
        var read = after[table + ":rows"] - before[table + ":rows"];
        await Assert.That(read).IsLessThanOrEqualTo(budget)
          .Because($"the claim visited {read} rows and index entries of {table} over a backlog of rows of no recorded owner");
      }
    }
  }

  /// <summary>
  /// Right after a deploy the split intake indexes are not yet built (they are built concurrently after the migrations), and
  /// the claim must not pay for that: until they are valid it reads its intake windows and its idle probe as before C7,
  /// through the arrival indexes they replace (_wh_intake_indexes_ready). The owner range has no index to stop at before
  /// then, and reading it walked every other owner's backlog on every claim. Bounded is all this state promises: a peer's
  /// older backlog may fill the window, as it did before C7, until the build finishes.
  /// </summary>
  [Test]
  [Timeout(300000)]
  public async Task BeforeTheIntakeIndexesAreBuilt_AClaimReadsItsWindowsAsBefore_BoundedAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _mapModeAsync(conn);
    foreach (var (priority, _) in _bands) {
      await _eventsAsync(conn, partition: 1, intakeOwner: _b, priority, UNOWNED_ROWS_PER_BAND, cancellationToken);
      await _eventsAsync(conn, partition: 2, intakeOwner: _a, priority, 2, cancellationToken);
    }
    await _outboxAndPerspectiveAsync(conn, partition: 1, intakeOwner: _b, PEER_ROWS, cancellationToken);
    await _outboxAndPerspectiveAsync(conn, partition: 2, intakeOwner: _a, OWN_ROWS, cancellationToken);
    await _execAsync(conn, "VACUUM (ANALYZE) wh_inbox, wh_inbox_state, wh_outbox, wh_perspective_events", cancellationToken);
    var before = await _countersAsync(conn, cancellationToken);

    _ = await _claimPlansAsync(conn, _a, maxOutboxRows: CLAIM, maxPerspectiveStreams: CLAIM, analyze: false, cancellationToken);

    var after = await _countersAsync(conn, cancellationToken);
    using (Assert.Multiple()) {
      foreach (var (table, budget) in new[] {
          ("wh_inbox_state", INBOX_UNOWNED_READ_BUDGET), ("wh_outbox", OUTBOX_READ_BUDGET), ("wh_perspective_events", PERSPECTIVE_READ_BUDGET) }) {
        var read = after[table + ":rows"] - before[table + ":rows"];
        await Assert.That(read).IsLessThanOrEqualTo(budget)
          .Because($"A's claim visited {read} rows and index entries of {table} with only the migrations' indexes, beside "
            + "B's backlog in B's partitions");
      }
    }
  }

  // --- helpers -----------------------------------------------------------------------------------------

  private const int PEER_ROWS = 20000;
  private const int OWN_ROWS = 20;
  private const int CLAIM = 10;
  /// <summary>Rows and index entries A's claim may visit per table: its own ranges, its heads' probes, its leases.</summary>
  private const long OUTBOX_READ_BUDGET = 250;
  private const long PERSPECTIVE_READ_BUDGET = 500;
  private const int UNOWNED_ROWS_PER_BAND = 5000;
  /// <summary>
  /// Inbox rows and index entries a claim of 25 streams may visit: two ranges of each of three arrival windows of 200, each
  /// window row's probes, the idle probe's heads and its leases (about 1,500), well below one band's backlog of
  /// <see cref="UNOWNED_ROWS_PER_BAND"/>; a window that sorts its range reads all 15,000 and their probes (about 51,000).
  /// </summary>
  private const long INBOX_UNOWNED_READ_BUDGET = 2000;
  private static readonly string[] _ownerLedWindowIndexes = [
    "idx_outbox_owner_intake", "idx_outbox_no_intake", "idx_perspective_event_owner_intake", "idx_perspective_event_no_intake"];

  /// <summary>
  /// <paramref name="count"/> pending, unowned outbox rows and as many perspective events in the partition, one stream each,
  /// under <paramref name="intakeOwner"/>. B's (partition 1) are older and sort first by event id, so without the owner
  /// ranges they fill every window ahead of A's.
  /// </summary>
  private static async Task _outboxAndPerspectiveAsync(NpgsqlConnection conn, int partition, Guid? intakeOwner, int count,
      CancellationToken cancellationToken) {
    var age = partition == 1 ? "INTERVAL '1 hour'" : "INTERVAL '1 minute'";
    var prefix = partition == 1 ? "00000000" : "ffffffff";
    await _execAsync(conn, $$"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, intake_owner)
      SELECT gen_random_uuid(), 'topic', 'TestEvent', '{}', '{}', 0, 0, NOW() - {{age}} + g * INTERVAL '1 millisecond',
             gen_random_uuid(), {{partition}}, {{_uuidOrNull(intakeOwner)}}
      FROM generate_series(1, {{count}}) g;
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
        created_at, priority, intake_owner)
      SELECT gen_random_uuid(), gen_random_uuid(), 'TestPerspective', ('{{prefix}}-0000-7000-8000-' || lpad(g::text, 12, '0'))::uuid,
             {{partition}}, 0, 0, NOW(), 150, {{_uuidOrNull(intakeOwner)}}
      FROM generate_series(1, {{count}}) g;
      """, cancellationToken);
  }

  private static string _uuidOrNull(Guid? id) => id is { } value ? $"'{value}'::uuid" : "NULL::uuid";

  /// <summary>Each plan node's loop count over <paramref name="index"/>, from analyzed plans.</summary>
  private static List<long> _loopsOver(List<(string Text, string Plan)> plans, string index) {
    var loops = new List<long>();
    foreach (var (_, plan) in plans) {
      using var document = JsonDocument.Parse(plan);
      _collectLoops(document.RootElement.GetProperty("Plan"), index, loops);
    }
    return loops;
  }

  private static void _collectLoops(JsonElement node, string index, List<long> loops) {
    if (node.TryGetProperty("Index Name", out var name) && name.GetString() == index) {
      loops.Add(node.GetProperty("Actual Loops").GetInt64());
    }
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _collectLoops(child, index, loops);
      }
    }
  }

  /// <summary>
  /// Per table, rows read sequentially plus index entries read (<c>table:rows</c>), and per index its scans
  /// (<c>index:scans</c>), with this session's counters flushed.
  /// </summary>
  private async Task<Dictionary<string, long>> _countersAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await _execAsync(conn, "SELECT pg_stat_force_next_flush()", cancellationToken);
    await using var observer = await _openAsync(cancellationToken);
    await using var cmd = observer.CreateCommand();
    cmd.CommandText = """
      SELECT t.relname || ':rows', coalesce(t.seq_tup_read, 0)
             + coalesce((SELECT sum(i.idx_tup_read) FROM pg_stat_user_indexes i WHERE i.relid = t.relid), 0)::bigint
      FROM pg_stat_user_tables t WHERE t.relname IN ('wh_inbox_state', 'wh_outbox', 'wh_perspective_events')
      UNION ALL
      SELECT i.indexrelname || ':scans', i.idx_scan FROM pg_stat_user_indexes i
      WHERE i.relname IN ('wh_inbox_state', 'wh_outbox', 'wh_perspective_events')
      """;
    var counters = new Dictionary<string, long>(StringComparer.Ordinal);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      counters[reader.GetString(0)] = reader.GetInt64(1);
    }
    return counters;
  }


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
  private static Task _eventsAsync(NpgsqlConnection conn, int partition, Guid? intakeOwner, int priority, int count,
      CancellationToken cancellationToken) =>
    _execAsync(conn, $$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestEvent', '{}', '{}', NOW() - INTERVAL '1 hour' + g * INTERVAL '1 millisecond',
               gen_random_uuid(), TRUE, {{priority}}
        FROM generate_series(1, {{count}}) g
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        intake_owner, chain_emitted_at)
      SELECT m.message_id, m.stream_id, m.received_at, {{priority}}, TRUE, 0, 0, {{partition}}, {{_uuidOrNull(intakeOwner)}}, NOW() FROM m
      """, cancellationToken);

  /// <summary>One claim by <paramref name="instance"/> (the idle band admitted), with each statement's text and its plan.</summary>
  private static Task<List<(string Text, string Plan)>> _claimPlansAsync(NpgsqlConnection conn, Guid instance,
      CancellationToken cancellationToken) =>
    _claimPlansAsync(conn, instance, maxOutboxRows: null, maxPerspectiveStreams: null, analyze: false, cancellationToken);

  /// <summary>One claim by <paramref name="instance"/> (the idle band admitted), with each statement's text and its plan.</summary>
  private static async Task<List<(string Text, string Plan)>> _claimPlansAsync(NpgsqlConnection conn, Guid instance,
      int? maxOutboxRows, int? maxPerspectiveStreams, bool analyze, CancellationToken cancellationToken) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _execAsync(conn, $"""
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = {(analyze ? "on" : "off")};
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """, cancellationToken);
    conn.Notice += Collect;
    try {
      await _execAsync(conn, $"""
        SELECT count(*) FROM claim_work(
          p_instance_id => '{instance}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 25, p_idle_settled => TRUE,
          p_max_outbox_rows => {maxOutboxRows?.ToString(CultureInfo.InvariantCulture) ?? "NULL"},
          p_max_perspective_streams => {maxPerspectiveStreams?.ToString(CultureInfo.InvariantCulture) ?? "NULL"})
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

  private static Task<long> _heldByAsync(NpgsqlConnection conn, Guid instance) => _heldByAsync(conn, "wh_inbox_state", instance);

  private static async Task<long> _heldByAsync(NpgsqlConnection conn, string table, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM {table} WHERE instance_id = '{instance}'";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }
}
