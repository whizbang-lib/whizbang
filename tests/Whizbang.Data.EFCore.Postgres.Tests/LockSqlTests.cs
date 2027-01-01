// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2714: the lock tables as the operating mode uses them (migration 871). A held capability is an exclusive holding
/// with no lease; a message that needs it parks on the key in place of its completion (its inbox row kept whole, the
/// claim's attempt refunded), a later message of its stream parks behind it, and a release hands the key to the
/// waiters, whose messages return to the inbox in order, each stream's run taken by one re-dispatcher.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
[Category("Shard2")]
public class LockSqlTests : EFCoreTestBase {
  private const string LOCK = "whizbang.capability";
  private static readonly Guid _instance = Guid.Parse("11111111-1111-4111-8111-111111111111");

  private PgOperatingStateStore _store() => new(
    Options.Create(new WhizbangNotificationOptions()),
    new ConfigurationBuilder().Build(),
    new DriverConnectionStringFallback(ConnectionString));

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private long _arrival;

  /// <summary>A claimed inbox row (leased to an instance, one attempt charged), as the claim leaves it.</summary>
  private async Task<Guid> _claimedAsync(Guid? streamId, int attempts = 1) {
    var messageId = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await using var cmd = new NpgsqlCommand("""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, arrival_position)
        VALUES (@msg, 'TestHandler', 'TestEvent', '{"n":1}', '{"k":"v"}', NOW(), @stream, @arrival)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
                                  instance_id, lease_expiry)
      SELECT message_id, stream_id, received_at, priority, is_event, 3, @attempts, 0, @instance, NOW() + INTERVAL '5 minutes' FROM m
      """, conn);
    cmd.Parameters.AddWithValue("msg", messageId);
    cmd.Parameters.Add(new NpgsqlParameter("stream", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)streamId ?? DBNull.Value });
    cmd.Parameters.AddWithValue("arrival", ++_arrival);
    cmd.Parameters.AddWithValue(nameof(attempts), attempts);
    cmd.Parameters.AddWithValue("instance", _instance);
    _ = await cmd.ExecuteNonQueryAsync();
    return messageId;
  }

  private async Task<object?> _scalarAsync(string sql, Guid? id = null) {
    await using var conn = await _openAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    if (id is { } value) {
      cmd.Parameters.AddWithValue(nameof(id), value);
    }
    return await cmd.ExecuteScalarAsync();
  }

  private async Task<bool> _trueAsync(string sql, Guid? id = null) => await _scalarAsync(sql, id) is true;

  [Test]
  public async Task HoldAcquire_ReturnsTheKeysHolding_AndANewTokenAfterARelease_WithHistoryAsync() {
    var store = _store();

    var first = await store.AcquireHoldAsync(LOCK, "", "billing.email", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var again = await store.AcquireHoldAsync(LOCK, "", "billing.email", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var released = await store.ReleaseAsync(first, "billing.email is Allow in operating mode Normal", "operating-mode", CancellationToken.None);
    var stale = await store.ReleaseAsync(first, "again", "operating-mode", CancellationToken.None);
    var next = await store.AcquireHoldAsync(LOCK, "", "billing.email", LockHolderKind.OperatingMode, _instance, CancellationToken.None);

    await Assert.That(again).IsEqualTo(first);
    await Assert.That(released).IsTrue();
    await Assert.That(stale).IsFalse();
    await Assert.That(next).IsGreaterThan(first);
    await Assert.That(await _scalarAsync(
      $"SELECT reason || '|' || actor FROM wh_lock_history WHERE token = {first}")).IsEqualTo("billing.email is Allow in operating mode Normal|operating-mode");
    await Assert.That(await _trueAsync(
      $"SELECT lease_expires_at = 'infinity' AND holder_kind = 3 AND mode = 1 FROM wh_lock_holdings WHERE token = {next}")).IsTrue();
    await Assert.That(await _scalarAsync(
      $"SELECT exclusive_token FROM wh_locks WHERE lock_name = '{LOCK}' AND lock_key = 'billing.email'")).IsEqualTo(next);
  }

  [Test]
  public async Task Park_KeepsTheRowAsItWas_RefundsTheAttempt_AndRedispatchRestoresItAsync() {
    var store = _store();
    var stream = (Guid)TrackedGuid.New();
    var token = await store.AcquireHoldAsync(LOCK, "", "cap.park", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var messageId = await _claimedAsync(stream, attempts: 3);

    var parked = await store.ParkInboxMessageAsync(messageId, LOCK, "cap.park", null, _instance, CancellationToken.None);

    await Assert.That(parked).IsTrue();
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_inbox WHERE message_id = @id", messageId)).IsEqualTo(0L);
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_dead_letters WHERE source_id = @id", messageId)).IsEqualTo(0L);
    await Assert.That(await _trueAsync(
      "SELECT granted_token IS NULL AND waiter_kind = 1 AND mode = 0 AND stream_id IS NOT NULL AND inbox_order IS NOT NULL AND deadline = 'infinity' "
      + "FROM wh_lock_waiters WHERE parked_message_id = @id", messageId)).IsTrue();
    var summary = await store.ParkedAsync(CancellationToken.None);
    await Assert.That(summary.Streams).Contains(stream);
    await Assert.That(summary.OldestParkedAt.HasValue).IsTrue();
    // Still held: nothing is re-dispatched.
    await Assert.That(await store.RedispatchParkedAsync(10, CancellationToken.None)).DoesNotContain(messageId);

    _ = await store.ReleaseAsync(token, "returned", "operating-mode", CancellationToken.None);
    var returned = await store.RedispatchParkedAsync(10, CancellationToken.None);

    await Assert.That(returned).Contains(messageId);
    await Assert.That(await _scalarAsync(
      "SELECT event_data::text || '|' || metadata::text FROM wh_inbox WHERE message_id = @id", messageId)).IsEqualTo("{\"n\": 1}|{\"k\": \"v\"}");
    await Assert.That(await _trueAsync(
      "SELECT attempts = 2 AND instance_id IS NULL AND lease_expiry IS NULL AND status = 3 AND processed_at IS NULL "
      + "FROM wh_inbox_state WHERE message_id = @id", messageId)).IsTrue();
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_lock_waiters WHERE parked_message_id = @id", messageId)).IsEqualTo(0L);
    // Idempotent: a second re-dispatch returns nothing more.
    await Assert.That(await store.RedispatchParkedAsync(10, CancellationToken.None)).DoesNotContain(messageId);
  }

  [Test]
  public async Task ALaterMessageOfAParkedStream_ParksBehindIt_AndReturnsInOrderAsync() {
    var store = _store();
    var stream = (Guid)TrackedGuid.New();
    var token = await store.AcquireHoldAsync(LOCK, "", "cap.follow", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var head = await _claimedAsync(stream);
    var follower = await _claimedAsync(stream);
    var otherStream = await _claimedAsync((Guid)TrackedGuid.New());
    var noStream = await _claimedAsync(null);

    _ = await store.ParkInboxMessageAsync(head, LOCK, "cap.follow", null, _instance, CancellationToken.None);
    var behind = await store.ParkInboxMessageAsync(follower, null, null, null, _instance, CancellationToken.None);
    var notBehindAnything = await store.ParkInboxMessageAsync(otherStream, null, null, null, _instance, CancellationToken.None);
    var noStreamToFollow = await store.ParkInboxMessageAsync(noStream, null, null, null, _instance, CancellationToken.None);
    var gone = await store.ParkInboxMessageAsync((Guid)TrackedGuid.New(), LOCK, "cap.follow", null, _instance, CancellationToken.None);

    await Assert.That(behind).IsTrue();
    await Assert.That(notBehindAnything).IsFalse();
    await Assert.That(noStreamToFollow).IsFalse();
    await Assert.That(gone).IsFalse();
    await Assert.That(await _scalarAsync("SELECT lock_key FROM wh_lock_waiters WHERE parked_message_id = @id", follower)).IsEqualTo("cap.follow");

    _ = await store.ReleaseAsync(token, "returned", "operating-mode", CancellationToken.None);
    var returned = await store.RedispatchParkedAsync(10, CancellationToken.None);

    await Assert.That(returned.Where(id => id == head || id == follower)).IsEquivalentTo([head, follower],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AStreamParkedOnTwoKeys_ReturnsOnlyAsFarAsItsReleasedKeysAllowAsync() {
    var store = _store();
    var stream = (Guid)TrackedGuid.New();
    var first = await store.AcquireHoldAsync(LOCK, "", "cap.first", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var second = await store.AcquireHoldAsync(LOCK, "", "cap.second", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var onFirst = await _claimedAsync(stream);
    var onSecond = await _claimedAsync(stream);
    _ = await store.ParkInboxMessageAsync(onFirst, LOCK, "cap.first", null, _instance, CancellationToken.None);
    _ = await store.ParkInboxMessageAsync(onSecond, LOCK, "cap.second", null, _instance, CancellationToken.None);

    // The later message's key is still held: the stream returns only as far as its first message.
    _ = await store.ReleaseAsync(first, "first returned", "operating-mode", CancellationToken.None);
    var partly = await store.RedispatchParkedAsync(10, CancellationToken.None);
    await Assert.That(partly).Contains(onFirst);
    await Assert.That(partly).DoesNotContain(onSecond);

    // With the first key held again and the second released, the second message is its stream's first and returns.
    _ = await store.ReleaseAsync(second, "second returned", "operating-mode", CancellationToken.None);
    await Assert.That(await store.RedispatchParkedAsync(10, CancellationToken.None)).Contains(onSecond);
  }

  [Test]
  public async Task Release_HandsOffToTheKeysWaiters_InRequestOrder_AndAStaleTokenIsANoOpAsync() {
    var store = _store();
    var token = await store.AcquireHoldAsync(LOCK, "", "cap.handoff", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var before = await _claimedAsync(null);
    var after = await _claimedAsync(null);
    _ = await store.ParkInboxMessageAsync(before, LOCK, "cap.handoff", null, _instance, CancellationToken.None);
    // An exclusive waiter (a later slice's) queued between two shared ones: shared requests behind it wait (writer preference).
    _ = await _scalarAsync(
      "INSERT INTO wh_lock_waiters (request_seq, lock_name, scope_key, lock_key, mode, waiter_kind, priority, requested_at, deadline) "
      + $"VALUES (nextval('wh_lock_tokens'), '{LOCK}', '', 'cap.handoff', 1, 0, 0, now(), 'infinity') RETURNING 1");
    _ = await store.ParkInboxMessageAsync(after, LOCK, "cap.handoff", null, _instance, CancellationToken.None);

    _ = await store.ReleaseAsync(token, "returned", "operating-mode", CancellationToken.None);

    await Assert.That(await _trueAsync(
      "SELECT granted_token IS NOT NULL AND pickup_expires_at IS NULL FROM wh_lock_waiters WHERE parked_message_id = @id", before)).IsTrue();
    await Assert.That(await _trueAsync(
      "SELECT granted_token IS NULL FROM wh_lock_waiters WHERE parked_message_id = @id", after)).IsTrue();
    await Assert.That(await _scalarAsync(
      "SELECT count(*) FROM wh_lock_waiters WHERE lock_key = 'cap.handoff' AND mode = 1 AND granted_token IS NULL")).IsEqualTo(1L);
  }

  [Test]
  public async Task Park_OnAKeyNobodyHolds_IsGrantedAtOnceAsync() {
    var store = _store();
    var messageId = await _claimedAsync(null);

    _ = await store.ParkInboxMessageAsync(messageId, LOCK, "cap.unheld", null, _instance, CancellationToken.None);

    await Assert.That(await store.RedispatchParkedAsync(10, CancellationToken.None)).Contains(messageId);
  }

  [Test]
  public async Task TwoRedispatchersAtOnce_ReturnEveryMessageOnce_EachStreamWholeAsync() {
    var store = _store();
    var token = await store.AcquireHoldAsync(LOCK, "", "cap.race", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var streams = new[] { (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New() };
    var parked = new List<(Guid Message, Guid? Stream)>();
    foreach (var stream in streams) {
      for (var i = 0; i < 3; i++) {
        var id = await _claimedAsync(stream);
        _ = await store.ParkInboxMessageAsync(id, i == 0 ? LOCK : null, i == 0 ? "cap.race" : null, null, _instance, CancellationToken.None);
        parked.Add((id, stream));
      }
    }
    for (var i = 0; i < 2; i++) {
      var id = await _claimedAsync(null);
      _ = await store.ParkInboxMessageAsync(id, LOCK, "cap.race", null, _instance, CancellationToken.None);
      parked.Add((id, null));
    }
    _ = await store.ReleaseAsync(token, "returned", "operating-mode", CancellationToken.None);

    var both = await Task.WhenAll(
      store.RedispatchParkedAsync(100, CancellationToken.None), store.RedispatchParkedAsync(100, CancellationToken.None));
    var remaining = await store.RedispatchParkedAsync(100, CancellationToken.None);

    var all = both.SelectMany(b => b).Concat(remaining).ToList();
    var mine = parked.Select(p => p.Message).ToHashSet();
    await Assert.That(all.Count(mine.Contains)).IsEqualTo(parked.Count);
    await Assert.That(all.Where(mine.Contains).Distinct().Count()).IsEqualTo(parked.Count);
    foreach (var stream in streams) {
      var run = parked.Where(p => p.Stream == stream).Select(p => p.Message).ToList();
      // One re-dispatcher took the stream's whole run, in order.
      var taker = new[] { both[0], both[1], remaining }.Single(r => r.Contains(run[0]));
      await Assert.That(taker.Where(run.Contains)).IsEquivalentTo(run, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
  }

  [Test]
  public async Task Status_ListsEachHoldingWithItsWaiters_AndTheOldestAsync() {
    var store = _store();
    var token = await store.AcquireHoldAsync(LOCK, "", "cap.status", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var idle = await store.AcquireHoldAsync(LOCK, "", "cap.idle", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    _ = await store.ParkInboxMessageAsync(await _claimedAsync(null), LOCK, "cap.status", null, _instance, CancellationToken.None);
    _ = await store.ParkInboxMessageAsync(await _claimedAsync(null), LOCK, "cap.status", null, _instance, CancellationToken.None);
    // A holding with no recorded instance (another kind's).
    _ = await _scalarAsync(
      "WITH k AS (INSERT INTO wh_locks (lock_name, scope_key, lock_key, kind, permits) VALUES ('other.lock', '', 'k', 0, 1) ON CONFLICT DO NOTHING RETURNING 1) "
      + "INSERT INTO wh_lock_holdings (token, lock_name, scope_key, lock_key, mode, holder_kind, priority, acquired_at, lease, lease_expires_at) "
      + "VALUES (nextval('wh_lock_tokens'), 'other.lock', '', 'k', 1, 0, 0, now(), INTERVAL '1 minute', now() + INTERVAL '1 minute') RETURNING 1");

    var mine = await store.ListHoldingsAsync(LOCK, CancellationToken.None);
    var all = await store.ListHoldingsAsync(null, CancellationToken.None);

    var held = mine.Single(h => h.Token == token);
    await Assert.That(held.Waiters).IsEqualTo(2);
    await Assert.That(held.OldestWaiterAt.HasValue).IsTrue();
    await Assert.That(held.HolderKind).IsEqualTo(LockHolderKind.OperatingMode);
    await Assert.That(held.Mode).IsEqualTo(LockMode.Exclusive);
    await Assert.That(held.HolderInstanceId).IsEqualTo(_instance);
    await Assert.That(mine.Single(h => h.Token == idle).OldestWaiterAt).IsNull();
    await Assert.That(all.Single(h => h.LockName == "other.lock").HolderInstanceId).IsNull();
    await Assert.That(mine.Any(h => h.LockName == "other.lock")).IsFalse();

    await Assert.That(await store.ForceReleaseAsync(token, "operator-1", "drill over", CancellationToken.None)).IsTrue();
    await Assert.That(await _scalarAsync($"SELECT reason || '|' || actor FROM wh_lock_history WHERE token = {token}"))
      .IsEqualTo("forced: drill over|operator-1");
    await Assert.That(async () => await store.ForceReleaseAsync(token, " ", "r", CancellationToken.None)).Throws<ArgumentException>();
    await Assert.That(async () => await store.ForceReleaseAsync(token, "a", " ", CancellationToken.None)).Throws<ArgumentException>();
  }

  [Test]
  public async Task Parked_WithNothingParked_IsEmptyAsync() {
    // Each test has a database of its own, so nothing is parked here.
    var store = _store();

    var parked = await store.ParkedAsync(CancellationToken.None);

    await Assert.That(parked.Messages).IsEqualTo(0);
    await Assert.That(parked.OldestParkedAt).IsNull();
    await Assert.That(parked.Streams).IsEmpty();
  }

  /// <summary>
  /// A host that registers its own duty elector keeps the role registration out, and with it the clock that registration
  /// supplies; a host with no clock of its own then gets locks on the system clock. The age of the oldest parked message is
  /// read on that clock against the time the database parked it, so it is near zero; on any other clock (a test clock at
  /// the epoch, say) it would be decades off.
  /// </summary>
  [Test]
  public async Task TheDriverRegistration_ForAHostWithItsOwnElectorAndNoClock_GivesTheLocksTheSystemClockAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<Whizbang.Core.Startup.IDutyElector>(new HostElector());
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddWhizbangPostgresCoordination(ConnectionString);
    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetService<TimeProvider>()).IsNull()
      .Because("precondition: the host's elector keeps the role registration, and the clock it supplies, out");

    var locks = provider.GetRequiredService<OperatingModeLocks>();
    _ = await locks.ParkAsync(await _claimedAsync(null), "cap.registered", null, CancellationToken.None);
    await locks.RefreshAsync(CancellationToken.None);

    await Assert.That(locks.Parked.Messages).IsEqualTo(1).Because("precondition: the message is parked and counted");
    await Assert.That(locks.OldestAge).IsBetween(TimeSpan.FromMinutes(-1), TimeSpan.FromHours(1))
      .Because($"the locks read the system clock against the database's park time ({locks.OldestAge})");
  }

  /// <summary>A host's own duty elector, which grants nothing; only its registration matters here.</summary>
  private sealed class HostElector : Whizbang.Core.Startup.IDutyElector {
    public Task<Whizbang.Core.Startup.DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) =>
      Task.FromResult(Whizbang.Core.Startup.DutyAttempt.Lost(Whizbang.Core.Startup.DutyRefusal.Contended, "the host's own"));
  }

  [Test]
  public async Task TheDriverRegistration_ParksThroughTheOperatingModesLocks_RecordingTheInstanceAsync() {
    var instance = (Guid)TrackedGuid.New();
    var withInstance = new ServiceCollection();
    withInstance.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instance, "svc", "host", 1));
    withInstance.AddSingleton(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
    withInstance.AddLogging();
    withInstance.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    withInstance.AddWhizbangPostgresCoordination(ConnectionString);
    await using var named = withInstance.BuildServiceProvider();
    var anonymous = new ServiceCollection();
    anonymous.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    anonymous.AddWhizbangPostgresCoordination(ConnectionString);
    await using var unnamed = anonymous.BuildServiceProvider();

    var locks = named.GetRequiredService<OperatingModeLocks>();
    // #1390: the operator's surface is the named-lock engine's; it routes the operating mode's own holdings to it.
    await Assert.That(named.GetRequiredService<ILockAdmin>()).IsTypeOf<LockAdministration>();
    await Assert.That(named.GetServices<IOperatingModeGate>()).Contains(locks);
    await Assert.That(named.GetServices<Whizbang.Core.Health.IWhizbangHealthSource>()).Contains(locks);

    var first = await _claimedAsync(null);
    var second = await _claimedAsync(null);
    _ = await locks.ParkAsync(first, "cap.registered", null, CancellationToken.None);
    _ = await unnamed.GetRequiredService<OperatingModeLocks>().ParkAsync(second, "cap.registered", null, CancellationToken.None);

    await Assert.That(await _scalarAsync("SELECT waiter_instance_id FROM wh_lock_waiters WHERE parked_message_id = @id", first)).IsEqualTo(instance);
    await Assert.That(await _scalarAsync("SELECT waiter_instance_id FROM wh_lock_waiters WHERE parked_message_id = @id", second)).IsEqualTo(Guid.Empty);

    // The host starts the locks at the Coordinate stage; started, they reconcile. Nothing declares cap.registered, so
    // its holding is kept (an undeclared capability is never taken to have returned) and both messages stay parked.
    var hosted = named.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
      .OfType<Whizbang.Core.Startup.StartupStageGatedService<OperatingModeLocks>>().Single();
    await Assert.That(hosted.Inner).IsSameReferenceAs(locks);
    await Assert.That(hosted.Stage).IsEqualTo(Whizbang.Core.Startup.StartupStage.Coordinate);
    // Resolved first (which reconciles through the gate), so the reconcile awaited below is the started service's own,
    // after it has subscribed to the lock signals.
    _ = await named.GetRequiredService<IOperatingState>().EnsureResolvedAsync();
    var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    locks.Reconciled += () => reconciled.TrySetResult();
    await locks.StartAsync(CancellationToken.None);
    await reconciled.Task;
    await locks.StopAsync(CancellationToken.None);
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_inbox WHERE message_id = @id", first)).IsEqualTo(0L);
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_lock_waiters WHERE lock_key = 'cap.registered'")).IsEqualTo(2L);
    // The operating mode's holding of a capability that still holds is refused through the operator's surface too.
    var token = (long)(await _scalarAsync("SELECT token FROM wh_lock_holdings WHERE lock_key = 'cap.registered'"))!;
    await Assert.That(async () => await named.GetRequiredService<ILockAdmin>().ForceReleaseAsync(token, "ops", "try", CancellationToken.None))
      .Throws<InvalidOperationException>();
  }

  [Test]
  public async Task TheReverse_ReturnsEveryParkedMessageToTheInbox_BeforeTheLockTablesGoAsync() {
    var store = _store();
    _ = await store.AcquireHoldAsync(LOCK, "", "cap.reverse", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var messageId = await _claimedAsync((Guid)TrackedGuid.New(), attempts: 2);
    _ = await store.ParkInboxMessageAsync(messageId, LOCK, "cap.reverse", null, _instance, CancellationToken.None);
    var down = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres.MigrationReversals.871_FleetRequestsTheFleetViewAndTheDryRunLedgerArePersisted.down.sql")
      ?? throw new InvalidOperationException("871 ships its reverse");
    using var reader = new StreamReader(down);
    var sql = Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal));

    await using (var conn = await _openAsync()) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      _ = await cmd.ExecuteNonQueryAsync();
    }

    await Assert.That(await _trueAsync(
      "SELECT s.attempts = 1 AND s.instance_id IS NULL FROM wh_inbox i JOIN wh_inbox_state s USING (message_id) WHERE i.message_id = @id",
      messageId)).IsTrue();
    await Assert.That(await _scalarAsync(
      "SELECT count(*) FROM pg_class WHERE relname IN ('wh_locks', 'wh_lock_holdings', 'wh_lock_waiters', 'wh_lock_history', 'wh_lock_tokens')"))
      .IsEqualTo(0L);
    // Applied again (or where the tables never were), it changes nothing and does not fail.
    await using (var conn = await _openAsync()) {
      await using var again = new NpgsqlCommand(sql, conn);
      _ = await again.ExecuteNonQueryAsync();
    }
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_inbox WHERE message_id = @id", messageId)).IsEqualTo(1L);
  }

  [Test]
  public async Task Park_OfAnInboxRowWithNoWorkState_ParksNothing_AndKeepsTheRowAsync() {
    var store = _store();
    var messageId = await _claimedAsync(null);
    _ = await _scalarAsync("DELETE FROM wh_inbox_state WHERE message_id = @id RETURNING 1", messageId);

    var parked = await store.ParkInboxMessageAsync(messageId, LOCK, "cap.stateless", null, _instance, CancellationToken.None);

    await Assert.That(parked).IsFalse();
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_inbox WHERE message_id = @id", messageId)).IsEqualTo(1L);
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_lock_waiters")).IsEqualTo(0L);
  }

  [Test]
  public async Task AForcedReleaseWhileTheCapabilityHolds_ReturnsAMessageOnce_AndItsNextParkHoldsTheKeyAgainAsync() {
    var store = _store();
    var stream = (Guid)TrackedGuid.New();
    var token = await store.AcquireHoldAsync(LOCK, "", "cap.forced", LockHolderKind.OperatingMode, _instance, CancellationToken.None);
    var messageId = await _claimedAsync(stream);
    _ = await store.ParkInboxMessageAsync(messageId, LOCK, "cap.forced", LockHolderKind.OperatingMode, _instance, CancellationToken.None);

    // Released behind the operating mode's back (direct to the store): the key is handed off and the message returns.
    _ = await store.ReleaseAsync(token, "released by hand", "operator-1", CancellationToken.None);
    await Assert.That(await store.RedispatchParkedAsync(10, CancellationToken.None)).Contains(messageId);

    // Delivered again while the capability still holds, it parks again: the park holds the key again in the same
    // transaction, so the message waits (nothing to re-dispatch) instead of bouncing back to the inbox.
    _ = await _scalarAsync("UPDATE wh_inbox_state SET attempts = attempts + 1, instance_id = @id WHERE message_id = @id RETURNING 1", messageId);
    var parked = await store.ParkInboxMessageAsync(messageId, LOCK, "cap.forced", LockHolderKind.OperatingMode, _instance, CancellationToken.None);

    await Assert.That(parked).IsTrue();
    await Assert.That(await store.RedispatchParkedAsync(10, CancellationToken.None)).IsEmpty();
    var holding = (await store.ListHoldingsAsync(LOCK, CancellationToken.None)).Single(h => h.LockKey == "cap.forced");
    await Assert.That(holding.Token).IsNotEqualTo(token);
    await Assert.That(holding.HolderKind).IsEqualTo(LockHolderKind.OperatingMode);
    await Assert.That(holding.Waiters).IsEqualTo(1);

    // A park that names no holder kind (another kind of waiter) on a key nobody holds is still granted at once.
    _ = await store.ReleaseAsync(holding.Token, "returned", "operating-mode", CancellationToken.None);
    var other = await _claimedAsync(null);
    _ = await store.ParkInboxMessageAsync(other, LOCK, "cap.forced.other", null, _instance, CancellationToken.None);
    await Assert.That(await store.RedispatchParkedAsync(10, CancellationToken.None)).Contains(other);
  }
}
