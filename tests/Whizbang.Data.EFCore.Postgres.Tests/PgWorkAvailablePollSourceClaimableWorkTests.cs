// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A pull source says work is available only for work the instance could take now (#2958): an unowned row that is due,
/// in a partition the instance may take, idle-band work only once the band is admitted, or a lease of its own that ran
/// out. Work the instance already holds under a live lease is re-offered by the claim loop's own cadence, so a pull
/// source that counted it was true on every tick and woke the loop (and cut its spacing nap) for nothing; a row not yet
/// due, a withheld idle-band row and, with ownership by map, a row in another instance's partition were the same.
/// </summary>
/// <remarks>
/// Instances <c>A</c> and <c>B</c> sort in that order, so in the map [A, B] even partitions are A's and odd ones B's.
/// Every pull source here is A's.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#pull-sources</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgWorkAvailablePollSources.cs</code-under-test>
[Category("Shard3")]
public class PgWorkAvailablePollSourceClaimableWorkTests : EFCoreTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const int MINE = 2;
  private const int PEERS = 1;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");

  // --- held work is the claim loop's to re-offer, not new work ------------------------------------

  [Test]
  public async Task Outbox_OnlyRowsTheInstanceHolds_DoesNotRaiseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _outboxRowAsync(conn, stream, MINE, holder: _a, leaseSeconds: 300);

    await Assert.That(await _ticksRaisedAsync(_outboxSource())).IsEqualTo(0)
      .Because("a row the instance holds under a live lease is re-offered by every claim; it is not new work");
  }

  [Test]
  public async Task Inbox_OnlyRowsTheInstanceHolds_DoesNotRaiseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _inboxRowAsync(conn, stream, MINE, holder: _a, leaseSeconds: 300);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(0)
      .Because("a row the instance holds under a live lease is re-offered by every claim; it is not new work");
  }

  [Test]
  public async Task Perspective_OnlyEventsTheInstanceHolds_DoesNotRaiseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _perspectiveEventAsync(conn, stream, MINE, holder: _a, leaseSeconds: 300);

    await Assert.That(await _ticksRaisedAsync(_perspectiveSource())).IsEqualTo(0)
      .Because("an event the instance holds under a live lease is re-offered by every claim; it is not new work");
  }

  [Test]
  public async Task Outbox_ARowTheInstanceHoldsWhoseLeaseRanOut_RaisesAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _outboxRowAsync(conn, stream, MINE, holder: _a, leaseSeconds: -1);

    await Assert.That(await _ticksRaisedAsync(_outboxSource())).IsEqualTo(1)
      .Because("a lease of its own that ran out is work the next claim takes again");
  }

  [Test]
  public async Task Inbox_ARowTheInstanceHoldsWhoseLeaseRanOut_RaisesAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _inboxRowAsync(conn, stream, MINE, holder: _a, leaseSeconds: -1);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(1)
      .Because("a lease of its own that ran out is work the next claim renews (462)");
  }

  // --- not yet due, and the idle band while it is withheld ------------------------------------------

  [Test]
  public async Task Outbox_OnlyRowsNotYetDue_DoesNotRaiseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _outboxRowAsync(conn, stream, MINE, scheduledInSeconds: 86_400);

    await Assert.That(await _ticksRaisedAsync(_outboxSource())).IsEqualTo(0)
      .Because("a timer scheduled for tomorrow is not work the claim can take now");
  }

  [Test]
  public async Task Outbox_ARowThatCameDue_RaisesAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _outboxRowAsync(conn, stream, MINE, scheduledInSeconds: -1);

    await Assert.That(await _ticksRaisedAsync(_outboxSource())).IsEqualTo(1)
      .Because("a scheduled row whose time has come is work the claim takes now");
  }

  [Test]
  public async Task Perspective_OnlyEventsNotYetDue_DoesNotRaiseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _perspectiveEventAsync(conn, stream, MINE, scheduledInSeconds: 86_400);

    await Assert.That(await _ticksRaisedAsync(_perspectiveSource())).IsEqualTo(0)
      .Because("an event scheduled for tomorrow is not work the claim can take now");
  }

  [Test]
  public async Task Inbox_OnlyIdleBandEventsWhileTheBandIsWithheld_DoesNotRaiseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _inboxRowAsync(conn, stream, MINE, isEvent: true, priority: 450, receivedMinutesAgo: 1);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(0)
      .Because("the idle band is withheld until it has waited past its trickle bound (167); the claim would take none of it");
  }

  [Test]
  public async Task Inbox_AnIdleBandEventPastItsTrickleBound_RaisesAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _inboxRowAsync(conn, stream, MINE, isEvent: true, priority: 450, receivedMinutesAgo: 31);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(1)
      .Because("idle work older than the trickle bound (30 minutes) is admitted, so the claim takes a slice of it");
  }

  [Test]
  public async Task Inbox_AStandardEventBesideAWithheldIdleEvent_RaisesAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _ledgerAsync(conn, stream, MINE, _a);
    await _inboxRowAsync(conn, stream, MINE, isEvent: true, priority: 450, receivedMinutesAgo: 1);
    await _inboxRowAsync(conn, (Guid)TrackedGuid.New(), MINE, isEvent: true, priority: 150, receivedMinutesAgo: 1);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(1);
  }

  // --- legacy mode: another instance's stream is its work -----------------------------------------------

  [Test]
  public async Task Inbox_AnUnownedRowOnAStreamOfNoInstance_RaisesAsync() {
    await using var conn = await _openAsync();
    await _inboxRowAsync(conn, (Guid)TrackedGuid.New(), MINE);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(1)
      .Because("a new stream nobody holds yet is acquired by whichever instance's claim reaches it");
  }

  [Test]
  public async Task Perspective_AnUnownedEventOnAnotherInstancesStream_DoesNotRaiseAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _b);
    await _ledgerAsync(conn, stream, MINE, _b);
    await _perspectiveEventAsync(conn, stream, MINE);

    await Assert.That(await _ticksRaisedAsync(_perspectiveSource())).IsEqualTo(0)
      .Because("the stream is another instance's: its live stored owner takes it, not this instance");
  }

  [Test]
  public async Task Outbox_AnUnownedRowOnTheStreamOfADeadOwner_RaisesAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _b);
    await _execAsync(conn, "UPDATE wh_service_instances SET last_heartbeat_at = NOW() - INTERVAL '1 hour' WHERE instance_id = @b", ("b", _b));
    await _ledgerAsync(conn, stream, MINE, _b);
    await _outboxRowAsync(conn, stream, MINE);

    await Assert.That(await _ticksRaisedAsync(_outboxSource())).IsEqualTo(1)
      .Because("a dead ledger owner holds nothing: the acquisition takes the row (others_live counts live instances only), "
        + "so a pull source that answered no would be narrower than the claim");
  }

  [Test]
  public async Task Inbox_AnUnownedRowOnAStreamWhoseLedgerLeaseRanOut_RaisesAsync() {
    var stream = (Guid)TrackedGuid.New();
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _b);
    await _ledgerAsync(conn, stream, MINE, _b);
    await _execAsync(conn, "UPDATE wh_active_streams SET lease_expiry = NOW() - INTERVAL '1 second' WHERE stream_id = @s", ("s", stream));
    await _inboxRowAsync(conn, stream, MINE);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(1)
      .Because("a ledger owner whose lease ran out holds nothing: the acquisition takes the row (others_live counts live leases only)");
  }

  // --- ownership by map: only the partition's owner takes its work --------------------------------------

  [Test]
  public async Task Outbox_InMapMode_AnUnownedRowInAPartitionTheInstanceOwns_RaisesAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _outboxRowAsync(conn, (Guid)TrackedGuid.New(), MINE);

    await Assert.That(await _ticksRaisedAsync(_outboxSource())).IsEqualTo(1)
      .Because("in map mode a stored row names no owner in the ledger (567); the partition's owner takes it");
  }

  [Test]
  public async Task Outbox_InMapMode_AnUnownedRowInAPeersPartition_DoesNotRaiseAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _outboxRowAsync(conn, (Guid)TrackedGuid.New(), PEERS);

    await Assert.That(await _ticksRaisedAsync(_outboxSource())).IsEqualTo(0)
      .Because("only the partition's owner may take the row (wh_i_own)");
  }

  [Test]
  public async Task Inbox_InMapMode_AnUnownedRowInAPartitionTheInstanceOwns_RaisesAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _inboxRowAsync(conn, (Guid)TrackedGuid.New(), MINE);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(1)
      .Because("in map mode a stored row names no owner in the ledger (567); the partition's owner takes it");
  }

  [Test]
  public async Task Inbox_InMapMode_AnUnownedRowInAPeersPartition_DoesNotRaiseAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _inboxRowAsync(conn, (Guid)TrackedGuid.New(), PEERS);

    await Assert.That(await _ticksRaisedAsync(_inboxSource())).IsEqualTo(0)
      .Because("only the partition's owner may take the row (wh_i_own)");
  }

  [Test]
  public async Task Perspective_InMapMode_AnUnownedEventInAPartitionTheInstanceOwns_RaisesAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _perspectiveEventAsync(conn, (Guid)TrackedGuid.New(), MINE);

    await Assert.That(await _ticksRaisedAsync(_perspectiveSource())).IsEqualTo(1);
  }

  [Test]
  public async Task Perspective_InMapMode_AnUnownedEventInAPeersPartition_DoesNotRaiseAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _perspectiveEventAsync(conn, (Guid)TrackedGuid.New(), PEERS);

    await Assert.That(await _ticksRaisedAsync(_perspectiveSource())).IsEqualTo(0)
      .Because("only the partition's owner may take the event; before, any unowned event anywhere woke every instance");
  }

  [Test]
  public async Task Perspective_InMapMode_APeersLeaseThatRanOut_DoesNotRaiseAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await _perspectiveEventAsync(conn, (Guid)TrackedGuid.New(), MINE, holder: _b, leaseSeconds: -1);

    await Assert.That(await _ticksRaisedAsync(_perspectiveSource())).IsEqualTo(0)
      .Because("in map mode a peer's lapsed lease is a release that has not run yet, recovered by the release path and the claim's own cadence; "
        + "only the instance's own lapsed leases wake it");
  }

  // --- helpers ------------------------------------------------------------------------------------

  private sealed class CountingSink : ISignalSink {
    public int Received { get; private set; }
    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      Received++;
      return ValueTask.CompletedTask;
    }
  }

  private static async Task<int> _ticksRaisedAsync<TSignal>(PgWorkAvailablePollSourceBase<TSignal> source)
      where TSignal : ISignal, new() {
    var sink = new CountingSink();
    await source.StartAsync(sink);
    await source.TickForTestsAsync(CancellationToken.None);
    return sink.Received;
  }

  private (WhizbangNotificationOptions, IConfiguration, ServiceInstanceProvider) _sourceParts() => (
    new WhizbangNotificationOptions { DirectConnectionString = ConnectionString },
    new ConfigurationBuilder().AddInMemoryCollection([]).Build(),
    new ServiceInstanceProvider(_a, "utest-svc", "utest-host", processId: 1));

  private PgOutboxWorkAvailablePollSource _outboxSource() {
    var (opts, cfg, instance) = _sourceParts();
    return new PgOutboxWorkAvailablePollSource(new FakeTimeProvider(), Options.Create(opts), cfg, instance,
      NullLogger<PgOutboxWorkAvailablePollSource>.Instance);
  }

  private PgInboxWorkAvailablePollSource _inboxSource() {
    var (opts, cfg, instance) = _sourceParts();
    return new PgInboxWorkAvailablePollSource(new FakeTimeProvider(), Options.Create(opts), cfg, instance,
      NullLogger<PgInboxWorkAvailablePollSource>.Instance);
  }

  private PgPerspectiveWorkAvailablePollSource _perspectiveSource() {
    var (opts, cfg, instance) = _sourceParts();
    return new PgPerspectiveWorkAvailablePollSource(new FakeTimeProvider(), Options.Create(opts), cfg, instance,
      NullLogger<PgPerspectiveWorkAvailablePollSource>.Instance);
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>
  /// Registers A and B live and supporting ownership by map, elects A, publishes [A], turns the switch on, then publishes
  /// [A, B] and completes the handovers, so A owns the even partitions and B the odd ones.
  /// </summary>
  private static async Task _twoOwnerMapAsync(NpgsqlConnection conn) {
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
    await _publishAsync(conn, epoch, [_a, _b]);
  }

  private static Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')",
      ("inst", instance), ("metadata", SUPPORTS_MAP));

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

  /// <summary>The ledger names <paramref name="owner"/> under a live lease, as after that instance's claim.</summary>
  private static Task _ledgerAsync(NpgsqlConnection conn, Guid stream, int partition, Guid owner) =>
    _execAsync(conn, """
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES (@stream, @partition, @owner, NOW(), NOW() + INTERVAL '5 minutes')
      """, ("stream", stream), ("partition", partition), ("owner", owner));

  /// <summary>
  /// One pending outbox row on the stream; held by <paramref name="holder"/> with a lease ending
  /// <paramref name="leaseSeconds"/> from now when one is named; scheduled that many seconds from now when asked.
  /// </summary>
  private static Task _outboxRowAsync(NpgsqlConnection conn, Guid stream, int partition, Guid? holder = null,
      int leaseSeconds = 0, int? scheduledInSeconds = null) =>
    _execAsync(conn, """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number,
         instance_id, lease_expiry, scheduled_for)
      VALUES (@id, 'test-topic', 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, @partition,
              @holder::uuid, CASE WHEN @holder::uuid IS NULL THEN NULL ELSE NOW() + make_interval(secs => @lease) END,
              CASE WHEN @scheduled::int IS NULL THEN NULL ELSE NOW() + make_interval(secs => @scheduled::int) END)
      """, ("id", (Guid)TrackedGuid.New()), ("stream", stream), ("partition", partition),
      ("holder", (object?)holder ?? DBNull.Value), ("lease", (double)leaseSeconds),
      ("scheduled", (object?)scheduledInSeconds ?? DBNull.Value));

  /// <summary>One pending inbox row on the stream (a command unless <paramref name="isEvent"/>), held when a holder is named.</summary>
  private static Task _inboxRowAsync(NpgsqlConnection conn, Guid stream, int partition, Guid? holder = null,
      int leaseSeconds = 0, bool isEvent = false, int priority = 150, int receivedMinutesAgo = 1) =>
    _execAsync(conn, """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@id, 'TestHandler', 'TestMessage', '{}', '{}', NOW() - make_interval(mins => @ago), @stream, @isEvent, @priority)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, @priority, @isEvent, 0, 0, @partition, @holder::uuid,
             CASE WHEN @holder::uuid IS NULL THEN NULL ELSE NOW() + make_interval(secs => @lease) END
      FROM m
      """, ("id", (Guid)TrackedGuid.New()), ("stream", stream), ("partition", partition),
      ("holder", (object?)holder ?? DBNull.Value), ("lease", (double)leaseSeconds), ("isEvent", isEvent),
      ("priority", priority), ("ago", receivedMinutesAgo));

  /// <summary>One pending perspective event on the stream, held when a holder is named, scheduled when asked.</summary>
  private static Task _perspectiveEventAsync(NpgsqlConnection conn, Guid stream, int partition, Guid? holder = null,
      int leaseSeconds = 0, int? scheduledInSeconds = null) =>
    _execAsync(conn, """
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at,
         instance_id, lease_expiry, scheduled_for)
      VALUES (gen_random_uuid(), @stream, 'Claimable.Perspective', gen_random_uuid(), @partition, 0, 0, NOW() - INTERVAL '1 minute',
              @holder::uuid, CASE WHEN @holder::uuid IS NULL THEN NULL ELSE NOW() + make_interval(secs => @lease) END,
              CASE WHEN @scheduled::int IS NULL THEN NULL ELSE NOW() + make_interval(secs => @scheduled::int) END)
      """, ("stream", stream), ("partition", partition), ("holder", (object?)holder ?? DBNull.Value),
      ("lease", (double)leaseSeconds), ("scheduled", (object?)scheduledInSeconds ?? DBNull.Value));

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
