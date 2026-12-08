// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Integration tests for the Postgres work-available pull sources — each source's detection
/// query must return true when an unclaimed row exists for the pod's instance in the target
/// table, and false otherwise. Verifies the SQL against a real database and the SignalBus
/// dispatch through <c>TickForTestsAsync</c>.
/// </summary>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
[Category("Shard3")]
public class PgWorkAvailablePollSourceIntegrationTests : EFCoreTestBase {
  private sealed class CountingSink : ISignalSink {
    public int Received { get; private set; }
    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      Received++;
      return ValueTask.CompletedTask;
    }
  }

  private (PgOutboxWorkAvailablePollSource Source, IServiceInstanceProvider Instance) _createOutboxSource() {
    var opts = new WhizbangNotificationOptions { DirectConnectionString = ConnectionString };
    var cfg = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
    var instance = new ServiceInstanceProvider(Guid.NewGuid(), "utest-svc", "utest-host", processId: 1);
    var source = new PgOutboxWorkAvailablePollSource(
      TimeProvider.System, Options.Create(opts), cfg, instance,
      NullLogger<PgOutboxWorkAvailablePollSource>.Instance);
    return (source, instance);
  }

  private (PgInboxWorkAvailablePollSource Source, IServiceInstanceProvider Instance) _createInboxSource() {
    var opts = new WhizbangNotificationOptions { DirectConnectionString = ConnectionString };
    var cfg = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
    var instance = new ServiceInstanceProvider(Guid.NewGuid(), "utest-svc", "utest-host", processId: 1);
    var source = new PgInboxWorkAvailablePollSource(
      TimeProvider.System, Options.Create(opts), cfg, instance,
      NullLogger<PgInboxWorkAvailablePollSource>.Instance);
    return (source, instance);
  }

  private (PgPerspectiveWorkAvailablePollSource Source, IServiceInstanceProvider Instance) _createPerspectiveSource() {
    var opts = new WhizbangNotificationOptions { DirectConnectionString = ConnectionString };
    var cfg = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
    var instance = new ServiceInstanceProvider(Guid.NewGuid(), "utest-svc", "utest-host", processId: 1);
    var source = new PgPerspectiveWorkAvailablePollSource(
      TimeProvider.System, Options.Create(opts), cfg, instance,
      NullLogger<PgPerspectiveWorkAvailablePollSource>.Instance);
    return (source, instance);
  }

  private async Task _pinStreamToInstanceAsync(Guid streamId, Guid instanceId, int? leaseSeconds = null) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(@"
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, created_at, last_activity_at, lease_expiry)
      VALUES (@stream_id, 0, @instance_id, NOW(), NOW(),
              CASE WHEN @lease::int IS NULL THEN NULL ELSE NOW() + make_interval(secs => @lease::int) END)
      ON CONFLICT (stream_id) DO UPDATE
        SET assigned_instance_id = EXCLUDED.assigned_instance_id,
            last_activity_at = NOW();", conn);
    cmd.Parameters.AddWithValue("stream_id", streamId);
    cmd.Parameters.AddWithValue("instance_id", instanceId);
    cmd.Parameters.AddWithValue("lease", (object?)leaseSeconds ?? DBNull.Value);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task _registerLiveInstanceAsync(Guid instanceId) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(@"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'utest-peer', 'utest-host', 2, NOW(), NOW(), '{}'::jsonb);", conn);
    cmd.Parameters.AddWithValue("id", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task _insertOutboxRowAsync(Guid streamId) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(@"
      INSERT INTO wh_outbox (message_id, message_type, event_data, metadata, status, created_at, stream_id, partition_number, failure_reason)
      VALUES (gen_random_uuid(), 'utest-msg', '{}'::jsonb, '{}'::jsonb, 0, NOW(), @stream_id, 0, 0);", conn);
    cmd.Parameters.AddWithValue("stream_id", streamId);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task _insertInboxRowAsync(Guid streamId) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(@"
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
        VALUES (gen_random_uuid(), 'utest-handler', 'utest-msg', '{}'::jsonb, '{}'::jsonb, NOW(), @stream_id)
        RETURNING message_id, stream_id, received_at, priority, is_event
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, partition_number, failure_reason)
      SELECT message_id, stream_id, received_at, priority, is_event, 0, 0, 0 FROM m;", conn);
    cmd.Parameters.AddWithValue("stream_id", streamId);
    await cmd.ExecuteNonQueryAsync();
  }

  [Test]
  public async Task Outbox_NoWork_TickDoesNotRaiseAsync() {
    var (source, _) = _createOutboxSource();
    var sink = new CountingSink();
    await source.StartAsync(sink);

    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(sink.Received).IsEqualTo(0);
  }

  [Test]
  public async Task Outbox_WorkForMyInstance_TickRaisesAsync() {
    var (source, instance) = _createOutboxSource();
    var streamId = Guid.NewGuid();
    await _pinStreamToInstanceAsync(streamId, instance.InstanceId);
    await _insertOutboxRowAsync(streamId);

    var sink = new CountingSink();
    await source.StartAsync(sink);
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(sink.Received).IsEqualTo(1);
  }

  [Test]
  public async Task Outbox_WorkForOtherInstance_TickDoesNotRaiseAsync() {
    var (source, _) = _createOutboxSource();
    var otherInstance = Guid.NewGuid();
    var streamId = Guid.NewGuid();
    // #2958: the other instance is live and holds the stream under a live ledger lease, as an instance draining the stream
    // does. A ledger owner that is dead or whose lease ran out holds nothing, and the acquisition takes its rows.
    await _registerLiveInstanceAsync(otherInstance);
    await _pinStreamToInstanceAsync(streamId, otherInstance, leaseSeconds: 300);
    await _insertOutboxRowAsync(streamId);

    var sink = new CountingSink();
    await source.StartAsync(sink);
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(sink.Received).IsEqualTo(0)
      .Because("the poll source must scope detection to its own instance; other instances' work is not this pod's business");
  }

  [Test]
  public async Task Inbox_WorkForMyInstance_TickRaisesAsync() {
    var (source, instance) = _createInboxSource();
    var streamId = Guid.NewGuid();
    await _pinStreamToInstanceAsync(streamId, instance.InstanceId);
    await _insertInboxRowAsync(streamId);

    var sink = new CountingSink();
    await source.StartAsync(sink);
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(sink.Received).IsEqualTo(1);
  }

  [Test]
  public async Task Inbox_NoWork_TickDoesNotRaiseAsync() {
    var (source, _) = _createInboxSource();
    var sink = new CountingSink();
    await source.StartAsync(sink);

    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(sink.Received).IsEqualTo(0);
  }

  [Test]
  public async Task Perspective_NoWork_TickDoesNotRaiseAsync() {
    var (source, _) = _createPerspectiveSource();
    var sink = new CountingSink();
    await source.StartAsync(sink);

    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(sink.Received).IsEqualTo(0);
  }

  /// <summary>
  /// #2915: a probe whose query the database answers reports the database available, so an instance that found it
  /// unavailable (here, after a refused connection) closes its shared backoff window on the first answer.
  /// </summary>
  [Test]
  public async Task AnsweredProbe_ReportsTheDatabaseAvailableToTheSharedStateAsync() {
    var availability = new Whizbang.Core.Workers.DatabaseAvailability(
      new Whizbang.Core.Workers.DatabaseAvailabilityOptions(), new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
    availability.ReportFailure(new PostgresException("too many clients already", "FATAL", "FATAL", "53300"));
    var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
    var source = new PgOutboxWorkAvailablePollSource(
      clock, Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString }),
      new ConfigurationBuilder().AddInMemoryCollection([]).Build(),
      new ServiceInstanceProvider(Guid.NewGuid(), "utest-svc", "utest-host", processId: 1),
      NullLogger<PgOutboxWorkAvailablePollSource>.Instance) {
      DatabaseAvailability = new WindowPassed(availability),
    };
    await source.StartAsync(new CountingSink());

    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(availability.IsAvailable).IsTrue()
      .Because("the probe's query reached the database, so the instance's shared state is available again");
  }

  /// <summary>The shared state with its window already passed, so the probe connects instead of waiting.</summary>
  private sealed class WindowPassed(Whizbang.Core.Workers.DatabaseAvailability inner) : Whizbang.Core.Workers.IDatabaseAvailability {
    public bool IsAvailable => inner.IsAvailable;
    public TimeSpan WaitBeforeAttempt => TimeSpan.Zero;
    public event Action<bool>? AvailabilityChanged { add => inner.AvailabilityChanged += value; remove => inner.AvailabilityChanged -= value; }
    public TimeSpan ReportFailure(Exception exception) => inner.ReportFailure(exception);
    public void ReportSuccess() => inner.ReportSuccess();
  }
}
