// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The claim and the continuations take their outbox rows in ONE canonical sequence of lock steps, in
/// <c>(stream_id, created_at, message_id)</c> order, and a stream whose first row they do not obtain leaves none of its
/// rows locked (#2845, #3104, migration 1340). Competing claimers settle a stream first by a transaction-scoped advisory
/// token, oldest stream first, so a claimer that loses one moves on to the next.
/// </summary>
/// <remarks>
/// <para>
/// <c>SKIP LOCKED</c> does not promise never to wait. In PostgreSQL 17, when a row's updater commits between the lock's
/// visibility check and its conditional wait, <c>heap_lock_updated_tuple_rec</c> follows the update chain and waits on the
/// newer version's locker unconditionally. A statement that takes its rows in the one order can only wait on a row that
/// sorts after everything it holds, as any ordered waiting statement does, so the wait cannot close a cycle. The claim
/// took its heads in arrival order and then its run rows in plan order, two passes, so in that race it held a head while
/// it waited on an earlier row a completion held, and the completion, ordered, waited on the head: the deadlock seen once
/// in 600 rounds below.
/// </para>
/// <para>
/// The race is a few instructions wide and cannot be forced from SQL (it needs the server's
/// <c>heap_lock_updated_tuple</c> injection point), so these tests assert the order itself, from the plans the server
/// executed: auto_explain on the caller's session reports every nested statement's executed plan. Every lock step that
/// takes outbox rows is either fed by a sort on the one order, or locks one row by its key inside a loop whose driver is
/// sorted on the one order. On the code before 1340 the claim's heads were fed by a sort on arrival and its runs by no
/// sort at all, and each continuation's run by no sort.
/// </para>
/// </remarks>
public partial class OutboxStreamRunDeadlockSqlTests {
  private static readonly string[] _canonicalOrder = ["stream_id", "created_at", "message_id"];

  [Test]
  public async Task ClaimWork_TakesItsOutboxHeadsAndRunsInOneCanonicalSequence_InStreamOrderAsync() {
    // Three streams whose arrival order is the reverse of their stream order, three unowned rows each: every stream's
    // first row is a head, the two behind it its run. A pass that follows arrival reaches the last stream first.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(3);
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var rows = new List<Guid>();
    foreach (var stream in streams.Reverse()) {
      rows.AddRange(await _rowsAsync(setup, stream, 3, leasedTo: null, leasedCount: 0));
    }

    await using var claimer = await _openAsync();
    var steps = await _outboxLockStepsAsync(claimer, async () => {
      await using var cmd = claimer.CreateCommand();
      cmd.CommandText = @"
        SELECT count(*) FROM claim_work(
          p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300,
          p_max_outbox_rows => 60, p_outbox_run_length => 3)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteScalarAsync();
    });

    await Assert.That(await _countAsync(setup, rows, $"instance_id = '{instance}'")).IsEqualTo(9)
      .Because("the premise: the claim leased every head and the run behind it");
    await _assertOneCanonicalSequenceAsync(steps, "the claim");
  }

