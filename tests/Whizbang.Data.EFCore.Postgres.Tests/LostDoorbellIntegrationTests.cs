// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Work whose doorbell was lost is claimed within a second, however long the instance has been calm and while it is busy
/// with other work (#3495): the real claim loop over the real store, on a clock the test moves. Before it, the work waited
/// for the loop's nap and its wait for a wake to run out, up to about 20 seconds.
/// </summary>
/// <remarks>
/// The gate reports NOTIFY healthy throughout and nothing listens, which is how a listening connection that died
/// unnoticed looks to the claim loop. Time moves only to the end of a pause the loop has started, so each claim is
/// attributed to what caused it.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#one-second-between-claims</docs>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorker.cs</code-under-test>
[Category("Shard3")]
public class LostDoorbellIntegrationTests : EFCoreTestBase {
  private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);
  private static readonly TimeSpan _patience = TimeSpan.FromSeconds(60);

  /// <summary>A partition of the instance under test: its id sorts before any peer's, so it ranks first of two.</summary>
  private const int MINE = 0;
  /// <summary>A partition of the second of two instances.</summary>
  private const int PEERS = 1;

  [Test]
  [Arguments("outbox", false)]
  [Arguments("inbox", false)]
  [Arguments("perspective", false)]
  [Arguments("outbox", true)]
  [Arguments("inbox", true)]
  [Arguments("perspective", true)]
  public async Task WorkStoredWhileCalm_WhoseDoorbellNeverArrives_IsClaimedWithinASecondAsync(string kind, bool senderRings) {
    await using var host = await _calmHostAsync();
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync(kind, stream, senderRings);

    var (batch, waited) = await host.NextBatchAsync();

    await Assert.That(_streams(batch, kind)).IsEquivalentTo([stream]);
    await Assert.That(waited).IsLessThanOrEqualTo(_second);
  }

  /// <summary>New work can lose its doorbell while this instance still holds other work it keeps offering to its drains.</summary>
  [Test]
  [Arguments("outbox")]
  [Arguments("inbox")]
  [Arguments("perspective")]
  public async Task WorkStoredWhileOtherWorkIsOfferedAgain_WhoseDoorbellNeverArrives_IsClaimedWithinASecondAsync(string kind) {
    await using var host = await _calmHostAsync();
    var held = (Guid)TrackedGuid.New();
    await _storeAsync(kind, held, senderRings: false);
    for (var i = 0; i < 20; i++) {
      var (again, _) = await host.NextBatchAsync();
      await Assert.That(_streams(again, kind)).IsEquivalentTo([held]);
    }
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync(kind, stream, senderRings: false);

    var (batch, waited) = await host.NextBatchAsync();

    await Assert.That(_streams(batch, kind)).Contains(stream);
    await Assert.That(waited).IsLessThanOrEqualTo(_second);
  }

  /// <summary>More rows than one claim reads, none of which anything can take now, stand in front of this instance's one.</summary>
  [Test]
  [Arguments("outbox", "held by a peer")]
  [Arguments("inbox", "held by a peer")]
  [Arguments("perspective", "held by a peer")]
  [Arguments("outbox", "withheld")]
  [Arguments("inbox", "withheld")]
  [Arguments("perspective", "withheld")]
  [Arguments("outbox", "not yet due")]
  [Arguments("inbox", "not yet due")]
  [Arguments("perspective", "not yet due")]
  public async Task WorkBehindADeepBacklog_IsClaimedWithinASecondAsync(string kind, string front) {
    await using var host = await _calmHostAsync();
    await _storeInFrontAsync(kind, front, count: 500);
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync(kind, stream, senderRings: false);

    var (batch, waited) = await host.NextBatchAsync();

    await Assert.That(_streams(batch, kind)).IsEquivalentTo([stream]);
    await Assert.That(waited).IsLessThanOrEqualTo(_second);
  }

  /// <summary>
  /// The accepted limit without ownership by map: rows name no owner there, so at its smallest window a claim reads the
  /// oldest 200 unowned rows, and a live peer's fill them. The row is claimed once the peer has caught up.
  /// </summary>
  [Test]
  [Arguments("outbox")]
  [Arguments("perspective")]
  public async Task WithoutOwnershipByMap_BehindAPeersDeepUnownedBacklog_TheRowWaitsForThePeerAsync(string kind) {
    await using var host = await _calmHostAsync();
    await _storeInFrontAsync(kind, "a peer's, unowned", count: 500);
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync(kind, stream, senderRings: false);
    var claims = host.Claims;
    for (var i = 0; i < 3; i++) {
      await host.EndPauseAsync();
      await host.AtTheStartOfAPauseAsync();
    }
    var whileThePeerIsBehind = (Claims: host.Claims - claims, host.HasBatch);
    await _peerCatchesUpAsync(kind);

    var (batch, waited) = await host.NextBatchAsync();

    await Assert.That(whileThePeerIsBehind).IsEqualTo((3, false));
    await Assert.That(_streams(batch, kind)).IsEquivalentTo([stream]);
    await Assert.That(waited).IsLessThanOrEqualTo(_second);
  }

  /// <summary>
  /// The inbox is not stuck behind a peer's unowned rows: an instance with nothing of its own takes those too, oldest
  /// first, and so works its way to its own row.
  /// </summary>
  [Test]
  public async Task WithoutOwnershipByMap_BehindAPeersDeepUnownedInbox_TheCalmInstanceTakesThePeersRowsAsync() {
    await using var host = await _calmHostAsync();
    await _storeInFrontAsync("inbox", "a peer's, unowned", count: 500);
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync("inbox", stream, senderRings: false);

    var (batch, waited) = await host.NextBatchAsync();

    await Assert.That(batch.InboxStreamIds).IsNotEmpty();
    await Assert.That(batch.InboxStreamIds).DoesNotContain(stream).Because("older rows go first");
    await Assert.That(waited).IsLessThanOrEqualTo(_second);
  }

  /// <summary>An instance claims every second for as long as it runs, so a claim that finds nothing must leave nothing behind.</summary>
  [Test]
  public async Task AClaimThatFindsNothing_WritesNothing_AndLocksNoRowAsync() {
    await using var host = await _calmHostAsync(); // registers the instance, as a running service is
    await using var conn = await _openAsync();
    await using var transaction = await conn.BeginTransactionAsync();

    var claimed = await conn.ExecuteScalarAsync<long>("""
      SELECT count(*) FROM claim_work(p_instance_id => @id, p_service_name => 'svc', p_host_name => 'host', p_process_id => 1, p_drain_stores => TRUE)
      """, new { id = host.InstanceId });
    var wrote = await conn.ExecuteScalarAsync<bool>("SELECT pg_current_xact_id_if_assigned() IS NOT NULL");

    await Assert.That(claimed).IsEqualTo(0);
    await Assert.That(wrote).IsFalse().Because("PostgreSQL gives a transaction an id at its first write or row lock");
  }

  /// <summary>
  /// The store holds a doorbell back for at most its window while the loop lingers for longer, so no held-back doorbell
  /// outlives the polling that covers it. Shorten the linger or widen the window past it and work waits unannounced.
  /// </summary>
  [Test]
  public async Task TheDrainLinger_OutlastsTheLongestHoldBackAsync() {
    await using var conn = await _openAsync();
    var holdBackSeconds = await conn.ExecuteScalarAsync<int>(
      "SELECT COALESCE((SELECT setting_value::int FROM wh_settings WHERE setting_key = 'notify_debounce_seconds'), 7)");

    await Assert.That(new ClaimWorkerOptions().NotifyDrainLingerSeconds).IsGreaterThan(holdBackSeconds);
  }

  // ===== Helpers =====

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static List<Guid> _streams(WorkBatch batch, string kind) =>
    kind switch { "outbox" => batch.OutboxStreamIds, "inbox" => batch.InboxStreamIds, _ => batch.PerspectiveStreamIds };

  private async Task _peerCatchesUpAsync(string kind) {
    await using var conn = await _openAsync();
    await conn.ExecuteAsync(
      $"UPDATE {(kind == "outbox" ? "wh_outbox" : "wh_perspective_events")} SET processed_at = NOW() WHERE partition_number = @partition",
      new { partition = PEERS });
  }

  /// <summary>Rows nothing can take now. The outbox has no idle band; what it withholds is a row waiting to be coalesced.</summary>
  private async Task _storeInFrontAsync(string kind, string front, int count) {
    await using var conn = await _openAsync();
    var peer = (Guid)TrackedGuid.New();
    await conn.ExecuteAsync("SELECT record_heartbeat(@peer, 'svc', 'other-host', 2, '{}'::jsonb, NULL, NULL, NULL, 'pooled')", new { peer });
    var (holder, lease, due, priority, group) = front switch {
      "held by a peer" => ((Guid?)peer, "NOW() + INTERVAL '5 minutes'", "NULL", 150, "NULL"),
      "not yet due" => (null, "NULL", "NOW() + INTERVAL '1 day'", 150, "NULL"),
      "a peer's, unowned" => (null, "NULL", "NULL", 150, "NULL"),
      _ => (null, "NULL", "NULL", 450, "'group'"),
    };
    var sql = kind switch {
      "outbox" => $"""
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id,
          partition_number, instance_id, lease_expiry, scheduled_for, coalesce_group)
        SELECT gen_random_uuid(), 'topic', 'TestEvent', '[]', '[]', 0, 0, NOW() - INTERVAL '5 minutes', gen_random_uuid(), @partition,
               @holder::uuid, {lease}, {due}, {group}
        FROM generate_series(1, @count) n
        """,
      "inbox" => $"""
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
          SELECT gen_random_uuid(), 'TestHandler', 'TestMessage', '[]', '[]', NOW() - INTERVAL '5 minutes', gen_random_uuid(), TRUE, {priority}
          FROM generate_series(1, @count) n
          RETURNING message_id, stream_id, received_at)
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
          instance_id, lease_expiry, scheduled_for)
        SELECT m.message_id, m.stream_id, m.received_at, {priority}, TRUE, 0, 0, @partition, @holder::uuid, {lease}, {due} FROM m
        """,
      _ => $"""
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
          created_at, priority, instance_id, lease_expiry, scheduled_for)
        SELECT gen_random_uuid(), gen_random_uuid(), 'P', gen_random_uuid(), @partition, 0, 0, NOW() - INTERVAL '5 minutes', {priority},
               @holder::uuid, {lease}, {due}
        FROM generate_series(1, @count) n
        """,
    };
    await conn.ExecuteAsync(sql, new { holder, count, partition = front == "a peer's, unowned" ? PEERS : MINE });
  }

  private async Task _storeAsync(string kind, Guid stream, bool senderRings) {
    await using var conn = await _openAsync();
    var sql = kind switch {
      "outbox" => """
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
        VALUES (gen_random_uuid(), 'topic', 'TestEvent', '{}', '{}', 0, 0, NOW(), @stream, @partition)
        """,
      "inbox" => """
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
          VALUES (gen_random_uuid(), 'TestHandler', 'TestMessage', '{}', '{}', NOW(), @stream, FALSE, 150)
          RETURNING message_id, stream_id, received_at)
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
        SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 0, 0, @partition FROM m
        """,
      _ => """
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
        VALUES (gen_random_uuid(), @stream, 'P', gen_random_uuid(), @partition, 0, 0, NOW())
        """,
    };
    await conn.ExecuteAsync(sql, new { stream, partition = MINE });
    if (senderRings) {
      // The ring the sender sends after its commit; nobody is listening.
      await conn.ExecuteAsync("SELECT notify_instance_owners(@kind, ARRAY[@stream]::uuid[])", new { kind, stream });
    }
  }

  /// <summary>Builds the queues' indexes that a running service builds after its migrations.</summary>
  private async Task _buildIntakeIndexesAsync() {
    await using var conn = await _openAsync();
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes
        .Where(i => i.Table is "wh_outbox" or "wh_inbox_state" or "wh_perspective_events")) {
      _ = await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
  }

  /// <summary>A host whose claim loop has found nothing for a hundred claims, at the start of a pause.</summary>
  private async Task<Host> _calmHostAsync() {
    await _buildIntakeIndexesAsync();
    var host = new Host(CreateDbContext, (Guid)TrackedGuid.New());
    await host.StartAsync();
    for (var i = 0; i < 100; i++) {
      await host.EndPauseAsync();
    }
    await host.AtTheStartOfAPauseAsync();
    return host;
  }

  private sealed class Host : IAsyncDisposable {
    private readonly PauseClock _clock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ServiceProvider _services;
    private readonly ClaimWorker _worker;
    private readonly Channel<(WorkBatch Batch, DateTimeOffset At)> _batches = Channel.CreateUnbounded<(WorkBatch, DateTimeOffset)>();
    private readonly CountingCoordinator _coordinator;
    private readonly FailureLog _log = new();
    private TimeSpan? _pause;

    public Host(Func<WorkCoordinationDbContext> createContext, Guid instanceId) {
      InstanceId = instanceId;
      _coordinator = new CountingCoordinator(createContext);
      var services = new ServiceCollection();
      services.TryAddWhizbangDefaults();
      services.AddSingleton<IWorkCoordinator>(_coordinator);
      _services = services.BuildServiceProvider();
      _worker = new ClaimWorker(
        scopeFactory: _services.GetRequiredService<IServiceScopeFactory>(),
        instanceProvider: new ServiceInstanceProvider(instanceId, "svc", "host", processId: 1),
        notificationListener: new NoOpWorkNotificationListener(),
        options: Options.Create(new ClaimWorkerOptions()),
        logger: _log,
        outboxChannel: new WorkChannelWriter(),
        inboxChannel: new InboxChannelWriter(),
        perspectiveChannel: new PerspectiveChannelWriter(),
        perspectiveDrainChannel: new PerspectiveDrainChannel(),
        outboxDrainChannel: new OutboxDrainChannel(),
        inboxDrainChannel: new InboxDrainChannel(),
        signalingGate: new HealthyGate(),
        pinnedPool: NoOpPinnedConnectionPool.Instance,
        signalBus: new SignalBus([], []),
        timeProvider: _clock);
      _worker.OnBatchClaimed += batch => _batches.Writer.TryWrite((batch, _clock.GetUtcNow()));
    }

    public Guid InstanceId { get; }
    public int Claims => _coordinator.Claims;
    public bool HasBatch => _batches.Reader.TryPeek(out _);

    public Task StartAsync() => _worker.StartAsync(_stop.Token);

    /// <summary>Completes once the loop is pausing, so what the test does next happens in the middle of a pause.</summary>
    public async Task AtTheStartOfAPauseAsync() => _pause ??= await _clock.Pauses.Reader.ReadAsync().AsTask().WaitAsync(_patience);

    /// <summary>Moves time to the end of the pause the loop is in, or is about to start.</summary>
    public async Task EndPauseAsync() {
      await AtTheStartOfAPauseAsync();
      var pause = _pause!.Value;
      _pause = null;
      _clock.Advance(pause);
    }

    /// <summary>Runs the loop until a claim finds work; returns it and how long that took on the loop's clock.</summary>
    public async Task<(WorkBatch Batch, TimeSpan Waited)> NextBatchAsync() {
      var from = _clock.GetUtcNow();
      while (_clock.GetUtcNow() - from < _patience) {
        await EndPauseAsync();
        await AtTheStartOfAPauseAsync(); // the claim the pause led to has been made and judged
        if (_batches.Reader.TryRead(out var found)) {
          return (found.Batch, found.At - from);
        }
      }
      throw new TimeoutException($"No claim found work in a minute of the loop's time. Failed claims: {_log}");
    }

    public async ValueTask DisposeAsync() {
      await _stop.CancelAsync();
      await _worker.StopAsync(CancellationToken.None);
      _worker.Dispose();
      await _services.DisposeAsync();
      _stop.Dispose();
    }
  }

  /// <summary>Keeps what went wrong inside the loop, which carries on after a failed claim.</summary>
  private sealed class FailureLog : ILogger<ClaimWorker> {
    private readonly ConcurrentQueue<string> _failures = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (exception is not null) {
        _failures.Enqueue(exception.ToString());
      }
    }
    public override string ToString() => _failures.IsEmpty ? "none" : string.Join("; ", _failures.Distinct());
  }

  /// <summary>
  /// A fake clock that reports each pause of the loop, once its timer is armed: nothing else keeps time on this clock, and
  /// time moved before the timer is armed would be lost to the pause.
  /// </summary>
  private sealed class PauseClock : FakeTimeProvider {
    public Channel<TimeSpan> Pauses { get; } = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      if (period == Timeout.InfiniteTimeSpan && dueTime > TimeSpan.Zero) {
        Pauses.Writer.TryWrite(dueTime);
      }
      return timer;
    }
  }

  /// <summary>The store's own claim and registration, counted; nothing else is asked of it here.</summary>
  private sealed class CountingCoordinator(Func<WorkCoordinationDbContext> createContext) : IWorkCoordinator {
    private int _claims;

    public int Claims => Volatile.Read(ref _claims);

    public async Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      _ = Interlocked.Increment(ref _claims);
      await using var context = createContext();
      return await _store(context).ClaimWorkAsync(request, cancellationToken);
    }

    public async Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) {
      await using var context = createContext();
      return await _store(context).RecordHeartbeatAsync(request, cancellationToken);
    }

    private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _store(WorkCoordinationDbContext context) =>
      new(context, JsonContextRegistry.CreateCombinedOptions());

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private sealed class HealthyGate : INotifySignalingGate {
    public bool IsAvailable => true;
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged { add { /* never raised */ } remove { /* never raised */ } }
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
  }
}
