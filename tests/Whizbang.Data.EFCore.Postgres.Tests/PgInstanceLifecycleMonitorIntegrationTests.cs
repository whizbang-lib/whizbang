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
using Whizbang.Core.Signals;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Locks the InstanceDied publish contract: when the monitor scans <c>wh_service_instances</c>
/// and finds a pod whose <c>last_heartbeat_at</c> is older than the stale threshold (30s), it
/// publishes <see cref="InstanceDiedSignal"/> on the bus exactly once per newly-detected death.
/// This is the failover trigger for orphan takeover, so both the "no false positive when everyone
/// is healthy" and "one publish per death, not one per tick" invariants matter.
/// </summary>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
[Category("Shard3")]
public class PgInstanceLifecycleMonitorIntegrationTests : EFCoreTestBase {
  private sealed class CountingBus : ISignalBus {
    public List<Type> Published { get; } = [];
    public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      Published.Add(typeof(TSignal));
      return ValueTask.CompletedTask;
    }
    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal
      => new NoopSub();
    private sealed class NoopSub : ISignalSubscription { public void Dispose() { } }
  }

  /// <summary>Publishes by throwing — the announce path's failure and shutdown arms.</summary>
  private sealed class ThrowingBus(Exception toThrow) : ISignalBus {
    public Action OnPublish { get; init; } = static () => { };
    public int Attempts { get; private set; }
    public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      Attempts++;
      OnPublish();
      return ValueTask.FromException(toThrow);
    }
    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal
      => new NoopSub();
    private sealed class NoopSub : ISignalSubscription { public void Dispose() { } }
  }

  /// <summary>
  /// Announces deaths normally and fails the FIRST retraction (InstanceJoinedSignal) with the given
  /// exception, then succeeds: the retract path's failure and shutdown arms.
  /// </summary>
  private sealed class RetractFailingOnceBus(Exception toThrow) : ISignalBus {
    public Action OnFailure { get; init; } = static () => { };
    private bool _failed;
    public List<Type> Published { get; } = [];
    public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      if (typeof(TSignal) == typeof(InstanceJoinedSignal) && !_failed) {
        _failed = true;
        OnFailure();
        return ValueTask.FromException(toThrow);
      }
      Published.Add(typeof(TSignal));
      return ValueTask.CompletedTask;
    }
    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal
      => new NoopSub();
    private sealed class NoopSub : ISignalSubscription { public void Dispose() { } }
  }

  private async Task _insertHeartbeatAsync(Guid instanceId, TimeSpan age) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(@"
      INSERT INTO wh_service_instances (
        instance_id, service_name, host_name, process_id, started_at, last_heartbeat_at, liveness_window_seconds,
        connection_mode)
      -- #2027: a default-cadence direct instance, as its heartbeat registers it: the 150 s window the one liveness rule
      -- judges it by, and the direct connection whose alive-lock the rule reads.
      VALUES (@id, 'utest-svc', 'utest-host', 1, now() - @age, now() - @age, 150, 'direct')
      ON CONFLICT (instance_id) DO UPDATE
        SET last_heartbeat_at = EXCLUDED.last_heartbeat_at;", conn);
    cmd.Parameters.AddWithValue("id", instanceId);
    // Aged from the database clock, which the liveness rule compares against, not the host clock.
    cmd.Parameters.AddWithValue(nameof(age), age);
    await cmd.ExecuteNonQueryAsync();
  }

  private PgInstanceLifecycleMonitor _createMonitor(ISignalBus bus) {
    var opts = new WhizbangNotificationOptions { DirectConnectionString = ConnectionString };
    var cfg = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
    return new PgInstanceLifecycleMonitor(
      Options.Create(opts), cfg, bus,
      NullLogger<PgInstanceLifecycleMonitor>.Instance);
  }

  [Test]
  public async Task Tick_StaleInstance_PublishesInstanceDiedSignalAsync() {
    // Insert a heartbeat that is well past the 30s stale threshold.
    var deadId = Guid.NewGuid();
    await _insertHeartbeatAsync(deadId, TimeSpan.FromMinutes(5));

    var bus = new CountingBus();
    var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(CancellationToken.None);

    await Assert.That(bus.Published).Contains(typeof(InstanceDiedSignal))
      .Because("a stale heartbeat older than the 30s threshold must trigger InstanceDiedSignal");
  }

  [Test]
  public async Task Tick_FreshInstance_DoesNotPublishAsync() {
    // Heartbeat well inside the stale window.
    var liveId = Guid.NewGuid();
    await _insertHeartbeatAsync(liveId, TimeSpan.FromSeconds(1));

    var bus = new CountingBus();
    var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(CancellationToken.None);

    await Assert.That(bus.Published.Contains(typeof(InstanceDiedSignal))).IsFalse()
      .Because("a healthy heartbeat must not raise a false-positive death signal");
  }

  [Test]
  public async Task Tick_SameDeath_PublishesOnlyOnceAsync() {
    // Same stale row, ticked twice. The second tick must NOT republish — the monitor tracks
    // announced deaths in-process to keep observability + wh_signals growth clean.
    var deadId = Guid.NewGuid();
    await _insertHeartbeatAsync(deadId, TimeSpan.FromMinutes(5));

    var bus = new CountingBus();
    var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(CancellationToken.None);
    await monitor.TickForTestsAsync(CancellationToken.None);

    var deathCount = bus.Published.Count(t => t == typeof(InstanceDiedSignal));
    await Assert.That(deathCount).IsEqualTo(1)
      .Because("one publish per newly-detected death, not one per tick — subscribers get a clean event stream");
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_PublishFails_RetriesTheAnnouncementOnTheNextTickAsync(
      CancellationToken cancellationToken) {
    // The death is marked announced BEFORE the publish, so a failed publish has to un-mark it or
    // the pod's death is never broadcast and its owned streams are never taken over. Two ticks,
    // two attempts.
    var bus = new ThrowingBus(new InvalidOperationException("signal bus unavailable"));
    await _insertHeartbeatAsync(Guid.CreateVersion7(), TimeSpan.FromMinutes(30));
    var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(cancellationToken);
    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(bus.Attempts).IsGreaterThanOrEqualTo(2)
      .Because("an announcement that failed must be retried — otherwise the dead pod's streams "
             + "wait for a takeover signal that was already marked sent");
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_PublishCanceledByShutdown_SurfacesRatherThanRetryingAsync(
      CancellationToken cancellationToken) {
    // The failure arm un-marks the death so the next tick retries. Shutdown does not need that:
    // the loop breaks, the monitor ends, and the marked-but-unannounced death goes with the
    // object — the next process starts with an empty set and re-detects the same stale row.
    // What must not happen is the shutdown being absorbed as a publish failure, which would keep
    // the tick loop running against a bus that is going away.
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var bus = new ThrowingBus(new OperationCanceledException()) { OnPublish = stopping.Cancel };
    await _insertHeartbeatAsync(Guid.CreateVersion7(), TimeSpan.FromMinutes(30));
    using var monitor = _createMonitor(bus);

    await Assert.That(async () => await monitor.TickForTestsAsync(stopping.Token))
      .Throws<OperationCanceledException>()
      .Because("the announcement is not retryable work when the host is on its way down");
    await Assert.That(bus.Attempts).IsEqualTo(1)
      .Because("the tick stops at the first canceled publish rather than walking the rest of "
             + "the dead list on a stopping host");
  }

  /// <summary>
  /// #3445: a publish that ends canceled while nobody is stopping the monitor is a failed publish. Taken for the stop it
  /// ended the monitor; and the death, already marked as announced, would never have been announced again.
  /// </summary>
  [Test]
  [Timeout(60000)]
  public async Task Tick_PublishCanceledWithoutAStop_AnnouncesTheDeathAgainAtTheNextTickAsync(CancellationToken cancellationToken) {
    var bus = new ThrowingBus(new OperationCanceledException("the publish was given up on"));
    await _insertHeartbeatAsync(Guid.CreateVersion7(), TimeSpan.FromMinutes(30));
    using var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(cancellationToken);
    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(bus.Attempts).IsGreaterThanOrEqualTo(2);
    await Assert.That(monitor.AnnouncedDeaths).IsEmpty();
  }

  /// <summary>The stop's own cancellation inside a publish ends the hosted loop, quietly and at once.</summary>
  [Test]
  [Timeout(60000)]
  public async Task ExecuteAsync_PublishCanceledByShutdown_EndsTheTickLoopAsync(
      CancellationToken cancellationToken) {
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var bus = new ThrowingBus(new OperationCanceledException()) { OnPublish = stopping.Cancel };
    await _insertHeartbeatAsync(Guid.CreateVersion7(), TimeSpan.FromMinutes(30));
    using var monitor = _createMonitor(bus);

    await monitor.StartAsync(stopping.Token);
    await monitor.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(monitor.ExecuteTask.IsFaulted).IsFalse()
      .Because("shutdown is an orderly exit, not a crash — the cancellation must not escape the loop as a fault the host reports");
    await Assert.That(bus.Attempts).IsEqualTo(1)
      .Because("the loop stops at the first canceled publish instead of coming back around for another scan");
  }

  // ============================================================
  // Two-signal liveness (heartbeat OR alive-lock), derived threshold, reversible announcements
  // ============================================================

  /// <summary>Holds the instance's session alive-lock on a connection the caller keeps open.</summary>
  private async Task<NpgsqlConnection> _holdAliveLockAsync(Guid instanceId, CancellationToken ct) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    await using var cmd = new NpgsqlCommand("SELECT claim_instance_alive_lock(@id)", conn);
    cmd.Parameters.AddWithValue("id", instanceId);
    var held = (bool)(await cmd.ExecuteScalarAsync(ct))!;
    if (!held) {
      await conn.DisposeAsync();
      throw new InvalidOperationException("precondition: the alive-lock could not be taken");
    }
    return conn;
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_StaleHeartbeatButAliveLockHeld_DoesNotAnnounceDeathAsync(CancellationToken cancellationToken) {
    // The failure mode this closes: an instance whose heartbeat write is stuck behind a commit
    // stall is still holding its session lock, which is the primary liveness signal. Judging by
    // the timestamp alone announced it dead while it was running, and its work was handed away.
    var stuckId = Guid.CreateVersion7();
    // Past its 150 s window, inside the rule's five-minute definitive-dead cutoff, where only the lock keeps it live.
    await _insertHeartbeatAsync(stuckId, TimeSpan.FromMinutes(4));
    await using var lockHolder = await _holdAliveLockAsync(stuckId, cancellationToken);
    var bus = new CountingBus();
    var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(bus.Published.Contains(typeof(InstanceDiedSignal))).IsFalse()
      .Because("a held session lock means the process is alive whatever its last timestamp says; the monitor must ask the one liveness rule, not compare timestamps");
    await Assert.That(monitor.AnnouncedDeaths.Contains(stuckId)).IsFalse();
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_ADirectInstanceFortySecondsLateWithoutItsLock_IsAnnouncedDeadAsync(CancellationToken cancellationToken) {
    // Owner decision on #2022: a direct instance whose alive-lock is gone is taken over one beat (30 s) after its last
    // heartbeat, not at its 150 s window, so a hard crash hands its work over about as fast as before.
    var goneId = Guid.CreateVersion7();
    await _insertHeartbeatAsync(goneId, TimeSpan.FromSeconds(40));
    var bus = new CountingBus();
    var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(monitor.AnnouncedDeaths.Contains(goneId)).IsTrue()
      .Because("a direct instance without its lock is live for one beat only; forty seconds is past it");
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_APooledInstanceFortySecondsLate_IsNotDeadInsideItsWindowAsync(CancellationToken cancellationToken) {
    // Under the old 30 s constant this row was a corpse. An instance behind a transaction pooler cannot hold the lock,
    // so the rule judges it by the window it declares from its own cadence, and one late beat is late, not missing.
    var lateId = Guid.CreateVersion7();
    await _insertHeartbeatAsync(lateId, TimeSpan.FromSeconds(40));
    await _makePooledAsync(lateId, windowSeconds: 90);
    var bus = new CountingBus();
    var monitor = _createMonitor(bus);

    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(bus.Published.Contains(typeof(InstanceDiedSignal))).IsFalse()
      .Because("forty seconds is inside the 90 second window a pooled instance declares");
    await Assert.That(monitor.StaleThreshold).IsEqualTo(TimeSpan.FromSeconds(150));
  }

  private async Task _makePooledAsync(Guid instanceId, int windowSeconds) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "UPDATE wh_service_instances SET connection_mode = 'pooled', liveness_window_seconds = @w WHERE instance_id = @id", conn);
    cmd.Parameters.AddWithValue("id", instanceId);
    cmd.Parameters.AddWithValue("w", windowSeconds);
    await cmd.ExecuteNonQueryAsync();
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_AnnouncedInstanceBeatsAgain_RetractsWithInstanceJoinedAsync(CancellationToken cancellationToken) {
    // A false announcement must be reversible. When a heartbeat lands after the death was
    // published, the monitor publishes InstanceJoined so subscribers that reassigned the
    // instance's work can let it back in, and forgets the death so a later real one is announced.
    var id = Guid.CreateVersion7();
    await _insertHeartbeatAsync(id, TimeSpan.FromMinutes(10));
    var bus = new CountingBus();
    var monitor = _createMonitor(bus);
    await monitor.TickForTestsAsync(cancellationToken);
    await Assert.That(monitor.AnnouncedDeaths.Contains(id)).IsTrue().Because("precondition: the stale row was announced");

    await _insertHeartbeatAsync(id, TimeSpan.Zero);
    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(bus.Published).Contains(typeof(InstanceJoinedSignal))
      .Because("the retraction is the same signal a fresh instance raises, so subscribers need no new handler");
    await Assert.That(monitor.AnnouncedDeaths.Contains(id)).IsFalse()
      .Because("once retracted, the same instance dying for real later must be announced again");
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_RetractionPublishFails_ReArmsTheRetractionForTheNextTickAsync(CancellationToken cancellationToken) {
    // A retraction that cannot be published must not be forgotten: the death stays announced so the
    // next tick tries again, otherwise a subscriber that reassigned the instance's work never lets it back in.
    var id = Guid.CreateVersion7();
    await _insertHeartbeatAsync(id, TimeSpan.FromMinutes(10));
    var bus = new RetractFailingOnceBus(new InvalidOperationException("signal transport down"));
    var monitor = _createMonitor(bus);
    await monitor.TickForTestsAsync(cancellationToken);
    await Assert.That(monitor.AnnouncedDeaths.Contains(id)).IsTrue().Because("precondition: the stale row was announced");

    await _insertHeartbeatAsync(id, TimeSpan.Zero);
    await monitor.TickForTestsAsync(cancellationToken);
    await Assert.That(monitor.AnnouncedDeaths.Contains(id)).IsTrue()
      .Because("the failed retraction re-arms the announcement so the next tick retries it");
    await Assert.That(bus.Published.Contains(typeof(InstanceJoinedSignal))).IsFalse();

    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(bus.Published).Contains(typeof(InstanceJoinedSignal))
      .Because("the retry on the next tick publishes the retraction");
    await Assert.That(monitor.AnnouncedDeaths.Contains(id)).IsFalse();
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_RetractionCanceledByShutdown_SurfacesRatherThanRetryingAsync(CancellationToken cancellationToken) {
    var id = Guid.CreateVersion7();
    await _insertHeartbeatAsync(id, TimeSpan.FromMinutes(10));
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var bus = new RetractFailingOnceBus(new OperationCanceledException("shutting down")) { OnFailure = stopping.Cancel };
    var monitor = _createMonitor(bus);
    await monitor.TickForTestsAsync(cancellationToken);
    await _insertHeartbeatAsync(id, TimeSpan.Zero);

    await Assert.That(async () => await monitor.TickForTestsAsync(stopping.Token))
      .Throws<OperationCanceledException>()
      .Because("shutdown is not a transport failure to retry; it ends the tick loop");
  }

  /// <summary>#3445: a retraction canceled without a stop is retried, as one that failed is.</summary>
  [Test]
  [Timeout(60000)]
  public async Task Tick_RetractionCanceledWithoutAStop_IsRetriedAtTheNextTickAsync(CancellationToken cancellationToken) {
    var id = Guid.CreateVersion7();
    await _insertHeartbeatAsync(id, TimeSpan.FromMinutes(10));
    var bus = new RetractFailingOnceBus(new OperationCanceledException("the publish was given up on"));
    using var monitor = _createMonitor(bus);
    await monitor.TickForTestsAsync(cancellationToken);
    await _insertHeartbeatAsync(id, TimeSpan.Zero);

    await monitor.TickForTestsAsync(cancellationToken);
    await monitor.TickForTestsAsync(cancellationToken);

    await Assert.That(bus.Published).Contains(typeof(InstanceJoinedSignal));
    await Assert.That(monitor.AnnouncedDeaths.Contains(id)).IsFalse();
  }

  [Test]
  [Timeout(60000)]
  public async Task Tick_RetractedThenDeadAgain_AnnouncesASecondTimeAsync(CancellationToken cancellationToken) {
    var id = Guid.CreateVersion7();
    await _insertHeartbeatAsync(id, TimeSpan.FromMinutes(10));
    var bus = new CountingBus();
    var monitor = _createMonitor(bus);
    await monitor.TickForTestsAsync(cancellationToken);
    await _insertHeartbeatAsync(id, TimeSpan.Zero);
    await monitor.TickForTestsAsync(cancellationToken);

    await _insertHeartbeatAsync(id, TimeSpan.FromMinutes(10));
    await monitor.TickForTestsAsync(cancellationToken);

    var deaths = bus.Published.Count(t => t == typeof(InstanceDiedSignal));
    await Assert.That(deaths).IsEqualTo(2)
      .Because("dead, back, dead again is two deaths; the retraction cleared the first");
  }
}