  [Test]
  public async Task ContinueOutboxStreamsInEmissionOrder_TakesItsRunsInOneCanonicalSequence_InStreamOrderAsync() {
    var (instance, streams, cursors, next) = await _streamsToContinueAsync();
    var positions = await _positionsAsync(cursors.Values);

    await using var drain = await _openAsync();
    var steps = await _outboxLockStepsAsync(drain, async () => {
      await using var cmd = drain.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM wh_continue_outbox_streams_in_emission_order(@inst, @streams, @after, 10)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue(nameof(streams), streams);
      cmd.Parameters.AddWithValue("after", streams.Select(s => positions[cursors[s]]).ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await _assertContinuedInOneSequenceAsync(instance, next, steps);
  }

  [Test]
  public async Task ContinueOutboxStreams_TakesItsRunsInOneCanonicalSequence_InStreamOrderAsync() {
    var (instance, streams, cursors, next) = await _streamsToContinueAsync();

    await using var drain = await _openAsync();
    var steps = await _outboxLockStepsAsync(drain, async () => {
      await using var cmd = drain.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM wh_continue_outbox_streams(@inst, @streams, @after, 10)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue(nameof(streams), streams);
      cmd.Parameters.AddWithValue("after", streams.Select(s => cursors[s]).ToArray());
      await cmd.ExecuteScalarAsync();
    });

    await _assertContinuedInOneSequenceAsync(instance, next, steps);
  }

  // --- competing claimers settle a stream by its token, and move on --------------------------------

  [Test]
  public async Task ClaimOrphanedOutbox_AStreamAnotherClaimHolds_IsReplacedByTheNextStreamWithinTheCallAsync() {
    // Two claimers that see no live peer read the same window. Stream A's rows arrive first, then stream B's. The first
    // claim, still open, holds A. The second, asking for one head, finds A taken (its token is the first claim's) and
    // takes B in its place within the same call, instead of coming back empty.
    var first = Guid.CreateVersion7();
    var second = Guid.CreateVersion7();
    var streams = _ascending(2);
    await using var setup = await _openAsync();
    var a = await _rowsAsync(setup, streams[0], 2, leasedTo: null, leasedCount: 0);
    var b = await _rowsAsync(setup, streams[1], 2, leasedTo: null, leasedCount: 0);

    await using var firstClaimer = await _openAsync();
    await using var firstClaim = await firstClaimer.BeginTransactionAsync();
    var firstTook = await _claimOneHeadAsync(firstClaimer, first, firstClaim);
    var firstTokens = await _advisoryLocksHeldByAsync(firstClaimer.ProcessID);

    await using var secondClaimer = await _openAsync();
    // A backstop only: neither claim waits on the other, so this never fires.
    await using (var timeout = secondClaimer.CreateCommand()) {
      timeout.CommandText = "SET lock_timeout = '10s'";
      await timeout.ExecuteNonQueryAsync();
    }
    var secondTook = await _claimOneHeadAsync(secondClaimer, second);
    await firstClaim.RollbackAsync();

    await Assert.That(firstTook.Order()).IsEquivalentTo(a.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the premise: the first claim took the oldest stream, its head and its run");
    await Assert.That(firstTokens).IsEqualTo(1)
      .Because("a claim holds one transaction-scoped token for each stream it took, and only for those");
    await Assert.That(secondTook.Order()).IsEquivalentTo(b.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a stream another claim holds is replaced by the next stream within the same call");
  }

  [Test]
  public async Task ClaimOrphanedOutbox_AHeadAnotherTransactionHolds_LeavesNoneOfItsStreamsRowsLockedAsync() {
    // A transaction that is not a claim (a completion, a failure release) holds stream A's first row. The claim wins A's
    // token, finds its head held, and skips the whole stream: none of A's later rows may be left locked by the claim,
    // where they would block every other session until the claim committed without ever being leased.
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    var rows = await _rowsAsync(setup, stream, 3, leasedTo: null, leasedCount: 0);

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockAsync(holder, hold, rows[0]);

    await using var claimer = await _openAsync();
    await using var claim = await claimer.BeginTransactionAsync();
    var took = await _claimOneHeadAsync(claimer, instance, claim);
    var lockedByTheClaim = await _lockedElsewhereAsync(rows.Skip(1));
    await claim.RollbackAsync();
    await hold.RollbackAsync();

    await Assert.That(took).IsEmpty().Because("the premise: the stream's head is held, so the claim takes nothing of it");
    await Assert.That(lockedByTheClaim).IsEmpty()
      .Because("a stream whose head the claim did not obtain must leave none of its later rows locked by the claim");
  }

  [Test]
  [Arguments("wh_continue_outbox_streams_in_emission_order")]
  [Arguments("wh_continue_outbox_streams")]
  public async Task ContinueOutboxStreams_AFirstRowAnotherTransactionHolds_LeavesNoneOfItsStreamsRowsLockedAsync(string function) {
    // The continuation's first row to take on a stream is held elsewhere: it skips the stream, and none of the stream's
    // later rows may be left locked by it.
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    await _ledgerAsync(setup, stream, instance);
    var ids = await _rowsAsync(setup, stream, 4, leasedTo: instance, leasedCount: 1);
    var positions = await _positionsAsync([ids[0]]);

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockAsync(holder, hold, ids[1]);

    await using var drain = await _openAsync();
    await using var continuing = await drain.BeginTransactionAsync();
    await using (var cmd = drain.CreateCommand()) {
      cmd.Transaction = continuing;
      cmd.CommandText = $"SELECT count(*) FROM {function}(@inst, @streams, @after, 10)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("streams", new[] { stream });
      if (function.EndsWith("_in_emission_order", StringComparison.Ordinal)) {
        cmd.Parameters.AddWithValue("after", new[] { positions[ids[0]] });
      } else {
        cmd.Parameters.AddWithValue("after", new[] { ids[0] });
      }
      await cmd.ExecuteScalarAsync();
    }
    var lockedByTheContinuation = await _lockedElsewhereAsync(ids.Skip(2));
    await continuing.RollbackAsync();
    await hold.RollbackAsync();

    await Assert.That(lockedByTheContinuation).IsEmpty()
      .Because("a stream whose first row the continuation did not obtain must leave none of its later rows locked");
  }

  [Test]
  public async Task ClaimOrphanedOutbox_InMapMode_TakesNoStreamTokensAsync() {
    // In map mode only a partition's owner claims its rows, so claimers' windows never overlap and a token would settle
    // nothing; the claim takes none, and holds no advisory lock for what it took.
    await using var setup = await _openAsync();
    await _soleOwnerAsync(setup);
    var stream = Guid.CreateVersion7();
    var rows = await _rowsAsync(setup, stream, 2, leasedTo: null, leasedCount: 0);

    await using var claimer = await _openAsync();
    await using var claim = await claimer.BeginTransactionAsync();
    var took = await _claimOneHeadAsync(claimer, _mapOwner, claim);
    var tokens = await _advisoryLocksHeldByAsync(claimer.ProcessID);
    await claim.RollbackAsync();

    await Assert.That(took.Order()).IsEquivalentTo(rows.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the premise: the partitions' owner took the stream");
    await Assert.That(tokens).IsEqualTo(0).Because("a claim in map mode takes no stream token");
  }

  private static async Task<List<Guid>> _claimOneHeadAsync(NpgsqlConnection conn, Guid instance, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = @"SELECT message_id FROM claim_orphaned_outbox(
      @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 10, 3, 1)";
    cmd.Parameters.AddWithValue("inst", instance);
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  private static async Task _lockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT message_id FROM wh_outbox WHERE message_id = @id FOR UPDATE";
    cmd.Parameters.AddWithValue("id", messageId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The rows another session holds locked: each is tried with NOWAIT, which fails at once on a held row.</summary>
  private async Task<List<Guid>> _lockedElsewhereAsync(IEnumerable<Guid> ids) {
    var held = new List<Guid>();
    await using var probe = await _openAsync();
    foreach (var id in ids) {
      await using var tx = await probe.BeginTransactionAsync();
      await using var cmd = probe.CreateCommand();
      cmd.Transaction = tx;
      cmd.CommandText = "SELECT message_id FROM wh_outbox WHERE message_id = @id FOR UPDATE NOWAIT";
      cmd.Parameters.AddWithValue(nameof(id), id);
      try {
        await cmd.ExecuteNonQueryAsync();
      } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) {
        held.Add(id);
      }
      await tx.RollbackAsync();
    }
    return held;
  }

  private async Task<long> _advisoryLocksHeldByAsync(int pid) {
    await using var conn = await _openAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND pid = @pid AND granted";
    cmd.Parameters.AddWithValue(nameof(pid), pid);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static readonly Guid _mapOwner = new("00000000-0000-0000-0000-0000000000a1");
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";

  /// <summary>Map mode with <see cref="_mapOwner"/> as the map's one member: it owns all 10,000 partitions.</summary>
  private static async Task _soleOwnerAsync(NpgsqlConnection conn) {
    await using (var beat = conn.CreateCommand()) {
      beat.CommandText = $"SELECT record_heartbeat('{_mapOwner}', 'test', 'test-host', 1, '{SUPPORTS_MAP}'::jsonb, NULL, NULL, NULL, 'pooled')";
      await beat.ExecuteNonQueryAsync();
    }
    long epoch;
    await using (var vote = conn.CreateCommand()) {
      vote.CommandText = "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'";
      vote.Parameters.AddWithValue("role", Whizbang.Core.Workers.PartitionAssignerOptions.ROLE);
      vote.Parameters.AddWithValue("a", _mapOwner);
      epoch = Convert.ToInt64(await vote.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
    await using (var publish = conn.CreateCommand()) {
      publish.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, ARRAY[@a]::uuid[], INTERVAL '1 hour')";
      publish.Parameters.AddWithValue("role", Whizbang.Core.Workers.PartitionAssignerOptions.ROLE);
      publish.Parameters.AddWithValue("a", _mapOwner);
      publish.Parameters.AddWithValue("epoch", epoch);
      await publish.ExecuteNonQueryAsync();
    }
    await using (var open = conn.CreateCommand()) {
      open.CommandText = "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)";
      open.Parameters.AddWithValue("role", Whizbang.Core.Workers.PartitionAssignerOptions.ROLE);
      open.Parameters.AddWithValue("a", _mapOwner);
      open.Parameters.AddWithValue("epoch", epoch);
      var answer = (string?)await open.ExecuteScalarAsync();
      if (answer != "opened") {
        throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
      }
    }
    await using var analyze = conn.CreateCommand();
    analyze.CommandText = "ANALYZE wh_partition_ownership";
    await analyze.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Three streams this instance owns under a live stream lease, written in the reverse of their stream order, each with a
  /// published row the instance still holds (the cursor) and three unowned rows behind it (the run to continue).
  /// </summary>
  private async Task<(Guid Instance, Guid[] Streams, Dictionary<Guid, Guid> Cursors, List<Guid> Next)> _streamsToContinueAsync() {
    var instance = Guid.CreateVersion7();
    var streams = _ascending(3);
    await using var setup = await _openAsync();
    await _registerAsync(setup, instance);
    var cursors = new Dictionary<Guid, Guid>();
    var next = new List<Guid>();
    foreach (var stream in streams.Reverse()) {
      await _ledgerAsync(setup, stream, instance);
      var ids = await _rowsAsync(setup, stream, 4, leasedTo: instance, leasedCount: 1);
      cursors[stream] = ids[0];
      next.AddRange(ids.Skip(1));
    }
    return (instance, streams, cursors, next);
  }

  private async Task _assertContinuedInOneSequenceAsync(Guid instance, List<Guid> next, List<OutboxLockStep> steps) {
    await using var setup = await _openAsync();
    await Assert.That(await _countAsync(setup, next, $"instance_id = '{instance}'")).IsEqualTo(9)
      .Because("the premise: every stream's run was continued");
    await _assertOneCanonicalSequenceAsync(steps, "the continuation");
  }

  /// <summary>
  /// Every lock step takes its outbox rows in the one order: fed by a sort on it, or one row by its key inside a loop whose
  /// driver is sorted on it, so the statement's locks, taken step after step, run in the one order.
  /// </summary>
  private static async Task _assertOneCanonicalSequenceAsync(List<OutboxLockStep> steps, string who) {
    await Assert.That(steps).IsNotEmpty().Because($"the premise: {who} locked outbox rows");
    foreach (var step in steps) {
      var sorted = _isCanonical(step.SortColumns);
      var keyedInsideACanonicalLoop = step.SortColumns.Length == 0 && step.SingleKey && _isCanonical(step.DriverColumns);
      await Assert.That(sorted || keyedInsideACanonicalLoop)
        .IsTrue().Because($"every lock step of {who} takes its rows in (stream_id, created_at, message_id) order; it ran {_describe(steps)}");
      await Assert.That(step.DriverColumns.Length == 0 || _isCanonical(step.DriverColumns))
        .IsTrue().Because($"a loop of lock steps in {who} is driven in (stream_id, created_at, message_id) order; it ran {_describe(steps)}");
    }
  }

  private static bool _isCanonical(string[] columns) =>
    columns.Length == _canonicalOrder.Length
    && columns.Zip(_canonicalOrder).All(p => p.First.EndsWith(p.Second, StringComparison.Ordinal));

  private async Task<Dictionary<Guid, long>> _positionsAsync(IEnumerable<Guid> ids) {
    await using var conn = await _openAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id, emission_position FROM wh_outbox WHERE message_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    var positions = new Dictionary<Guid, long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      positions[reader.GetGuid(0)] = reader.GetInt64(1);
    }
    return positions;
  }

  /// <summary>One executed lock step over outbox rows: the columns its input was sorted on (empty when unsorted), the
  /// node that fed it, whether it locked one row by its key, and the sort of the loop driving it (empty outside a loop).</summary>
  private sealed record OutboxLockStep(string[] SortColumns, string Input, bool SingleKey, string[] DriverColumns, string Statement);

  private static string _describe(List<OutboxLockStep> steps) =>
    steps.Count == 0
      ? "no outbox lock"
      : string.Join("; ", steps.Select(p =>
        $"[{p.Input} on ({string.Join(", ", p.SortColumns)}){(p.SingleKey ? " by key" : "")}, driven by ({string.Join(", ", p.DriverColumns)}) in: {p.Statement}]"));

  /// <summary>
  /// Runs <paramref name="call"/> on <paramref name="conn"/> with auto_explain reporting the executed plan of every
  /// statement, nested ones included, and returns every executed <c>LockRows</c> that takes <c>wh_outbox</c> rows.
  /// </summary>
  private static async Task<List<OutboxLockStep>> _outboxLockStepsAsync(NpgsqlConnection conn, Func<Task> call) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) {
      lock (notices) {
        notices.Add(e.Notice.MessageText);
      }
    }
    await using (var setup = conn.CreateCommand()) {
      setup.CommandText = """
        LOAD 'auto_explain';
        SET auto_explain.log_min_duration = 0;
        SET auto_explain.log_analyze = on;
        SET auto_explain.log_timing = off;
        SET auto_explain.log_nested_statements = on;
        SET auto_explain.log_format = 'json';
        SET auto_explain.log_level = 'notice';
        """;
      await setup.ExecuteNonQueryAsync();
    }
    conn.Notice += Collect;
    try {
      await call();
    } finally {
      conn.Notice -= Collect;
      await using var off = conn.CreateCommand();
      off.CommandText = "SET auto_explain.log_min_duration = -1";
      await off.ExecuteNonQueryAsync();
    }

    var steps = new List<OutboxLockStep>();
    foreach (var notice in notices.Where(n => n.Contains("\"Plan\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      var text = document.RootElement.TryGetProperty("Query Text", out var q) ? q.GetString() ?? "" : "";
      var statement = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
      var plan = document.RootElement.GetProperty("Plan");
      var ctes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
      _collectCtes(plan, ctes);
      _collectLockSteps(plan, [], steps, statement.Length > 120 ? statement[..120] : statement, ctes);
    }
    return steps;
  }

  private static void _collectLockSteps(
      JsonElement node, string[] driver, List<OutboxLockStep> steps, string statement, Dictionary<string, JsonElement> ctes) {
    var type = node.GetProperty("Node Type").GetString();
    if (type == "LockRows"
        && node.TryGetProperty("Actual Loops", out var loops) && loops.GetDouble() > 0
        && _scans(node, "wh_outbox")) {
      var input = node.GetProperty("Plans")[0];
      var condition = input.TryGetProperty("Index Cond", out var c) ? c.GetString() ?? "" : "";
      var singleKey = condition.Contains("message_id =", StringComparison.Ordinal)
        && !condition.Contains("ANY", StringComparison.Ordinal);
      steps.Add(new OutboxLockStep(_sortColumns(input), input.GetProperty("Node Type").GetString() ?? "", singleKey, driver, statement));
    }
    if (!node.TryGetProperty("Plans", out var children)) {
      return;
    }
    var plans = children.EnumerateArray().ToList();
    if (type == "Nested Loop" && plans.Count == 2) {
      // The inner side runs once per row of the outer side, in the outer side's order.
      _collectLockSteps(plans[0], driver, steps, statement, ctes);
      var outerSort = _firstSort(plans[0], ctes);
      _collectLockSteps(plans[1], outerSort.Length > 0 ? outerSort : driver, steps, statement, ctes);
      return;
    }
    foreach (var child in plans) {
      _collectLockSteps(child, driver, steps, statement, ctes);
    }
  }

  private static string[] _sortColumns(JsonElement node) =>
    node.TryGetProperty("Sort Key", out var keys)
      ? [.. keys.EnumerateArray().Select(k => {
        var key = (k.GetString() ?? "").Split(' ')[0];
        return key[(key.LastIndexOf('.') + 1)..];
      })]
      : [];

  /// <summary>The order the rows of <paramref name="node"/> come out in: its first sort, or, for a scan of a materialized
  /// CTE (whose order the planner carries to its readers and then sorts no more), that CTE's sort.</summary>
  private static string[] _firstSort(JsonElement node, Dictionary<string, JsonElement> ctes) {
    if (node.GetProperty("Node Type").GetString() == "CTE Scan"
        && node.TryGetProperty("CTE Name", out var cte) && ctes.TryGetValue(cte.GetString() ?? "", out var definition)) {
      return _firstSort(definition, ctes);
    }
    var columns = _sortColumns(node);
    if (columns.Length > 0 || !node.TryGetProperty("Plans", out var children)) {
      return columns;
    }
    foreach (var child in children.EnumerateArray()) {
      var found = _firstSort(child, ctes);
      if (found.Length > 0) {
        return found;
      }
    }
    return [];
  }

  private static void _collectCtes(JsonElement node, Dictionary<string, JsonElement> ctes) {
    if (node.TryGetProperty("Subplan Name", out var name) && (name.GetString() ?? "").StartsWith("CTE ", StringComparison.Ordinal)) {
      ctes[name.GetString()![4..]] = node;
    }
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _collectCtes(child, ctes);
      }
    }
  }

  private static bool _scans(JsonElement node, string relation) {
    if (node.TryGetProperty("Relation Name", out var name) && name.GetString() == relation) {
      return true;
    }
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        if (_scans(child, relation)) {
          return true;
        }
      }
    }
    return false;
  }
}
