// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Priority;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #1630 (owner decision 2026-11-21): an inbox row that waits behind an earlier row of its stream shows a distinct state
/// operators can see, instead of reading as a fresh row or as a row whose dispatch was cut off.
/// </summary>
/// <remarks>
/// <para>
/// A row waits in one of two places. Since 1711 (#3325) a claim leases nothing behind a head it cannot take, so the row
/// stays unleased and nothing writes to it: <c>wh_report_inbox_rows_awaiting_head</c> (1715) derives the wait when it is
/// read, and names the head and what holds it. A row an instance already leases when its head is taken elsewhere is held
/// back by its drain's store pass, which records <see cref="MessageFailureReason.AwaitingStreamHead"/> on it (551).
/// </para>
/// <para>
/// Every lapse is set on the database clock (<c>NOW() - interval</c>), the clock the claim compares against, and every
/// claim is the real <c>claim_work</c>.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1715_AnInboxRowBehindItsStreamsHeadIsReported.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/551_HeldBackRowsShowTheyAwaitTheStreamHead.sql</code-under-test>
/// <docs>fundamentals/work-coordinator/claim-loop#a-row-waiting-for-its-stream-head</docs>
[Category("Integration")]
[Category("Shard5")]
public class AwaitingStreamHeadSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Test.Domain.ThingHappened, Test";
  private const int UNKNOWN = (int)MessageFailureReason.Unknown;

  [Test]
  public async Task Claim_ARowHeldBackBehindAnUnstoredHead_ShowsItAwaitsTheStreamHeadAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await _heartbeatAsync(conn, instance);
    var stream = Guid.CreateVersion7();
    var (head, waiting) = _ordered(Guid.CreateVersion7(), Guid.CreateVersion7());
    await _seedAsync(conn, head, stream, ageMinutes: 50, heldBy: peer);
    await _seedAsync(conn, waiting, stream, ageMinutes: 5, heldBy: null);

    await _claimAsync(conn, instance);

    await Assert.That(await _storedAsync(conn, waiting)).IsFalse().Because("precondition: it was held back");
    await Assert.That(await _leasedToAsync(conn, waiting)).IsNull().Because("precondition: no claim leases a row behind its stream's head");
    var wait = (await _waitingAsync(conn)).Single();
    await Assert.That(wait.Message).IsEqualTo(waiting)
      .Because("a row held back behind its stream's head reads as waiting, a state of its own, and the head itself does not");
    await Assert.That(wait.Stream).IsEqualTo(stream);
    await Assert.That(wait.Head).IsEqualTo(head).Because("the report names what the row waits for");
    await Assert.That(wait.HeadState).IsEqualTo("leased");
    await Assert.That(wait.HeadInstance).IsEqualTo(peer).Because("and who holds it");
    await Assert.That(await _scalarAsync<bool>(conn, """
      SELECT r.behind_head_since = s.received_at AND r.head_until = h.lease_expiry
      FROM wh_report_inbox_rows_awaiting_head() r
      JOIN wh_inbox_state s ON s.message_id = r.message_id JOIN wh_inbox_state h ON h.message_id = r.head_message_id
      """)).IsTrue().Because("both times are the rows' own: when the row was received behind the head, and when the head's lease ends");
    await Assert.That(await _attemptsAsync(conn, waiting)).IsEqualTo(0).Because("waiting is not charged an attempt");
  }

  [Test]
  public async Task Claim_AWaitingRowWhoseLeaseLapsed_IsReclaimedStillAwaitingTheHead_NotAsALeaseExpiryAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var first = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await _heartbeatAsync(conn, first);
    var stream = Guid.CreateVersion7();
    var (head, waiting) = _ordered(Guid.CreateVersion7(), Guid.CreateVersion7());
    await _seedAsync(conn, head, stream, ageMinutes: 50, heldBy: peer);
    // The first instance leased the row, is gone, and its lease lapsed while the head is still unstored.
    await _seedAsync(conn, waiting, stream, ageMinutes: 5, heldBy: first, attempts: 2);
    await _execAsync(conn, "DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", first));
    await _execAsync(conn, "UPDATE wh_inbox_state SET lease_expiry = NOW() - INTERVAL '1 minute' WHERE message_id = @m",
      ("m", waiting));
    var second = Guid.CreateVersion7();
    await _heartbeatAsync(conn, second);

    await _claimAsync(conn, second);

    var wait = (await _waitingAsync(conn)).Single();
    await Assert.That(wait.Message).IsEqualTo(waiting)
      .Because("a lapse while waiting is not a dispatch that ended without an outcome; the row still waits");
    await Assert.That(wait.HeadInstance).IsEqualTo(peer);
    var (reason, error) = await _stateAsync(conn, waiting);
    await Assert.That(reason).IsNotEqualTo((int)MessageFailureReason.LeaseExpired)
      .Because("the claim leaves the row alone, so it records no lease expiry on it");
    await Assert.That(error).IsNull();
    await Assert.That(await _attemptsAsync(conn, waiting)).IsEqualTo(2).Because("waiting is not charged an attempt");
  }

  [Test]
  public async Task Claim_OnceTheHeadIsHeld_TheWaitingRowIsStored_AndNoLongerShowsItWaitsAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await _heartbeatAsync(conn, instance);
    var stream = Guid.CreateVersion7();
    var (head, waiting) = _ordered(Guid.CreateVersion7(), Guid.CreateVersion7());
    await _seedAsync(conn, head, stream, ageMinutes: 50, heldBy: peer);
    await _seedAsync(conn, waiting, stream, ageMinutes: 5, heldBy: null);
    await _claimAsync(conn, instance);
    await Assert.That((await _waitingAsync(conn)).Single().Message).IsEqualTo(waiting).Because("precondition: it waited");
    // The peer lets the head go, so this instance can take it and store the stream in order.
    await _execAsync(conn, "UPDATE wh_inbox_state SET instance_id = NULL, lease_expiry = NULL WHERE message_id = @m",
      ("m", head));

    await _claimAsync(conn, instance);

    await Assert.That(await _storedAsync(conn, waiting)).IsTrue().Because("precondition: the head no longer holds it back");
    await Assert.That(await _waitingAsync(conn)).IsEmpty().Because("a stored row no longer waits");
    var (reason, error) = await _stateAsync(conn, waiting);
    await Assert.That(reason).IsEqualTo(UNKNOWN)
      .Because("a stored row no longer waits, so it reads as any fresh row does, not as one still waiting");
    await Assert.That(error).IsNull();
  }

  [Test]
  public async Task Claim_AHeldBackRowCarryingAnEarlierLeaseExpiry_ShowsItAwaitsTheHeadInsteadAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await _heartbeatAsync(conn, instance);
    var stream = Guid.CreateVersion7();
    var (head, waiting) = _ordered(Guid.CreateVersion7(), Guid.CreateVersion7());
    await _seedAsync(conn, head, stream, ageMinutes: 50, heldBy: peer);
    // What an unstored row carries when an instance held it and let the lease run out: the lapsed-lease branch's reading of
    // a wait as a cut-off dispatch. No claim writes to the row while it waits, so its columns keep that text.
    await _seedAsync(conn, waiting, stream, ageMinutes: 5, heldBy: null, failureReason: (int)MessageFailureReason.LeaseExpired, error: LEASE_EXPIRED);

    await _claimAsync(conn, instance);

    var wait = (await _waitingAsync(conn)).Single();
    await Assert.That(wait.Message).IsEqualTo(waiting)
      .Because("an unstored row was never dispatched: what it does now is wait, and the report says so whatever its columns kept");
    await Assert.That(wait.Head).IsEqualTo(head);
    await Assert.That(wait.HeadState).IsEqualTo("leased");
  }

  [Test]
  public async Task Claim_AHeldBackRowCarryingAnotherRecordedFailure_KeepsItAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await _heartbeatAsync(conn, instance);
    var stream = Guid.CreateVersion7();
    var (head, waiting) = _ordered(Guid.CreateVersion7(), Guid.CreateVersion7());
    await _seedAsync(conn, head, stream, ageMinutes: 50, heldBy: peer);
    await _seedAsync(conn, waiting, stream, ageMinutes: 5, heldBy: null,
      failureReason: (int)MessageFailureReason.SerializationError, error: "a recorded failure");

    await _claimAsync(conn, instance);

    await Assert.That(await _storedAsync(conn, waiting)).IsFalse().Because("precondition: it was held back");
    await Assert.That((await _waitingAsync(conn)).Single().Message).IsEqualTo(waiting);
    var (reason, error) = await _stateAsync(conn, waiting);
    await Assert.That(reason).IsEqualTo((int)MessageFailureReason.SerializationError)
      .Because("a failure someone recorded is the better diagnostic, and the wait does not paper over it");
    await Assert.That(error).IsEqualTo("a recorded failure");
  }

  // --- the row its instance already holds: the drain's store pass records the wait on it (551, 1144) ---------------

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task StorePass_ARowTheInstanceHoldsBehindAPeersHead_RecordsTheWait_AndClearsItOnceStoredAsync(bool afterALeaseExpiry) {
    // The instance leased the row before a peer took the head over. Its drain fetches the stream: the store pass holds the
    // row back and says so on it, over a lease expiry an earlier lapse left there too.
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = Guid.CreateVersion7();
    await _heartbeatAsync(conn, instance);
    var stream = Guid.CreateVersion7();
    var (head, waiting) = _ordered(Guid.CreateVersion7(), Guid.CreateVersion7());
    await _seedAsync(conn, head, stream, ageMinutes: 50, heldBy: Guid.CreateVersion7());
    await _seedAsync(conn, waiting, stream, ageMinutes: 5, heldBy: instance, attempts: 1,
      failureReason: afterALeaseExpiry ? (int)MessageFailureReason.LeaseExpired : UNKNOWN, error: afterALeaseExpiry ? LEASE_EXPIRED : null);

    var fetched = await DrainStorePassFixture.FetchStoredAsync(conn, instance, stream);
    var (reason, error) = await _stateAsync(conn, waiting);
    _ = await DrainStorePassFixture.FetchStoredAsync(conn, instance, stream);
    var (_, later) = await _stateAsync(conn, waiting);
    var attempts = await _attemptsAsync(conn, waiting);
    await _execAsync(conn, "UPDATE wh_inbox_state SET instance_id = NULL, lease_expiry = NULL WHERE message_id = @m", ("m", head));
    await _claimAsync(conn, instance);
    var (afterwards, cleared) = await _stateAsync(conn, waiting);

    await Assert.That(fetched).IsEmpty().Because("a held-back event is not dispatched");
    await Assert.That(reason).IsEqualTo((int)MessageFailureReason.AwaitingStreamHead);
    await Assert.That(attempts).IsEqualTo(0).Because("the charge is given back once, as the row starts to wait");
    await Assert.That(error!).StartsWith("Waiting for the stream head since ").And.Contains(stream.ToString());
    await Assert.That(later).IsEqualTo(error).Because("the wait is the same wait: its text, and the time it began, are kept");
    await Assert.That(await _storedAsync(conn, waiting)).IsTrue().Because("precondition: the head no longer holds it back");
    await Assert.That(afterwards).IsEqualTo(UNKNOWN).Because("a stored row no longer waits");
    await Assert.That(cleared).IsNull();
  }

  // ===== Helpers =====

  private const string LEASE_EXPIRED =
    "Attempt 1 ended without a reported outcome: lease held by instance x expired (process terminated mid-dispatch, or the handler outran its lease).";

  private static async Task<List<(Guid Message, Guid Stream, Guid Head, string HeadState, Guid? HeadInstance)>> _waitingAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT message_id, stream_id, head_message_id, head_state, head_instance_id FROM wh_report_inbox_rows_awaiting_head()";
    var rows = new List<(Guid, Guid, Guid, string, Guid?)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetGuid(4)));
    }
    return rows;
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<NpgsqlConnection> _openAsync(DbContext ctx) {
    var connection = ctx.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open) {
      await connection.OpenAsync();
    }
    return (NpgsqlConnection)connection;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, """
      INSERT INTO wh_service_instances
        (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@i, 'AwaitHeadSvc', 'host', 1, NOW(), NOW(), '{}'::jsonb)
      """, ("i", instance));

  /// <summary>Seeds one pending inbox event; a non-null <paramref name="heldBy"/> leases it under a live lease.</summary>
  private static async Task _seedAsync(
      NpgsqlConnection conn, Guid messageId, Guid streamId, int ageMinutes, Guid? heldBy, int attempts = 0,
      int failureReason = UNKNOWN, string? error = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH m AS (
        INSERT INTO wh_inbox
          (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@msg, 'TestHandler', @type, '{"p": {}}', '{}', NOW() - (@age * INTERVAL '1 minute'), @stream, true, @priority)
        RETURNING message_id, stream_id, received_at, priority, is_event
      )
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id,
         lease_expiry, failure_reason, error)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, @attempts, 0,
             @heldBy, CASE WHEN @heldBy::uuid IS NULL THEN NULL ELSE NOW() + INTERVAL '5 minutes' END, @reason, @error
      FROM m
      """;
    cmd.Parameters.AddWithValue("msg", messageId);
    cmd.Parameters.AddWithValue("stream", streamId);
    cmd.Parameters.AddWithValue("type", EVENT_TYPE);
    cmd.Parameters.AddWithValue("age", ageMinutes);
    cmd.Parameters.AddWithValue("priority", WorkPriority.INTERACTIVE);
    cmd.Parameters.AddWithValue(nameof(attempts), attempts);
    cmd.Parameters.AddWithValue("reason", failureReason);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(error), NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(heldBy), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)heldBy ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
  }

  // The store pass orders a stream by message id as Postgres compares uuids, so a pair is sorted the way it sorts them.
  private static (Guid First, Guid Second) _ordered(Guid a, Guid b) =>
    string.CompareOrdinal(a.ToString(), b.ToString()) < 0 ? (a, b) : (b, a);

  private static async Task _claimAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM claim_work(
        p_instance_id => @i,
        p_service_name => 'AwaitHeadSvc',
        p_host_name => 'host',
        p_process_id => 1,
        p_max_streams => 10,
        p_partition_count => 10000,
        p_lease_seconds => 300,
        p_max_rows => 10)
      """;
    cmd.Parameters.AddWithValue("i", instance);
    cmd.CommandTimeout = 120;
    await cmd.ExecuteScalarAsync();
  }

  private static async Task<Guid?> _leasedToAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT instance_id FROM wh_inbox_state WHERE message_id = @m AND lease_expiry > NOW()";
    cmd.Parameters.AddWithValue("m", messageId);
    return await cmd.ExecuteScalarAsync() as Guid?;
  }

  private static async Task<int> _attemptsAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT attempts FROM wh_inbox_state WHERE message_id = @m";
    cmd.Parameters.AddWithValue("m", messageId);
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<(int Reason, string? Error)> _stateAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT failure_reason, error FROM wh_inbox_state WHERE message_id = @m";
    cmd.Parameters.AddWithValue("m", messageId);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1));
  }

  private static async Task<bool> _storedAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM wh_event_store WHERE event_id = @m)";
    cmd.Parameters.AddWithValue("m", messageId);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }
}
