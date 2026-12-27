// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What an inbox claim leases of a stream is a prefix of it: the stream's pending commands, and its pending events, each
/// from the first one the claimer does not already have in flight, ending at the first one it cannot take (#3325,
/// migration 1711).
/// </summary>
/// <remarks>
/// <para>
/// The claim leased each row it picked, whatever stood before it in its stream, so a stream's later row was leased while
/// its earlier row was in another session's hands, leased by another instance, or waiting for its retry. An event not yet
/// stored was then held back by the store pass; nothing held a command back, or an event already stored, and two
/// instances could handle one stream out of order. The rule is the outbox claim's (<see cref="OutboxStreamPrefixClaimSqlTests"/>).
/// </para>
/// <para>
/// Commands and events are ordered apart: a command never waits for an event of its stream (#721), nor an event for a
/// command (#1607). Rows with no stream, or on the empty stream id, are independent messages.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1711_AnInboxClaimLeasesAStreamOnlyFromItsFirstRow.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class InboxStreamPrefixClaimSqlTests : EFCoreTestBase {
  private const int FAILED = 32768;
  private const string LIVE = "NOW() + INTERVAL '5 minutes'";
  private const string LAPSED = "NOW() - INTERVAL '1 minute'";

  /// <summary>
  /// #3325, the case the issue left open: two instances, one stream's commands. The first claim, in flight, has taken the
  /// first command and not committed; the second instance's claim must hand its drain nothing of the stream.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task TwoInstances_WhileOneHoldsAStreamsFirstRow_TheOtherIsGivenNothingBehindItAsync(bool isEvent) {
    var first = _id();
    var second = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, first);
    await _registerAsync(conn, second);
    // An event is stored already: the store pass holds back only what it has not stored.
    var rows = await _streamAsync(conn, 3, isEvent, stored: isEvent);

    await using var a = await _openAsync();
    await using var inFlight = await a.BeginTransactionAsync();
    var takenByFirst = await _claimAsync(a, first, maxRows: 1, tx: inFlight);
    var takenBySecond = await _claimAsync(conn, second, maxRows: 100);
    var dispatchedBySecond = await _fetchAsync(conn, second, rows);
    await inFlight.CommitAsync();

    await Assert.That(takenByFirst).IsEquivalentTo(rows.Take(1)).Because("precondition: the first instance holds the stream's first row");
    await Assert.That(takenBySecond).IsEmpty()
      .Because("the rows behind a row another instance is taking must wait for it, or two instances handle one stream out of order");
    await Assert.That(dispatchedBySecond).IsEmpty();
    await Assert.That(await _countAsync(conn, rows.Skip(1), "instance_id IS NULL AND attempts = 0")).IsEqualTo(2)
      .Because("the rows left alone are neither leased nor charged");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Claim_AStreamWhoseFirstRowAnotherInstanceStillLeases_IsNotClaimedPastItAsync(bool isEvent) {
    // The lease is live and its holder is not (its heartbeat is stale), so the stream has no live owner and the rows behind
    // it are claimable. The holder may still handle the first row.
    var stale = _id();
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _registerAsync(conn, stale, "NOW() - INTERVAL '1 hour'");
    var rows = await _streamAsync(conn, 3, isEvent, stored: isEvent);
    await _leaseAsync(conn, rows[0], stale, LIVE);

    var taken = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(taken).IsEmpty().Because("the stream's first row is still leased elsewhere, so none behind it may be leased here");
    await Assert.That(await _countAsync(conn, rows.Skip(1), "instance_id IS NULL AND attempts = 0")).IsEqualTo(2);
  }

  [Test]
  public async Task Claim_AnotherInstancesLeaseBehindAFreeRow_HoldsBackOnlyWhatFollowsItAsync() {
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _streamAsync(conn, 3, isEvent: false);
    await _leaseAsync(conn, rows[1], _id(), LIVE);

    var taken = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(taken).IsEquivalentTo(rows.Take(1)).Because("the rows before the one leased elsewhere are the stream's prefix, and move");
  }

  [Test]
  public async Task Claim_RowsTheInstanceAlreadyHasInFlight_AreNoGap_AndTheStreamGoesOnBehindThemAsync() {
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _streamAsync(conn, 4, isEvent: false);
    await _leaseAsync(conn, rows[0], instance, LIVE);
    await _leaseAsync(conn, rows[1], instance, LIVE);

    var taken = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(taken).IsEquivalentTo(rows.Skip(2), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("what the instance holds is in its hands already, in order; the claim leases what follows it");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Claim_ARetryOnItsWay_HoldsTheRowsAfterItAsync(bool isEvent) {
    // The first row failed and waits out its backoff (process_inbox_failures): the rows behind it wait for the retry.
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _streamAsync(conn, 3, isEvent, stored: isEvent);
    await _execAsync(conn, $"UPDATE wh_inbox_state SET status = status | {FAILED}, scheduled_for = NOW() + INTERVAL '1 minute' WHERE message_id = '{rows[0]}'");

    var whileItWaits = await _claimAsync(conn, instance, maxRows: 100);
    await _execAsync(conn, $"UPDATE wh_inbox_state SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = '{rows[0]}'");
    var onceDue = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(whileItWaits).IsEmpty().Because("nothing of a stream is handled ahead of a row that will be tried again");
    await Assert.That(onceDue).IsEquivalentTo(rows, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("once the retry is due the stream moves from it, in order");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Claim_ARowParkedForGood_AndARowMerelyScheduledForLater_HoldBackNothingAsync(bool isEvent) {
    // Failed and scheduled for 'infinity': it never comes due. Scheduled for later and never failed: it takes its place
    // when it comes due. Neither is waited for (1692, 897).
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var parked = await _streamAsync(conn, 3, isEvent, stored: isEvent);
    var scheduled = await _streamAsync(conn, 3, isEvent, stored: isEvent);
    await _execAsync(conn, $"UPDATE wh_inbox_state SET status = status | {FAILED}, scheduled_for = 'infinity' WHERE message_id = '{parked[0]}'");
    await _execAsync(conn, $"UPDATE wh_inbox_state SET scheduled_for = NOW() + INTERVAL '1 hour' WHERE message_id = '{scheduled[0]}'");

    var taken = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(taken.Order()).IsEquivalentTo(parked.Skip(1).Concat(scheduled.Skip(1)).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a row that is not coming, or not yet due, holds back nothing");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Claim_StreamsThatCannotMove_DoNotKeepTheClaimFromTheStreamsBehindThemAsync(bool isEvent) {
    // Twelve streams whose first row waits for a retry, the rows behind it the oldest claimable rows there are. None may
    // take a place in the batch: a claim of two rows must reach the two free streams in this call, not a backoff later.
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    for (var i = 0; i < 12; i++) {
      var stuck = await _streamAsync(conn, 2, isEvent, stored: isEvent);
      await _execAsync(conn, $"UPDATE wh_inbox_state SET status = status | {FAILED}, scheduled_for = NOW() + INTERVAL '1 minute' WHERE message_id = '{stuck[0]}'");
    }
    var free = (await _streamAsync(conn, 1, isEvent, stored: isEvent)).Concat(await _streamAsync(conn, 1, isEvent, stored: isEvent)).ToList();

    var taken = await _claimAsync(conn, instance, maxRows: 2);

    await Assert.That(taken).IsEquivalentTo(free, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a stream that cannot move is passed over for the next one that can");
  }

  [Test]
  public async Task Claim_CommandsThatCannotMove_LeaveTheBatchToTheEventsAsync() {
    // The command lanes take their share of the batch first (#721). Commands behind one that waits for its retry can not be
    // leased, so they must not count: the events would starve for as long as the retry takes.
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    foreach (var priority in new[] { 50, 150 }) {
      var stuck = await _streamAsync(conn, 6, isEvent: false, priority: priority);
      await _execAsync(conn, $"UPDATE wh_inbox_state SET status = status | {FAILED}, scheduled_for = NOW() + INTERVAL '1 minute' WHERE message_id = '{stuck[0]}'");
    }
    var events = (await _streamAsync(conn, 1, isEvent: true)).Concat(await _streamAsync(conn, 1, isEvent: true)).ToList();

    var taken = await _claimAsync(conn, instance, maxRows: 2);

    await Assert.That(taken.Order()).IsEquivalentTo(events.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task Claim_ACommandAndAnEventOfOneStream_NeverWaitForEachOtherAsync() {
    // The stream's first event, and in another stream the first command, are held by another session.
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var one = _id();
    var heldEvent = await _insertAsync(conn, one, isEvent: true);
    var command = await _insertAsync(conn, one, isEvent: false);
    var two = _id();
    var heldCommand = await _insertAsync(conn, two, isEvent: false);
    var anEvent = await _insertAsync(conn, two, isEvent: true);

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, heldEvent);
    await _lockRowAsync(holder, hold, heldCommand);
    var taken = await _claimAsync(conn, instance, maxRows: 100);
    await hold.RollbackAsync();

    await Assert.That(taken.Order()).IsEquivalentTo(new[] { command, anEvent }.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a command goes ahead of its stream's events, and events are stored whatever commands wait (#721, #1607)");
  }

  [Test]
  public async Task Claim_ARowBoundThatCutsAStreamAcrossTwoBands_TakesItsEarlierRowFirstAsync() {
    // A background event, then a standard one, on one stream. The standard band is chosen first; the bound leaves room for
    // one row, and it must be the earlier.
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = _id();
    var background = await _insertAsync(conn, stream, isEvent: true, priority: 250, stored: true);
    var standard = await _insertAsync(conn, stream, isEvent: true, priority: 150, stored: true);

    var first = await _claimAsync(conn, instance, maxRows: 1);
    var second = await _claimAsync(conn, instance, maxRows: 1);

    await Assert.That(first).IsEquivalentTo([background]).Because("priority reorders streams, never the rows within one");
    await Assert.That(second).IsEquivalentTo([standard]);
  }

  [Test]
  public async Task Claim_AnUrgentRowBehindMoreEarlierRowsThanItBrings_MovesTheStreamFromItsFirstRowAsync() {
    // An interactive command behind five standard ones, a batch of one: the urgent row pulls its stream forward, and the
    // stream moves in its order, from its first row.
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var older = await _streamAsync(conn, 1, isEvent: false);
    var stream = _id();
    var rows = new List<Guid>();
    for (var i = 0; i < 5; i++) {
      rows.Add(await _insertAsync(conn, stream, isEvent: false));
    }
    rows.Add(await _insertAsync(conn, stream, isEvent: false, priority: 50));

    var taken = new List<Guid>();
    for (var i = 0; i < 6; i++) {
      taken.AddRange(await _claimAsync(conn, instance, maxRows: 1));
    }
    var last = await _claimAsync(conn, instance, maxRows: 1);

    await Assert.That(taken).IsEquivalentTo(rows, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stream with the urgent row goes first, each claim taking its next row");
    await Assert.That(last).IsEquivalentTo(older);
  }

  [Test]
  public async Task Claim_InMapMode_AFirstRowUnderAnotherHoldersLapsedLease_GoesFirstAsync() {
    // While the safety sweep runs, a map-mode claim's window does not read another holder's lapsed leases (1121, C6), so
    // such a first row is not picked and the row behind it is. The stream still moves from its first row.
    var gone = _id();
    await using var conn = await _openAsync();
    await _soleMapOwnerAsync(conn);
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('lapsed_lease_sweep_at', NOW()::text, 'string', 'test'),
             ('lapsed_lease_sweep_grace_seconds', '60', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var rows = await _streamAsync(conn, 2, isEvent: false);
    await _leaseAsync(conn, rows[0], gone, LAPSED);

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, rows[0]);
    var whileHeld = await _claimAsync(conn, _mapOwner, maxRows: 100);
    await hold.RollbackAsync();
    var afterwards = await _claimAsync(conn, _mapOwner, maxRows: 100);

    await Assert.That(whileHeld).IsEmpty()
      .Because("the lapsed first row is being released or completed by another session, so nothing behind it moves");
    await Assert.That(afterwards).IsEquivalentTo(rows, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stream moves from its first row, whether or not the claim's window read it");
  }

  [Test]
  public async Task ClaimWork_RenewsOnlyWhatTheBatchLeavesOfTheRowBoundAsync() {
    // 1232's rule, now that the renewal is locked with the batch: two fresh interactive commands take two of a bound of
    // three, so of the caller's four lapsed leases one is renewed. Asked for no share, the renewal keeps its whole window.
    var instance = _id();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var fresh = (await _streamAsync(conn, 1, isEvent: false, priority: 50)).Concat(await _streamAsync(conn, 1, isEvent: false, priority: 50)).ToList();
    var lapsed = new List<Guid>();
    for (var i = 0; i < 4; i++) {
      var row = await _insertAsync(conn, _id(), isEvent: false);
      await _leaseAsync(conn, row, instance, LAPSED);
      lapsed.Add(row);
    }

    await _execAsync(conn, _claimWork(instance, maxRows: 3, share: 0.25));
    var held = await _countAsync(conn, fresh.Concat(lapsed), $"instance_id = '{instance}' AND lease_expiry > NOW()");
    await _execAsync(conn, _claimWork(instance, maxRows: 1, share: 0));
    var heldWithoutAShare = await _countAsync(conn, lapsed, $"instance_id = '{instance}' AND lease_expiry > NOW()");

    await Assert.That(held).IsEqualTo(3).Because("acquired and renewed rows together stay within the claim's row bound");
    await Assert.That(heldWithoutAShare).IsEqualTo(4).Because("a caller that asks for no share renews every lapsed lease in its window");
  }

  // --- helpers -----------------------------------------------------------------------------------------

  private int _arrival;

  private static Guid _id() => TrackedGuid.New().Value;

  private Task<NpgsqlConnection> _openAsync() => WorkTableLockOrder.OpenAsync(ConnectionString);

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static Task _registerAsync(NpgsqlConnection conn, Guid instanceId, string heartbeatAt = "NOW()") =>
    _execAsync(conn, $"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES ('{instanceId}', 'test', 'test-host', 1, {heartbeatAt}, {heartbeatAt})
      """);

  /// <summary>One stream's rows in arrival order, unowned.</summary>
  private async Task<List<Guid>> _streamAsync(NpgsqlConnection conn, int count, bool isEvent, int priority = 150, bool stored = false) {
    var stream = _id();
    var rows = new List<Guid>();
    for (var i = 0; i < count; i++) {
      rows.Add(await _insertAsync(conn, stream, isEvent, priority, stored));
    }
    return rows;
  }

  /// <summary>One pending, unowned row, received a millisecond after the one inserted before it.</summary>
  private async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid stream, bool isEvent, int priority = 150, bool stored = false) {
    var id = _id();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@id, 'TestHandler', 'TestMessage', '{}', '{}', NOW() - INTERVAL '1 minute' + @ord * INTERVAL '1 millisecond', @stream, @event, @priority)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, chain_emitted_at)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0, CASE WHEN @stored THEN NOW() END FROM m
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("ord", _arrival++);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("event", isEvent);
    cmd.Parameters.AddWithValue(nameof(priority), priority);
    cmd.Parameters.AddWithValue(nameof(stored), stored);
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static Task _leaseAsync(NpgsqlConnection conn, Guid messageId, Guid instance, string expiry) =>
    _execAsync(conn, $"UPDATE wh_inbox_state SET instance_id = '{instance}', lease_expiry = {expiry} WHERE message_id = '{messageId}'");

  private static async Task _lockRowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT message_id FROM wh_inbox_state WHERE message_id = @id FOR UPDATE";
    cmd.Parameters.AddWithValue("id", messageId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The acquisition alone, every partition the instance's; the rows it leased, in the order it returned them.</summary>
  private static async Task<List<Guid>> _claimAsync(NpgsqlConnection conn, Guid instance, int maxRows, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = @"SELECT message_id FROM claim_orphaned_inbox(
      @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', @rows)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("rows", maxRows);
    return await _readIdsAsync(cmd);
  }

  private static string _claimWork(Guid instance, int maxRows, double share) => $"""
    SELECT count(*) FROM claim_work(
      p_instance_id => '{instance}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
      p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => {maxRows}, p_drain_stores => TRUE,
      p_minimum_share => {share.ToString(CultureInfo.InvariantCulture)})
    """;

  /// <summary>What the drain's fetch returns of the rows' streams for the instance, in dispatch order.</summary>
  private static async Task<List<Guid>> _fetchAsync(NpgsqlConnection conn, Guid instance, List<Guid> rows) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      SELECT f.message_id
      FROM fetch_inbox_batch_in_stream_order(ARRAY(SELECT DISTINCT s.stream_id FROM wh_inbox_state s WHERE s.message_id = ANY(@ids)), @inst) f
      ORDER BY f.stream_id, f.stream_position";
    cmd.Parameters.AddWithValue("ids", rows.ToArray());
    cmd.Parameters.AddWithValue("inst", instance);
    return await _readIdsAsync(cmd);
  }

  private static async Task<List<Guid>> _readIdsAsync(NpgsqlCommand cmd) {
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, IEnumerable<Guid> ids, string predicate) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_inbox_state WHERE message_id = ANY(@ids) AND {predicate}";
    cmd.Parameters.Add(new NpgsqlParameter(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids.ToArray() });
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static readonly Guid _mapOwner = new("00000000-0000-0000-0000-0000000000a1");

  /// <summary>Map mode with <see cref="_mapOwner"/> as the map's one member: it owns every partition.</summary>
  private static async Task _soleMapOwnerAsync(NpgsqlConnection conn) {
    const string role = Whizbang.Core.Workers.PartitionAssignerOptions.ROLE;
    await _execAsync(conn, $$"""
      SELECT record_heartbeat('{{_mapOwner}}', 'test', 'test-host', 1, '{"partition_ownership_level":1}'::jsonb, NULL, NULL, NULL, 'pooled');
      DO $do$
      DECLARE v_epoch BIGINT;
      BEGIN
        SELECT v.epoch INTO STRICT v_epoch
        FROM wh_vote_role('{{role}}', '{{_mapOwner}}', INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v
        WHERE v.outcome = 'granted';
        PERFORM wh_publish_partition_assignment('{{role}}', '{{_mapOwner}}', v_epoch, ARRAY['{{_mapOwner}}']::uuid[], INTERVAL '1 hour');
        IF wh_open_partition_ownership_by_map('{{role}}', '{{_mapOwner}}', v_epoch) <> 'opened' THEN
          RAISE EXCEPTION 'precondition: the switch did not turn on';
        END IF;
      END $do$;
      """);
  }
}
