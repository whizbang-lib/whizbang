// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Notifications;
using Whizbang.Core.Priority;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.EFCore.Postgres.Tests.Locks;

/// <summary>
/// #1390: what only the database engine does: concurrent acquires serialize on the key row, passive renewal finds the
/// grant in the work tables, a session holding dies with its instance, fencing raises WHL01, a parked command returns to
/// the inbox holding its key, and the periodic scan breaks a cycle the enqueue check never saw.
/// </summary>
/// <docs>fundamentals/locks/named-locks</docs>
[Category("Shard2")]
public class PgNamedLockSqlTests : EFCoreTestBase {
  private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

  private PgOperatingStateStore _store() => new(
    Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(), new DriverConnectionStringFallback(ConnectionString));

  private static LockDefinition _exclusive(string name, int order = 10) => new(name + "-" + ((Guid)TrackedGuid.New()).ToString("N")[^6..], LockKind.Exclusive, order);

  private static LockRequest _request(LockDefinition definition, string key = "k1") => new(definition, "tenant-1", key, LockMode.Exclusive, 1, _lease);

  private static LockAcquireCall _call(Guid op, params LockRequest[] requests) => new(requests, op, LockHolderKind.Operation, null);

  private async Task<object?> _scalarAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return await cmd.ExecuteScalarAsync();
  }

  private Task _expireAsync() => _scalarAsync(
    "UPDATE wh_lock_holdings SET acquired_at = acquired_at - interval '10 minutes', lease_expires_at = lease_expires_at - interval '10 minutes'");

  private static string _carrying(long token) =>
    "jsonb_build_object('MessageId', gen_random_uuid(), 'Hops', jsonb_build_array(jsonb_build_object('md', "
    + "jsonb_build_object('whizbang.locks', jsonb_build_array(jsonb_build_object('t', " + token + "::BIGINT, 'l', 'x'))))))";

  [Test]
  public async Task TwoConcurrentAcquires_OfOneExclusiveKey_GrantExactlyOneAsync() {
    var definition = _exclusive("race");

    var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _store().AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default)));

    await Assert.That(results.Count(r => r.IsGranted)).IsEqualTo(1);
    await Assert.That(results.Count(r => r.Outcome == LockAcquireOutcome.Contended)).IsEqualTo(7);
  }

  [Test]
  public async Task AnExpiredHolding_CarriedByAPendingInboxRow_IsRenewed_NotExpiredAsync() {
    var store = _store();
    var held = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("inbox"))), default)).Grants[0];
    await _expireAsync();
    _ = await _scalarAsync("INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at) "
      + "VALUES (gen_random_uuid(), 'h', 'T', '{}', " + _carrying(held.Token) + ", now())");

    var carried = await _scalarAsync("SELECT _wh_lock_carried(@t, now() - interval '20 minutes')", ("t", held.Token));
    var other = await _scalarAsync("SELECT _wh_lock_carried(@t, now() - interval '20 minutes')", ("t", held.Token + 1000));
    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    await Assert.That(carried is true).IsTrue();
    await Assert.That(other is false).IsTrue();
    await Assert.That(reaped.Holdings.Single().Reason).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(await store.IsHeldAsync(held.Token, default)).IsTrue();
  }

  [Test]
  public async Task AnExpiredHolding_CarriedByAPendingOutboxRow_OrAStoredEvent_IsRenewedAsync() {
    var store = _store();
    var byOutbox = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("outbox"))), default)).Grants[0];
    var byEvent = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("event"))), default)).Grants[0];
    var byNothing = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("nothing"))), default)).Grants[0];
    _ = await _scalarAsync("INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, created_at) "
      + "VALUES (gen_random_uuid(), 'd', 'T', '{}', " + _carrying(byOutbox.Token) + ", now())");
    _ = await _scalarAsync("INSERT INTO wh_event_body (event_id, event_data, metadata) "
      + "VALUES (_wh_uuid_v7(now(), md5(random()::text)), '{}', " + _carrying(byEvent.Token) + ")");
    await _expireAsync();

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    var reasons = reaped.Holdings.ToDictionary(h => h.Token, h => h.Reason);
    await Assert.That(reasons[byOutbox.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byEvent.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byNothing.Token]).IsEqualTo(LockReasons.EXPIRED);
  }

  [Test]
  public async Task ASessionHolding_IsVoidAsSoonAsItsInstanceIsEvicted_AndTakenOverAsync() {
    var store = _store();
    var definition = new LockDefinition("session-" + ((Guid)TrackedGuid.New()).ToString("N")[^6..], LockKind.Session, 40);
    var instance = (Guid)TrackedGuid.New();
    _ = await _scalarAsync("INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata) "
      + "VALUES (@id, 'svc', 'host', 1, now(), now(), '{}'::jsonb)", ("id", instance));
    var held = await store.AcquireAsync(new LockAcquireCall([_request(definition)], null, LockHolderKind.Session, instance), default);
    var heldBefore = await store.IsHeldAsync(held.Grants[0].Token, default);
    _ = await _scalarAsync("INSERT INTO wh_instance_evictions (instance_id, reason) VALUES (@id, 'test')", ("id", instance));

    var heldAfter = await store.IsHeldAsync(held.Grants[0].Token, default);
    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    await Assert.That(heldBefore).IsTrue();
    await Assert.That(heldAfter).IsFalse();
    await Assert.That(reaped.Holdings.Single().Reason).IsEqualTo(LockReasons.HOLDER_DEAD);
    await Assert.That(reaped.Holdings.Single().HolderKind).IsEqualTo(LockHolderKind.Session);
  }

  [Test]
  public async Task Assert_RaisesWhl01_ForAStaleOrLapsedToken_AndPassesAValidOneAsync() {
    var store = _store();
    var op = (Guid)TrackedGuid.New();
    var token = (await store.AcquireAsync(_call(op, _request(_exclusive("fence"))), default)).Grants[0].Token;

    _ = await _scalarAsync("SELECT wh_lock_assert(@t)", ("t", token));
    await _expireAsync();
    var lapsed = await Assert.That(async () => await _scalarAsync("SELECT wh_lock_assert(@t)", ("t", token))).Throws<PostgresException>();

    await Assert.That(lapsed!.SqlState).IsEqualTo("WHL01");
  }

  [Test]
  public async Task AParkedCommand_IsGrantedOnRelease_AndReturnsToTheInboxHoldingItsKeyAsync() {
    var store = _store();
    var definition = _exclusive("parked");
    var holder = (Guid)TrackedGuid.New();
    var op = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(holder, _request(definition)), default);
    var messageId = (Guid)TrackedGuid.New();
    _ = await _scalarAsync("""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, arrival_position)
        VALUES (@id, 'Handler', 'Cmd', '{"n":1}', '{"k":"v"}', now(), 1)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT message_id, stream_id, received_at, priority, is_event, 3, 1, 0 FROM m
      """, ("id", messageId));

    var parked = await store.ParkAsync(messageId, new LockWaitCall(_request(definition), op, LockHolderKind.Operation, null,
      WorkBucket.Standard, null, TimeSpan.FromMinutes(5)), default);
    var inboxWhileParked = await _scalarAsync("SELECT count(*) FROM wh_inbox WHERE message_id = @id", ("id", messageId));
    var waiter = (await store.WaitersAsync(new LockFilter(definition.Name), default)).Single();
    _ = await store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    var returned = await store.RedispatchParkedAsync(10, default);
    var reentered = await store.AcquireAsync(_call(op, _request(definition)), default);

    await Assert.That(store.CanPark).IsTrue();
    await Assert.That(parked.RequestSeq.HasValue).IsTrue();
    await Assert.That(inboxWhileParked).IsEqualTo(0L);
    await Assert.That(waiter.Parked).IsTrue();
    await Assert.That(waiter.MessageId).IsEqualTo(messageId);
    await Assert.That(returned).Contains(messageId);
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_inbox WHERE message_id = @id", ("id", messageId))).IsEqualTo(1L);
    await Assert.That(reentered.Grants.Single().Reentered).IsTrue();
  }

  [Test]
  public async Task AParkedCommandPastItsDeadline_IsDroppedAndReportedWithItsTypeAsync() {
    var store = _store();
    var definition = _exclusive("parked");
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var messageId = (Guid)TrackedGuid.New();
    _ = await _scalarAsync("""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, arrival_position)
        VALUES (@id, 'Handler', 'Cmd', '{"n":1}', '{"k":"v"}', now(), 1)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT message_id, stream_id, received_at, priority, is_event, 3, 1, 0 FROM m
      """, ("id", messageId));
    _ = await store.ParkAsync(messageId, new LockWaitCall(_request(definition), (Guid)TrackedGuid.New(), LockHolderKind.Operation, null,
      WorkBucket.Standard, null, TimeSpan.FromSeconds(1)), default);
    _ = await _scalarAsync("UPDATE wh_lock_waiters SET deadline = deadline - interval '1 minute'");
    var gone = await store.ParkAsync((Guid)TrackedGuid.New(), new LockWaitCall(_request(definition), (Guid)TrackedGuid.New(), LockHolderKind.Operation, null,
      WorkBucket.Standard, null, TimeSpan.FromSeconds(1)), default);

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    await Assert.That(gone.RequestSeq.HasValue).IsFalse();
    await Assert.That(reaped.Waits.Single().Parked).IsTrue();
    await Assert.That(reaped.Waits.Single().MessageType).IsEqualTo("Cmd");
    await Assert.That(reaped.Waits.Single().MessageId).IsEqualTo(messageId);
  }

  [Test]
  public async Task CurrentEpoch_IsTheCheckpointTimeline_OrTheServerStartTimeWhereTheRoleMayNotReadItAsync() {
    var role = "lockreader_" + ((Guid)TrackedGuid.New()).ToString("N")[^8..];
    // A managed server can withhold the control functions from the application role; superusers are unaffected, so only
    // this test's role loses it while the grant to PUBLIC is revoked.
    _ = await _scalarAsync("CREATE ROLE " + role + " LOGIN PASSWORD 'reader'; REVOKE EXECUTE ON FUNCTION pg_control_checkpoint() FROM PUBLIC");
    var reader = new NpgsqlConnectionStringBuilder(ConnectionString) { Username = role, Password = "reader" }.ConnectionString;
    try {
      var timeline = await _store().CurrentEpochAsync(default);
      var started = await new PgOperatingStateStore(Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(),
        new DriverConnectionStringFallback(reader)).CurrentEpochAsync(default);

      await Assert.That(timeline).StartsWith("timeline:");
      await Assert.That(started).StartsWith("started:");
    } finally {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(reader));
      _ = await _scalarAsync("GRANT EXECUTE ON FUNCTION pg_control_checkpoint() TO PUBLIC; DROP OWNED BY " + role + "; DROP ROLE " + role);
    }
  }

  private async Task<Guid> _claimedInboxRowAsync() {
    var messageId = (Guid)TrackedGuid.New();
    _ = await _scalarAsync("""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, arrival_position)
        VALUES (@id, 'Handler', 'Cmd', '{"n":1}', '{"k":"v"}', now(), 1)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT message_id, stream_id, received_at, priority, is_event, 3, 1, 0 FROM m
      """, ("id", messageId));
    return messageId;
  }

  [Test]
  public async Task CancelingAParkedCommandsWait_DropsItAndReportsItsTypeAsync() {
    var store = _store();
    var definition = _exclusive("cancel");
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var op = (Guid)TrackedGuid.New();
    var messageId = await _claimedInboxRowAsync();
    _ = await store.ParkAsync(messageId, new LockWaitCall(_request(definition), op, LockHolderKind.Operation, null, WorkBucket.Standard, null,
      TimeSpan.FromMinutes(5)), default);

    var canceled = await store.CancelWaitsAsync(op, default);

    await Assert.That(canceled.Single().Parked).IsTrue();
    await Assert.That(canceled.Single().MessageType).IsEqualTo("Cmd");
    await Assert.That(canceled.Single().MessageId).IsEqualTo(messageId);
  }

  private async Task<(Guid One, Guid Two, LockDefinition Second)> _cycleAsync(PgOperatingStateStore store, string name) {
    var first = _exclusive(name + "-a", 10);
    var second = _exclusive(name + "-b", 20);
    var one = (Guid)TrackedGuid.New();
    var two = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(one, _request(first)), default);
    _ = await store.AcquireAsync(_call(two, _request(second)) with { Priority = WorkBucket.Idle }, default);
    // Waiters written directly, as a cycle formed through a hand-off would leave them, with no enqueue check.
    _ = await _scalarAsync("""
      INSERT INTO wh_lock_waiters (request_seq, lock_name, scope_key, lock_key, mode, operation_id, waiter_kind, priority, requested_at, deadline,
                                   holder_kind, lease, parked_message, parked_message_id)
      VALUES (nextval('wh_lock_tokens'), @b, 'tenant-1', 'k1', 1, @one, 0, 1, now(), now() + interval '1 hour', 0, interval '5 minutes', NULL, NULL),
             (nextval('wh_lock_tokens'), @a, 'tenant-1', 'k1', 1, @two, 1, 3, now(), now() + interval '1 hour', 0, interval '5 minutes',
              '{"message_type":"Cmd"}', gen_random_uuid())
      """, ("a", first.Name), ("b", second.Name), ("one", one), ("two", two));
    return (one, two, second);
  }

  [Test]
  public async Task TheScan_BreaksACycleTheEnqueueCheckNeverSaw_AndAVictimsParkedWaitIsReportedAsync() {
    var store = _store();
    var (one, two, second) = await _cycleAsync(store, "scan");

    var found = await store.FindDeadlocksAsync(10, default);
    var again = await store.FindDeadlocksAsync(10, default);

    await Assert.That(found.Single().Victim).IsEqualTo(two);
    await Assert.That(found.Single().Cycle).Contains(one);
    await Assert.That(found.Single().Released.Single().LockName).IsEqualTo(second.Name);
    await Assert.That(found.Single().RefusedWaits.Single().Parked).IsTrue();
    await Assert.That(found.Single().RefusedWaits.Single().MessageType).IsEqualTo("Cmd");
    await Assert.That(again).IsEmpty();
  }

  [Test]
  public async Task TheScan_BreaksEachCycleOnItsOwn_UpToItsLimitAsync() {
    var store = _store();
    _ = await _cycleAsync(store, "x");
    _ = await _cycleAsync(store, "y");
    _ = await _cycleAsync(store, "z");

    var limited = await store.FindDeadlocksAsync(2, default);
    var rest = await store.FindDeadlocksAsync(10, default);

    await Assert.That(limited.Count).IsEqualTo(2);
    await Assert.That(limited[0].Victim).IsNotEqualTo(limited[1].Victim);
    await Assert.That(rest.Count).IsEqualTo(1);
  }
}
