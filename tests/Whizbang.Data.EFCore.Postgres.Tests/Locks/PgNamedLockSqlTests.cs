// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Messaging;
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
    // An event is stored as its event store row and its body (078); 1413 finds it by the store's order.
    await _storeEventAsync((Guid)TrackedGuid.New(), _carrying(byEvent.Token), stamped: false);
    await _expireAsync();

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    var reasons = reaped.Holdings.ToDictionary(h => h.Token, h => h.Reason);
    await Assert.That(reasons[byOutbox.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byEvent.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byNothing.Token]).IsEqualTo(LockReasons.EXPIRED);
  }

  // Only the lease runs out: the holding keeps the time it was acquired at, which the probes measure "since" from.
  private Task _lapseAsync() => _scalarAsync("UPDATE wh_lock_holdings SET lease_expires_at = now() - interval '1 second'");

  /// <summary>
  /// An event the holding's own work stored (#3151): its id is derived (#2274) from a cause minted five seconds before the
  /// holding was acquired, so it keeps the cause's time and sorts below every id minted since. No inbox or outbox row is
  /// left to carry the grant: the event is all there is. Stamped, it has the commit sequence the commit-order stamper
  /// would give it (written here directly, so the test does not wait on the stamper's visibility horizon).
  /// </summary>
  private async Task<Guid> _storeCascadedEventAsync(long token, bool stamped) {
    var acquiredAt = (DateTime)(await _scalarAsync("SELECT acquired_at FROM wh_lock_holdings WHERE token = @t", ("t", token)))!;
    var cause = Guid.CreateVersion7(new DateTimeOffset(acquiredAt, TimeSpan.Zero) - TimeSpan.FromSeconds(5));
    var eventId = EmissionIdentity.Derive(cause, "svc", "Handler", "CascadedEvent", 0);
    await _storeEventAsync(eventId, _carrying(token), stamped);
    return eventId;
  }

  private async Task _storeEventAsync(Guid eventId, string metadata, bool stamped) {
    _ = await _scalarAsync("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
      VALUES (@id, @stream, @stream, 'Aggregate', 1, 'CascadedEvent', NULL, now());
      """ + "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@id, '{}', " + metadata + ")",
      ("id", eventId), ("stream", (Guid)TrackedGuid.New()));
    if (stamped) {
      _ = await _scalarAsync("UPDATE wh_event_store SET commit_sequence = nextval('wh_commit_seq') WHERE event_id = @id", ("id", eventId));
    }
  }

  // As 1413 leaves a holding granted before it: the commit sequence stamped so far, and no insert order.
  private Task _asGrantedBeforeTheStoredOrderAsync() => _scalarAsync("""
    UPDATE wh_lock_holdings
    SET events_inserted_through = NULL, events_stamped_through = (SELECT COALESCE(max(commit_sequence), 0) FROM wh_event_store)
    """);

  [Test]
  public async Task AnExpiredHolding_CarriedOnlyByAStoredEventWithADerivedId_IsRenewed_NotVacatedAsync() {
    var store = _store();
    var byUnstamped = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("unstamped"))), default)).Grants[0];
    var byStamped = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("stamped"))), default)).Grants[0];
    _ = await _storeCascadedEventAsync(byUnstamped.Token, stamped: false);
    _ = await _storeCascadedEventAsync(byStamped.Token, stamped: true);
    await _lapseAsync();
    var idsSortBelowTheGrant = await _scalarAsync("""
      SELECT bool_and(b.event_id < _wh_uuid_v7(h.acquired_at, '0000000000000000000'))
      FROM wh_lock_holdings h JOIN wh_event_body b ON b.metadata->'Hops'->0->'md'->'whizbang.locks'->0->>'t' = h.token::TEXT
      """);

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    var reasons = reaped.Holdings.ToDictionary(h => h.Token, h => h.Reason);
    await Assert.That(idsSortBelowTheGrant is true).IsTrue().Because("each event's id keeps its cause's older time");
    await Assert.That(reasons[byUnstamped.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byStamped.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(await store.IsHeldAsync(byUnstamped.Token, default)).IsTrue();
    await Assert.That(await store.IsHeldAsync(byStamped.Token, default)).IsTrue();
  }

  /// <summary>
  /// #3151, a rolling deploy: a holding granted before 1413 recorded no insert order. It is carried by an event the
  /// stamper has not reached, by one stamped since 1413, and, as 882 found them, by one whose id sorts at or after its
  /// grant; a holding nothing carries still expires.
  /// </summary>
  [Test]
  public async Task AHoldingGrantedBeforeTheStoredOrderWasRecorded_IsStillCarriedByWhatCarriesItAsync() {
    var store = _store();
    var byUnstamped = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("unstamped"))), default)).Grants[0];
    var byStampedSince = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("stamped"))), default)).Grants[0];
    var byIdOrdered = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("id-ordered"))), default)).Grants[0];
    var byNothing = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("nothing"))), default)).Grants[0];
    _ = await _storeCascadedEventAsync(byUnstamped.Token, stamped: false);
    // Minted on the database's clock after the grant, stored and stamped before the holding's positions are set.
    var idOrdered = (Guid)(await _scalarAsync("SELECT _wh_uuid_v7(clock_timestamp(), md5(random()::text))"))!;
    await _storeEventAsync(idOrdered, _carrying(byIdOrdered.Token), stamped: true);
    await _asGrantedBeforeTheStoredOrderAsync();
    _ = await _storeCascadedEventAsync(byStampedSince.Token, stamped: true);
    await _lapseAsync();

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    var reasons = reaped.Holdings.ToDictionary(h => h.Token, h => h.Reason);
    await Assert.That(reasons[byUnstamped.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byStampedSince.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byIdOrdered.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[byNothing.Token]).IsEqualTo(LockReasons.EXPIRED);
  }

  private const int STORED_BEFORE_THE_GRANT = 20_000;
  private const int STORED_SINCE_THE_GRANT = 3;
  // Two walks planned, each reading at most the lowest and highest entry of two indexes on a table (measured: 4).
  private const int PLANNER_ENDPOINT_READS = 8;

  /// <summary>
  /// #3151: the stored-event probe reads the events stored since the grant, through the store's own order, and never one
  /// stored before it. The store holds a backlog from before the grant, half of it stamped and half not (a stamper that is
  /// behind), and a few events since, none carrying the grant, so the probe walks both ranges to the end and finds nothing.
  /// </summary>
  /// <remarks>
  /// Measured inside the call's own transaction (index entries returned and rows read by sequential scans on the two event
  /// tables), which does not depend on the machine, so the ceiling is absolute.
  /// </remarks>
  [Test]
  public async Task TheStoredEventProbe_ReadsOnlyTheEventsStoredSinceTheGrantAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _execAsync(conn, $$"""
      ALTER TABLE wh_event_store SET (autovacuum_enabled = false);
      ALTER TABLE wh_event_body SET (autovacuum_enabled = false);
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
      SELECT gen_random_uuid(), s, s, 'Aggregate', 1, 'Backlog', NULL, now()
      FROM (SELECT gen_random_uuid() AS s FROM generate_series(1, {{STORED_BEFORE_THE_GRANT}})) g;
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      SELECT es.event_id, '{}', jsonb_build_object('MessageId', es.event_id, 'Hops', '[]'::jsonb) FROM wh_event_store es;
      UPDATE wh_event_store SET commit_sequence = nextval('wh_commit_seq')
      WHERE event_id IN (SELECT event_id FROM wh_event_store ORDER BY insert_order LIMIT {{STORED_BEFORE_THE_GRANT / 2}});
      ANALYZE wh_event_store;
      ANALYZE wh_event_body;
      """);
    var store = _store();
    var held = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("bounded"))), default)).Grants[0];
    for (var i = 0; i < STORED_SINCE_THE_GRANT; i++) {
      await _storeEventAsync((Guid)TrackedGuid.New(), _carrying(held.Token + 1000), stamped: false);
      await _storeEventAsync((Guid)TrackedGuid.New(), _carrying(held.Token + 1000), stamped: true);
    }
    await _lapseAsync();

    await _execAsync(conn, "BEGIN");
    var before = await _readAsync(conn);
    await using (var probe = new NpgsqlCommand("SELECT _wh_lock_carried(h.token, h.acquired_at) FROM wh_lock_holdings h WHERE h.token = @t", conn)) {
      probe.Parameters.AddWithValue("t", held.Token);
      await Assert.That(await probe.ExecuteScalarAsync() is false).IsTrue().Because("nothing carries the grant");
    }
    var after = await _readAsync(conn);
    await _execAsync(conn, "ROLLBACK");
    var read = after.ToDictionary(kv => kv.Key, kv => kv.Value - before.GetValueOrDefault(kv.Key));
    var described = string.Join(", ", read.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key} {kv.Value}"));

    await Assert.That(read.Where(kv => kv.Key.StartsWith("seq ", StringComparison.Ordinal)).Sum(kv => kv.Value)).IsEqualTo(0L)
      .Because($"no event table is read end to end ({described})");
    // Each event stored since the grant is read once by the walk it belongs to; a stamped one may also be read once by the
    // unstamped walk, through the entry its row had before the stamp, until a vacuum removes it. Planning the two walks also
    // reads a few index endpoints (the join keys' and the ranges' lowest and highest entries), whatever the tables hold.
    await Assert.That(read.Where(kv => kv.Key.StartsWith("store ", StringComparison.Ordinal)).Sum(kv => kv.Value))
      .IsLessThanOrEqualTo((3L * STORED_SINCE_THE_GRANT) + PLANNER_ENDPOINT_READS)
      .Because($"the probe walks the {2 * STORED_SINCE_THE_GRANT} events stored since the grant, never the {STORED_BEFORE_THE_GRANT} before it ({described})");
    await Assert.That(read.Where(kv => kv.Key.StartsWith("body ", StringComparison.Ordinal)).Sum(kv => kv.Value))
      .IsLessThanOrEqualTo((2L * STORED_SINCE_THE_GRANT) + PLANNER_ENDPOINT_READS)
      .Because($"each event walked costs one body lookup by its key ({described})");
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  // Index entries returned by each index of the two event tables (by table: store, body), and rows read by sequential
  // scans of each table (seq), so far in this transaction.
  private static async Task<Dictionary<string, long>> _readAsync(NpgsqlConnection conn) {
    var read = new Dictionary<string, long>(StringComparer.Ordinal);
    await using var cmd = new NpgsqlCommand("""
      SELECT CASE WHEN i.indrelid = 'wh_event_store'::regclass THEN 'store ' ELSE 'body ' END || i.indexrelid::regclass::text,
             pg_stat_get_xact_tuples_returned(i.indexrelid)
      FROM pg_index i WHERE i.indrelid IN ('wh_event_store'::regclass, 'wh_event_body'::regclass)
      UNION ALL
      SELECT 'seq ' || t::regclass::text, pg_stat_get_xact_tuples_returned(t)
      FROM unnest(ARRAY['wh_event_store'::regclass, 'wh_event_body'::regclass]) t
      """, conn);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      read[reader.GetString(0)] = reader.GetInt64(1);
    }
    return read;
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

  /// <summary>
  /// #3152: an operation's holding past its lease, with a pending outbox row carrying its grant. The fence
  /// (wh_lock_assert) and the reaper (wh_lock_reap) give it one verdict, whichever runs first: the fence passes before the
  /// sweep renews it, and after.
  /// </summary>
  [Test]
  public async Task TheFenceAndTheReaper_JudgeAnExpiredButCarriedHoldingAlike_InEitherOrderAsync() {
    var store = _store();
    var fencedFirst = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("fence-first"))), default)).Grants[0];
    var reapedFirst = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(_exclusive("reap-first"))), default)).Grants[0];
    foreach (var token in new[] { fencedFirst.Token, reapedFirst.Token }) {
      _ = await _scalarAsync("INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, created_at) "
        + "VALUES (gen_random_uuid(), 'd', 'T', '{}', " + _carrying(token) + ", now())");
    }
    await _lapseAsync();

    await Assert.That(async () => await _scalarAsync("SELECT wh_lock_assert(@t)", ("t", fencedFirst.Token))).ThrowsNothing()
      .Because("the reaper renews this holding, so the fence must not call it lost before the sweep");
    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);
    await Assert.That(async () => await _scalarAsync("SELECT wh_lock_assert(@t)", ("t", reapedFirst.Token))).ThrowsNothing();

    var reasons = reaped.Holdings.ToDictionary(h => h.Token, h => h.Reason);
    await Assert.That(reasons[fencedFirst.Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(reasons[reapedFirst.Token]).IsEqualTo(LockReasons.RENEWED);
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
