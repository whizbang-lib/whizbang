// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Tests.PostgresNotifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Coverage-round tests for <see cref="PgSharedNotifyConnection"/> paths that need a live
/// Postgres session: one bad LISTEN not taking down the others, the alive-lock's two failure
/// shapes (already held elsewhere vs. the claim function missing), and the keepalive actually
/// running during an idle period.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgSharedNotifyConnection.cs</code-under-test>
[Category("Shard1")]
public class PgSharedNotifyConnectionCoverageTests : EFCoreTestBase {

  private PgSharedNotifyConnection _sharedConnection(
      ILogger<PgSharedNotifyConnection> logger, IServiceInstanceProvider? instanceProvider = null,
      TimeProvider? timeProvider = null) {
    var cfg = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
    return new PgSharedNotifyConnection(
      Options.Create(new WhizbangNotificationOptions {
        DirectConnectionString = ConnectionString,
        SignalingMode = WorkSignalingMode.ListenNotify,
        SelfTestTimeout = TimeSpan.FromSeconds(5),
      }),
      cfg,
      instanceProvider ?? new ServiceInstanceProvider(cfg),
      logger,
      connectionStringFallback: null,
      timeProvider: timeProvider);
  }

  /// <summary>
  /// Blocks until <paramref name="gate"/> reports available, via the availability event rather
  /// than a poll — the transition is a real event this class fires exactly once per change.
  /// </summary>
  private static async Task _awaitAvailableAsync(
      PgSharedNotifyConnection gate, CancellationToken cancellationToken) {
    if (gate.IsAvailable) {
      return;
    }
    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void OnChanged(bool available) {
      if (available) {
        tcs.TrySetResult();
      }
    }
    gate.OnAvailabilityChanged += OnChanged;
    try {
      if (gate.IsAvailable) {
        return;
      }
      await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
    } finally {
      gate.OnAvailabilityChanged -= OnChanged;
    }
  }

  /// <summary>
  /// Reads the shared connection's own backend row until it shows a completed keepalive: a
  /// <c>SELECT 1</c> as the last statement, with the session back to <c>idle</c>.
  /// </summary>
  /// <remarks>
  /// Both facts are transient in opposite directions. The session is <c>active</c> for as long as a
  /// round trip is in flight, and <c>query</c> holds whatever ran last — so a single sample can catch
  /// a healthy keepalive mid-flight and read it as a failure. Polling converges on the state the test
  /// is actually asserting, and a keepalive that never runs still fails, by exhausting the window.
  /// </remarks>
  private async Task<(bool Found, string LastQuery, string State)> _awaitKeepaliveObservedAsync(
      string appName, CancellationToken cancellationToken) {
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
    (bool Found, string LastQuery, string State) last = (false, string.Empty, string.Empty);

    while (DateTime.UtcNow < deadline) {
      await using var admin = new NpgsqlConnection(ConnectionString);
      await admin.OpenAsync(cancellationToken);
      await using var cmd = admin.CreateCommand();
      cmd.CommandText =
        "SELECT query, state FROM pg_stat_activity WHERE application_name = @appName";
      cmd.Parameters.AddWithValue("@appName", appName);
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

      if (await reader.ReadAsync(cancellationToken)) {
        last = (true, reader.GetString(0), reader.GetString(1));
        if (last.State == "idle" && last.LastQuery.Contains("SELECT 1", StringComparison.Ordinal)) {
          return last;
        }
      }

      await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
    }

    // Whatever was last seen, so a failure reports the real state rather than an empty one.
    return last;
  }

  // A subscriber's channel name is producer-controlled, and PgSharedNotifyConnection never
  // sanitizes it before splicing it into `LISTEN "{channel}"`. If a bad name (or a bug in a
  // caller building one) threw the resync pass off its feet instead of being caught per
  // channel, one unrelated bad subscription would silently stop this pod from LISTENing on
  // EVERY channel it owns -- every other consumer on the pod would stop receiving
  // notifications, with no indication why.
  [Test]
  [Timeout(60000)]
  public async Task SyncListens_OneChannelHasMalformedName_OtherChannelStillListensAsync(
      CancellationToken cancellationToken) {
    var logger = new CapturingLogger();
    using var shared = _sharedConnection(logger);

    var goodChannel = $"wh_cov_good_{Guid.NewGuid():N}";
    // The embedded double-quote is never escaped by PgSharedNotifyConnection before it builds
    // LISTEN "{channel}", so this turns into invalid SQL and the LISTEN attempt must fail.
    var badChannel = $"wh_cov_bad_{Guid.NewGuid():N}\"x";
    using var goodHandle = shared.Subscribe(new NoopSubscription(goodChannel));
    using var badHandle = shared.Subscribe(new NoopSubscription(badChannel));

    await shared.StartAsync(cancellationToken);
    try {
      var goodListened = shared.WaitForChannelListenedAsync(goodChannel, cancellationToken);
      var badLogged = logger.WaitForCountAsync(9, 1, TimeSpan.FromSeconds(15), cancellationToken);
      await goodListened.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
      var badMessages = await badLogged;

      await Assert.That(shared.ListenedChannelsForTesting).Contains(goodChannel)
        .Because("a malformed channel elsewhere must not stop this pod from listening on "
               + "every other, well-formed channel");
      await Assert.That(shared.ListenedChannelsForTesting).DoesNotContain(badChannel)
        .Because("a channel whose LISTEN never succeeded must not be reported as listened");
      await Assert.That(badMessages[0].Message).Contains(badChannel)
        .Because("the failure log must name the exact channel that failed so an operator can "
               + "trace it back to the subscriber that produced the bad name");
    } finally {
      await shared.StopAsync(CancellationToken.None);
    }
  }

  // HeartbeatWorker reads IsAliveLockHeld to choose the fast (5 s) vs. slow (60 s) heartbeat
  // cadence. If a session that lost the race for the advisory lock quietly believed it held it
  // anyway, a duplicate-startup pod would take the fast cadence on false pretenses -- and worse,
  // peers reading is_instance_alive() would see the lock held by a DIFFERENT session than the
  // one actually reporting itself alive, defeating the sub-second death detection the lock
  // exists for.
  [Test]
  [Timeout(60000)]
  public async Task AliveLock_AlreadyHeldByAnotherSession_ReportsNotAcquiredAsync(
      CancellationToken cancellationToken) {
    var sharedInstanceProvider = new ServiceInstanceProvider(
      Guid.NewGuid(), "coverage-svc", "coverage-host", Environment.ProcessId);

    var loggerA = new CapturingLogger();
    using var gateA = _sharedConnection(loggerA, sharedInstanceProvider);
    await gateA.StartAsync(cancellationToken);
    try {
      await _awaitAvailableAsync(gateA, cancellationToken);
      await Assert.That(gateA.IsAliveLockHeld).IsTrue()
        .Because("nothing else holds the lock yet, so the first session must claim it");

      var loggerB = new CapturingLogger();
      using var gateB = _sharedConnection(loggerB, sharedInstanceProvider);
      await gateB.StartAsync(cancellationToken);
      try {
        await _awaitAvailableAsync(gateB, cancellationToken);
        var messages = await loggerB.WaitForCountAsync(100, 1, TimeSpan.FromSeconds(15), cancellationToken);

        await Assert.That(gateB.IsAliveLockHeld).IsFalse()
          .Because("a second session claiming the same instance id's lock must be told it "
                 + "does not hold it, not silently believe it does");
        await Assert.That(messages[0].Message).Contains("duplicate-startup")
          .Because("losing the lock race must be reported, not swallowed -- an operator "
                 + "watching logs needs to see the duplicate-startup race happened at all");
      } finally {
        await gateB.StopAsync(CancellationToken.None);
      }
    } finally {
      await gateA.StopAsync(CancellationToken.None);
    }
  }

  // Npgsql's WaitAsync can miss a cancellation that lands while it is entering its read: it checks
  // the token, then re-arms the read's own cancellation source, and re-arming discards a cancel
  // delivered in between. The wait then sits on the socket until the server sends something, which
  // for an idle LISTEN connection may be never. A stop that relied on canceling the wait never
  // finished: a host shutting down would hang, and AliveLock_AlreadyHeldByAnotherSession, which
  // stops its gates the moment they come up, timed out in CI with no failure of its own.
  [Test]
  [Timeout(60000)]
  public async Task Stop_WhileTheWaitMissesItsCancellation_StillCompletesAsync(
      CancellationToken cancellationToken) {
    var logger = new CapturingLogger();
    using var gate = _sharedConnection(logger);
    var channel = $"wh_cov_missed_stop_{Guid.NewGuid():N}";
    var subscriber = new CountingSubscription(channel);
    using var handle = gate.Subscribe(subscriber);
    var parked = new TaskCompletionSource<(NpgsqlConnection Connection, Task Wait)>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    // A wait that ignores its token: the missed cancellation, made certain instead of rare.
    gate.WaitForMessageAsync = (conn, _, _) => {
      var wait = PgNotificationWait.WaitIgnoringCancellationAsync(conn, CancellationToken.None);
      parked.TrySetResult((conn, wait));
      return wait;
    };
    await gate.StartAsync(cancellationToken);
    await _awaitAvailableAsync(gate, cancellationToken);
    var (listenConnection, abandonedWait) = await parked.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    listenConnection.StateChange += (_, change) => {
      if (change.CurrentState == System.Data.ConnectionState.Closed) {
        closed.TrySetResult();
      }
    };

    var stop = gate.StopAsync(CancellationToken.None);
    try {
      await stop.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
    } catch (TimeoutException) {
      Assert.Fail("StopAsync never completed: the dispatch loop is still parked in a wait that "
                + "did not see the stop. It logged: " + string.Join(" | ", logger.AllMessages()));
    }
    var openAfterStop = listenConnection.State == System.Data.ConnectionState.Open;

    // The abandoned wait is still reading. A notification now reaches it, ends it, and must reach
    // no subscriber: the connection was stopped.
    await using (var notifier = new NpgsqlConnection(ConnectionString)) {
      await notifier.OpenAsync(cancellationToken);
      await using var notify = new NpgsqlCommand("SELECT pg_notify(@channel, 'after-stop')", notifier);
      notify.Parameters.AddWithValue("channel", channel);
      await notify.ExecuteNonQueryAsync(cancellationToken);
    }
    await abandonedWait.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
    await closed.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

    await Assert.That(gate.IsAvailable).IsFalse()
      .Because("the loop must have left and reported the shutdown, not merely been abandoned");
    await Assert.That(openAfterStop).IsTrue()
      .Because("the connection is not disposed under a read still in flight on it");
    await Assert.That(subscriber.Deliveries).IsEqualTo(0)
      .Because("no subscriber is called from a connection after it was stopped");
  }

  // #2155: a resync wakes the parked wait by canceling its token, and Npgsql can lose that cancel
  // the same way it lost the stop (#2150). The wait then sat on the idle socket, so a subscription
  // made after the connection came up was never LISTENed and every notification on it was lost.
  // The wait carries a timeout, which Npgsql cannot lose, and the pass after it times out drains the
  // resync latch. #2291: that timeout was the keepalive interval (30 s by default), and every channel
  // subscribed behind the lost wake waited that long. It is now the short resync recheck, so a lost
  // wake costs at most one recheck, whatever the keepalive interval is.
  [Test]
  [Timeout(60000)]
  public async Task Resync_WhoseWakeIsLost_IsListenedOnceTheWaitTimesOutAsync(
      CancellationToken cancellationToken) {
    var logger = new CapturingLogger();
    using var gate = _sharedConnection(logger);
    var waits = new ScriptedWaits();
    gate.WaitForMessageAsync = waits.WaitAsync;
    await gate.StartAsync(cancellationToken);
    try {
      await _awaitAvailableAsync(gate, cancellationToken);
      var firstWait = await waits.NextParkedAsync(cancellationToken);
      var channel = $"wh_cov_lost_resync_{Guid.NewGuid():N}";
      using var handle = gate.Subscribe(new NoopSubscription(channel));
      var listenedWhileParked = gate.ListenedChannelsForTesting.Contains(channel);

      firstWait.Completion.SetResult(false);
      await gate.WaitForChannelListenedAsync(channel, cancellationToken)
        .WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

      await Assert.That(listenedWhileParked).IsFalse()
        .Because("the wait ignores its token, so the resync's cancel is lost and nothing has LISTENed yet");
      await Assert.That(firstWait.Timeout).IsEqualTo(PgSharedNotifyConnection.ResyncRecheckInterval)
        .Because("with the default 30 s keepalive the wait is bounded by the resync recheck, so a lost wake "
               + "waits one recheck rather than a whole keepalive interval");
      await Assert.That(gate.ListenedChannelsForTesting).Contains(channel)
        .Because("the pass after the timeout drains the resync latch and LISTENs the late subscription");
    } finally {
      await gate.StopAsync(CancellationToken.None);
      waits.ReleaseAll();
    }
  }

  // #2155: the keepalive used to be a token cancel on the wait too, so the same lost cancel left a
  // dead connection undetected until something else arrived on it. A wait that times out once the
  // keepalive interval has passed is the keepalive now: the connection is checked with SELECT 1
  // before the loop parks again. #2291: the wait also times out at the shorter resync recheck, so the
  // keepalive is due by the clock, which this test drives, not by every timeout.
  [Test]
  [Timeout(60000)]
  public async Task Keepalive_WhoseWakeIsLost_RunsSelectOneOnceTheWaitTimesOutAsync(
      CancellationToken cancellationToken) {
    var instanceProvider = new ServiceInstanceProvider(
      Guid.NewGuid(), "coverage-svc", "coverage-host", Environment.ProcessId);
    var logger = new CapturingLogger();
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    using var gate = _sharedConnection(logger, instanceProvider, clock);
    var waits = new ScriptedWaits();
    gate.WaitForMessageAsync = waits.WaitAsync;
    var appName = PgSharedNotifyConnection.ComputeApplicationName(instanceProvider.InstanceId);
    await gate.StartAsync(cancellationToken);
    try {
      await _awaitAvailableAsync(gate, cancellationToken);
      var firstWait = await waits.NextParkedAsync(cancellationToken);
      var beforeTimeout = await _lastStatementAsync(appName, cancellationToken);

      clock.Advance(new WhizbangNotificationOptions().ListenKeepaliveInterval);
      firstWait.Completion.SetResult(false);
      // The loop parks again only once the keepalive round trip has completed.
      _ = await waits.NextParkedAsync(cancellationToken);
      var afterTimeout = await _lastStatementAsync(appName, cancellationToken);

      await Assert.That(beforeTimeout).IsNotEqualTo("SELECT 1")
        .Because("no keepalive has run before the wait timed out, so the check below is not satisfied in advance");
      await Assert.That(afterTimeout).IsEqualTo("SELECT 1")
        .Because("a timed-out wait is the keepalive: the connection is checked before the loop parks again");
      await Assert.That(gate.IsAvailable).IsTrue()
        .Because("a healthy keepalive leaves the connection in use rather than recycling it");
    } finally {
      await gate.StopAsync(CancellationToken.None);
      waits.ReleaseAll();
    }
  }

  // #2291: the wait now times out at the resync recheck as well as the keepalive, many times per
  // keepalive interval. A recheck is free only if it stays free: a SELECT 1 on every one of them would
  // put a round trip per recheck on every pod's LISTEN connection. The clock here never moves, so the
  // keepalive is never due, and a timed-out wait must park again without touching the connection.
  [Test]
  [Timeout(60000)]
  public async Task Recheck_BeforeTheKeepaliveIsDue_DoesNotRunSelectOneAsync(
      CancellationToken cancellationToken) {
    var instanceProvider = new ServiceInstanceProvider(
      Guid.NewGuid(), "coverage-svc", "coverage-host", Environment.ProcessId);
    var logger = new CapturingLogger();
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    using var gate = _sharedConnection(logger, instanceProvider, clock);
    var waits = new ScriptedWaits();
    gate.WaitForMessageAsync = waits.WaitAsync;
    var appName = PgSharedNotifyConnection.ComputeApplicationName(instanceProvider.InstanceId);
    await gate.StartAsync(cancellationToken);
    try {
      await _awaitAvailableAsync(gate, cancellationToken);
      var firstWait = await waits.NextParkedAsync(cancellationToken);
      var beforeTimeout = await _lastStatementAsync(appName, cancellationToken);

      firstWait.Completion.SetResult(false);
      // The loop parks again only once whatever the timeout led to has completed.
      var secondWait = await waits.NextParkedAsync(cancellationToken);
      var afterTimeout = await _lastStatementAsync(appName, cancellationToken);

      await Assert.That(beforeTimeout).IsNotEqualTo("SELECT 1")
        .Because("no keepalive has run before the wait timed out, so the check below is not satisfied in advance");
      await Assert.That(afterTimeout).IsEqualTo(beforeTimeout)
        .Because("a recheck timeout before the keepalive interval has passed runs nothing on the connection");
      await Assert.That(secondWait.Timeout).IsEqualTo(PgSharedNotifyConnection.ResyncRecheckInterval)
        .Because("the next wait is bounded by the recheck again while the keepalive is still far off");
      await Assert.That(gate.IsAvailable).IsTrue();
    } finally {
      await gate.StopAsync(CancellationToken.None);
      waits.ReleaseAll();
    }
  }

  // #2291: the bound the loop parks on is the recheck, or what is left of the keepalive interval when
  // that is shorter, so a short keepalive still fires on time. Npgsql reads a timeout of zero
  // milliseconds as no timeout at all, so a keepalive already overdue still waits a millisecond rather
  // than parking forever, and part of a millisecond rounds up rather than down to zero.
  [Test]
  [Arguments(30_000.0, 1_000.0)]
  [Arguments(200.0, 200.0)]
  [Arguments(0.4, 1.0)]
  [Arguments(0.0, 1.0)]
  [Arguments(-5_000.0, 1.0)]
  public async Task ListenWaitTimeout_IsTheRecheckOrTheKeepaliveRemainder_NeverZeroAsync(
      double untilKeepaliveMs, double expectedMs) {
    var timeout = PgSharedNotifyConnection.ListenWaitTimeout(TimeSpan.FromMilliseconds(untilKeepaliveMs));

    await Assert.That(timeout).IsEqualTo(TimeSpan.FromMilliseconds(expectedMs));
  }

  /// <summary>
  /// The notification connection is the liveness connection: its session is how an instance is known to be alive, and
  /// it is never attributed to a mechanism. Started inside one (as the host may start it from a worker's flow), its
  /// keepalive still reaches the database exactly as written.
  /// </summary>
  /// <docs>operations/observability/database-attribution</docs>
  [Test]
  [Timeout(60000)]
  public async Task StartedInsideAMechanism_TheLivenessConnectionsStatementsCarryNoAttributionAsync(
      CancellationToken cancellationToken) {
    var instanceProvider = new ServiceInstanceProvider(
      Guid.NewGuid(), "coverage-svc", "coverage-host", Environment.ProcessId);
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    using var gate = _sharedConnection(new CapturingLogger(), instanceProvider, clock);
    var waits = new ScriptedWaits();
    gate.WaitForMessageAsync = waits.WaitAsync;
    var appName = PgSharedNotifyConnection.ComputeApplicationName(instanceProvider.InstanceId);
    using (Whizbang.Core.Observability.DbMechanismScope.Begin(Whizbang.Core.Observability.DbMechanism.Heartbeat)) {
      await gate.StartAsync(cancellationToken);
    }
    try {
      await _awaitAvailableAsync(gate, cancellationToken);
      var firstWait = await waits.NextParkedAsync(cancellationToken);
      clock.Advance(new WhizbangNotificationOptions().ListenKeepaliveInterval);
      firstWait.Completion.SetResult(false);
      _ = await waits.NextParkedAsync(cancellationToken);

      await Assert.That(await _lastStatementAsync(appName, cancellationToken)).IsEqualTo("SELECT 1")
        .Because("the keepalive ran, and reached the database with no mechanism comment in front of it");
    } finally {
      await gate.StopAsync(CancellationToken.None);
      waits.ReleaseAll();
    }
  }

  private async Task<string> _lastStatementAsync(string appName, CancellationToken cancellationToken) {
    await using var admin = new NpgsqlConnection(ConnectionString);
    await admin.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand(
      "SELECT query FROM pg_stat_activity WHERE application_name = @appName", admin);
    cmd.Parameters.AddWithValue("@appName", appName);
    return (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  /// <summary>
  /// A wait for the dispatch loop that ignores its token, the missed cancellation made certain, and
  /// ends only when the test completes it: with false for a timeout, the way Npgsql reports one.
  /// </summary>
  private sealed class ScriptedWaits {
    private readonly System.Threading.Channels.Channel<ParkedWait> _parked =
      System.Threading.Channels.Channel.CreateUnbounded<ParkedWait>();
    private readonly List<ParkedWait> _all = [];

    /// <summary>The dispatch loop's wait: parks with the timeout it was given and ignores its token.</summary>
    public Func<NpgsqlConnection, TimeSpan, CancellationToken, Task<bool>> WaitAsync => (_, timeout, _) => _park(timeout);

    private Task<bool> _park(TimeSpan timeout) {
      var parked = new ParkedWait(timeout, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
      lock (_all) {
        _all.Add(parked);
      }
      _parked.Writer.TryWrite(parked);
      return parked.Completion.Task;
    }

    /// <summary>
    /// Ends every wait still parked after the stop, so the stopped lifetime disposes its connection
    /// instead of holding the session open past the test.
    /// </summary>
    public void ReleaseAll() {
      lock (_all) {
        foreach (var parked in _all) {
          parked.Completion.TrySetResult(false);
        }
      }
    }

    public async Task<ParkedWait> NextParkedAsync(CancellationToken cancellationToken) =>
      await _parked.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
  }

  private sealed record ParkedWait(TimeSpan Timeout, TaskCompletionSource<bool> Completion);

  // The claim can also fail outright. If that exception were swallowed without a trace,
  // IsAliveLockHeld would sit at false and look IDENTICAL to "another session holds it" -- two
  // failure modes that need completely different remediation collapse into one silent state. A
  // function that is simply not there yet is not this case (#1636): the claim waits for it quietly
  // and is made on a later keepalive (AliveLockSourcePostgresTests); one that is there and fails is.
  [Test]
  [Timeout(60000)]
  public async Task AliveLock_ClaimFunctionFails_ReportsClaimFailedAsync(
      CancellationToken cancellationToken) {
    await using (var dbContext = CreateDbContext()) {
      await dbContext.Database.ExecuteSqlRawAsync("""
        CREATE OR REPLACE FUNCTION claim_instance_alive_lock(p_instance_id UUID) RETURNS BOOLEAN AS $$
        BEGIN
          RAISE EXCEPTION 'claim_instance_alive_lock refused';
        END;
        $$ LANGUAGE plpgsql
        """, cancellationToken);
    }

    var logger = new CapturingLogger();
    using var gate = _sharedConnection(logger);
    await gate.StartAsync(cancellationToken);
    try {
      await _awaitAvailableAsync(gate, cancellationToken);
      var messages = await logger.WaitForCountAsync(101, 1, TimeSpan.FromSeconds(15), cancellationToken);

      await Assert.That(gate.IsAliveLockHeld).IsFalse()
        .Because("a claim that could not even run must not be reported as a held lock");
      // LogAliveLockClaimFailed's fixed template names no specifics; the function name and
      // "does not exist" only show up in the exception it logs alongside the message.
      await Assert.That(messages[0].Exception).IsNotNull();
      await Assert.That(messages[0].Exception!.Message).Contains("claim_instance_alive_lock")
        .Because("the operator needs to see which function failed, not just that something "
               + "did -- 'no lock, no reason' sends them looking in the wrong place");
    } finally {
      await gate.StopAsync(CancellationToken.None);
    }
  }

  // If the keepalive stopped firing during an idle LISTEN period, a session sitting behind a
  // NAT, load balancer, or pgbouncer idle-eviction policy that silently drops quiet connections
  // would look alive to this process long after the network actually cut it -- the pod would
  // keep believing notifications are flowing when nothing is listening on the other end.
  [Test]
  [Timeout(60000)]
  public async Task Keepalive_DuringIdlePeriod_IssuesSelectOneAndStaysAvailableAsync(
      CancellationToken cancellationToken) {
    var instanceProvider = new ServiceInstanceProvider(
      Guid.NewGuid(), "coverage-svc", "coverage-host", Environment.ProcessId);
    var cfg = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
    var logger = new CapturingLogger();
    using var gate = new PgSharedNotifyConnection(
      Options.Create(new WhizbangNotificationOptions {
        DirectConnectionString = ConnectionString,
        SignalingMode = WorkSignalingMode.ListenNotify,
        SelfTestTimeout = TimeSpan.FromSeconds(5),
        ListenKeepaliveInterval = TimeSpan.FromMilliseconds(200),
      }),
      cfg,
      instanceProvider,
      logger,
      connectionStringFallback: null,
      timeProvider: null);

    await gate.StartAsync(cancellationToken);
    try {
      await _awaitAvailableAsync(gate, cancellationToken);

      // Wait for the evidence rather than sleeping past it. The keepalive fires every 200ms, so a
      // single sample taken after a fixed delay can land while a SELECT 1 is still in flight and
      // read 'active' -- which is a healthy keepalive, reported as a failure. That is what made this
      // test flaky on a loaded runner, where an in-flight round trip occupies a larger share of each
      // interval. Converging on the condition keeps the assertion exact and removes the race: a
      // keepalive that never runs still fails, now by timing out rather than by a lucky sample.
      var appName = PgSharedNotifyConnection.ComputeApplicationName(instanceProvider.InstanceId);
      var (found, lastQuery, state) =
        await _awaitKeepaliveObservedAsync(appName, cancellationToken);

      await Assert.That(found).IsTrue()
        .Because("the shared connection's own backend row must still exist -- a plain idle "
               + "period must not have dropped and reopened it");
      await Assert.That(state).IsEqualTo("idle")
        .Because("the keepalive round-trip must complete and return the session to idle, not "
               + "leave it stuck mid-query");
      await Assert.That(lastQuery).Contains("SELECT 1")
        .Because("pg_stat_activity retains the last statement even once idle -- this is the "
               + "only positive evidence the keepalive ping actually ran during the idle "
               + "window, rather than the session merely not having been closed yet");
      await Assert.That(gate.IsAvailable).IsTrue()
        .Because("a healthy keepalive round-trip must not flip the gate into believing the "
               + "connection died");
    } finally {
      await gate.StopAsync(CancellationToken.None);
    }
  }

  /// <summary>
  /// Terminates the backend serving <paramref name="connection"/> and returns once the server has
  /// acknowledged it. The client still believes the connection is open — Npgsql only finds out on
  /// its next round trip — which is exactly the state a dropped network or a restarted server
  /// leaves a long-lived LISTEN connection in.
  /// </summary>
  private async Task _terminateBackendAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var pidCmd = new NpgsqlCommand("SELECT pg_backend_pid()", connection);
    var pid = (int)(await pidCmd.ExecuteScalarAsync(cancellationToken))!;

    await using var admin = new NpgsqlConnection(ConnectionString);
    await admin.OpenAsync(cancellationToken);
    await using var kill = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", admin);
    kill.Parameters.AddWithValue("pid", pid);
    var terminated = (bool)(await kill.ExecuteScalarAsync(cancellationToken))!;
    await Assert.That(terminated).IsTrue()
      .Because("the rest of the test is meaningless unless the session really went away");
  }

  /// <summary>
  /// The probe's cleanup issues UNLISTEN on the same connection the round-trip just used, so the
  /// cases where the round-trip failed are exactly the cases where the cleanup will fail too. An
  /// exception thrown from a finally block REPLACES the one already in flight, so without the
  /// swallow the caller would be told "connection is not open" — a statement about the cleanup —
  /// instead of the database's own account of what happened to the connection, which is the only
  /// thing <c>LastFailureReason</c> has to show an operator.
  /// </summary>
  [Test]
  [Timeout(60000)]
  public async Task RunProbe_SessionTerminatedBeforeTheRoundTrip_ReportsTheServersFailureNotTheCleanupsAsync(
      CancellationToken cancellationToken) {
    var logger = new CapturingLogger();
    using var shared = _sharedConnection(logger);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await _terminateBackendAsync(conn, cancellationToken);

    // NpgsqlException covers both shapes a killed backend produces (the server's FATAL 57P01 and a
    // bare I/O failure). The cleanup's own failure is an InvalidOperationException, because by then
    // Npgsql has marked the connection broken -- so this assertion is what separates the two.
    await Assert.That(async () => await shared.RunProbeAsync(conn, ConnectionString, cancellationToken))
      .Throws<NpgsqlException>()
      .Because("the caller must be told why the connection died, not that the cleanup could not run on it");
  }

  /// <summary>
  /// UNLISTEN failing is not a reason to forget the channel. The set of listened channels is what
  /// the sync pass diffs the registry against; dropping a channel from it while the server still
  /// has the LISTEN (or while nobody knows what the server has) means a later re-subscribe sees
  /// "already listened" and issues nothing, and that subscriber never receives a notification
  /// again. The failure also has to be logged, because a shared connection that quietly stops
  /// unlistening looks identical to one that never had the channel.
  /// </summary>
  [Test]
  [Timeout(60000)]
  public async Task SyncListens_UnlistenFailsBecauseTheSessionIsGone_LogsItAndKeepsTheChannelListenedAsync(
      CancellationToken cancellationToken) {
    var logger = new CapturingLogger();
    using var shared = _sharedConnection(logger);
    var channel = $"wh_cov_unlisten_{Guid.NewGuid():N}";
    var handle = shared.Subscribe(new NoopSubscription(channel));

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await shared.SyncListensAsync(conn, cancellationToken);
    await Assert.That(shared.ListenedChannelsForTesting).Contains(channel)
      .Because("the first pass has to have actually issued the LISTEN for the second pass to have anything to undo");

    // The last subscriber goes away, and the session that held the LISTEN goes away with it.
    handle.Dispose();
    await _terminateBackendAsync(conn, cancellationToken);

    await shared.SyncListensAsync(conn, cancellationToken);

    var failures = await logger.WaitForCountAsync(10, 1, TimeSpan.FromSeconds(15), cancellationToken);
    await Assert.That(failures[0].Message).Contains(channel)
      .Because("an operator reading the log has to know which channel was left behind");
    await Assert.That(shared.ListenedChannelsForTesting).Contains(channel)
      .Because("a failed UNLISTEN leaves the channel listened as far as anyone knows; forgetting it "
             + "would make the next subscribe to that channel a no-op and silently deaf");
  }

  /// <summary>
  /// Subscribe wakes the dispatch loop by cancelling the handle the loop published. The loop clears
  /// that handle before disposing it, so the only way to see a disposed one is a sync that threw
  /// between the publish and the clear — which is precisely when the connection is in trouble and
  /// a subscriber is most likely to be arriving. Letting that escape would turn a routine Subscribe
  /// into a throw at a moment that has nothing to do with the caller.
  /// </summary>
  [Test]
  public async Task Subscribe_ResyncHandleAlreadyDisposed_StillRegistersInsteadOfThrowingAsync() {
    var logger = new CapturingLogger();
    using var shared = _sharedConnection(logger);

    var stale = new CancellationTokenSource();
    stale.Dispose();
    shared.PublishResyncSignalForTesting(stale);

    var channel = $"wh_cov_staleresync_{Guid.NewGuid():N}";
    using var handle = shared.Subscribe(new NoopSubscription(channel));

    await Assert.That(shared.RegistryForTesting.AllChannels()).Contains(channel)
      .Because("the subscription is registered before the loop is woken, and a stale wake handle "
             + "must not undo that or stop the caller getting its handle back");
  }

  private sealed class NoopSubscription(string channel) : INotifySubscription {
    public string ChannelName => channel;
    public void OnNotification(string payload) { }
  }

  private sealed class CountingSubscription(string channel) : INotifySubscription {
    private int _deliveries;
    public string ChannelName => channel;
    public int Deliveries => Volatile.Read(ref _deliveries);
    public void OnNotification(string payload) => Interlocked.Increment(ref _deliveries);
  }
}

/// <summary>
/// Reconnect-backoff coverage for <see cref="PgSharedNotifyConnection"/> that needs no
/// database: an unresolvable host drives fast, repeated reconnect failures, and the capturing
/// logger reads the delay <c>LogReconnect</c> reports on each attempt.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgSharedNotifyConnection.cs</code-under-test>
[Category("Shard1")]
public class PgSharedNotifyConnectionBackoffCoverageTests {

  // If backoff never stretched past ListenReconnectMaxDelay once FailuresBeforeFallback is
  // reached, a genuinely broken NOTIFY path (misconfigured pgbouncer, dead network) would keep
  // this pod hammering Postgres with a reconnect attempt every few seconds indefinitely,
  // instead of backing off to the slow PeriodicReprobeInterval cadence the fallback design
  // exists to provide.
  [Test]
  public async Task ComputeBackoff_AfterFailuresBeforeFallback_StretchesToPeriodicReprobeIntervalAsync() {
    // Deliberately-unresolvable host, same technique as the reconnect-diagnostics regression
    // lock: guarantees the connect attempt fails at the network layer within milliseconds, on
    // every attempt, without needing a real database.
    const string badDirect = "Host=__whizbang-nonexistent-host__;Database=x;Username=u;Password=p;Timeout=2;Command Timeout=2";
    var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:test-db-direct"] = badDirect,
    }).Build();
    var options = new WhizbangNotificationOptions {
      ConnectionStringKey = "test-db",
      SignalingMode = WorkSignalingMode.Auto,
      ListenReconnectInitialDelay = TimeSpan.FromMilliseconds(10),
      ListenReconnectMaxDelay = TimeSpan.FromMilliseconds(10),
      ListenReconnectBackoffMultiplier = 1.0,
      SelfTestTimeout = TimeSpan.FromMilliseconds(200),
      FailuresBeforeFallback = 2,
      PeriodicReprobeInterval = TimeSpan.FromSeconds(2),
    };

    var logger = new CapturingLogger();
    var worker = new PgSharedNotifyConnection(
      Options.Create(options),
      cfg,
      new ServiceInstanceProvider(cfg),
      logger,
      connectionStringFallback: null) {
      // #2915: reconnect waits are drawn with jitter; the top of the window is the backoff itself.
      ReconnectJitter = () => 1d,
    };

    await worker.StartAsync(CancellationToken.None);
    try {
      // Two consecutive disconnects: the first below FailuresBeforeFallback (short cadence),
      // the second at the threshold (stretched cadence).
      var messages = await logger.WaitForCountAsync(3, 2, TimeSpan.FromSeconds(15));

      await Assert.That(messages[0].Message).Contains("reconnecting in 0.01s")
        .Because("below the fallback threshold, backoff must still use the short reconnect "
               + "cadence");
      await Assert.That(messages[1].Message).Contains("reconnecting in 2s")
        .Because("once FailuresBeforeFallback consecutive failures accumulate, backoff must "
               + "stretch to PeriodicReprobeInterval rather than keep hammering Postgres at "
               + "the short reconnect cadence");
    } finally {
      try {
        await worker.StopAsync(CancellationToken.None);
      } catch {
        // Shutdown best-effort; the assertions above are already done.
      }
    }
  }
}

/// <summary>
/// One captured log call: the fully formatted message (template placeholders substituted) and
/// the separately-passed exception, if any. <c>[LoggerMessage]</c> methods that take a trailing
/// <see cref="Exception"/> parameter do NOT fold its message into the formatted string unless
/// the template explicitly references it, so callers that need exception detail must read
/// <see cref="Exception"/> rather than search <see cref="Message"/>.
/// </summary>
internal readonly record struct LogEntry(string Message, Exception? Exception);

/// <summary>
/// Shared capturing <see cref="ILogger{TCategoryName}"/> for the coverage tests in this file.
/// Records every log call per event id and exposes a deterministic wait for the N-th
/// occurrence of a given event id, so tests never poll or sleep to observe a log.
/// </summary>
internal sealed class CapturingLogger : ILogger<PgSharedNotifyConnection> {
  private readonly Lock _gate = new();
  private readonly Dictionary<int, List<LogEntry>> _byEventId = [];
  private Action<int>? _onLogged;

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(
      LogLevel logLevel,
      Microsoft.Extensions.Logging.EventId eventId,
      TState state,
      Exception? exception,
      Func<TState, Exception?, string> formatter) {
    var entry = new LogEntry(formatter(state, exception), exception);
    lock (_gate) {
      if (!_byEventId.TryGetValue(eventId.Id, out var list)) {
        list = [];
        _byEventId[eventId.Id] = list;
      }
      list.Add(entry);
    }
    _onLogged?.Invoke(eventId.Id);
  }

  /// <summary>
  /// Waits until at least <paramref name="count"/> entries have been logged for
  /// <paramref name="eventId"/>, then returns the entries captured so far (at least
  /// <paramref name="count"/> of them, in log order). Throws on <paramref name="timeout"/>
  /// rather than hanging when the expected log never fires, and ends with the test's own token.
  /// </summary>
  public async Task<IReadOnlyList<LogEntry>> WaitForCountAsync(
      int eventId, int count, TimeSpan timeout, CancellationToken cancellationToken = default) {
    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void CheckThreshold(int loggedEventId) {
      if (loggedEventId != eventId) {
        return;
      }
      lock (_gate) {
        if (_byEventId.TryGetValue(eventId, out var list) && list.Count >= count) {
          tcs.TrySetResult();
        }
      }
    }

    lock (_gate) {
      if (_byEventId.TryGetValue(eventId, out var existing) && existing.Count >= count) {
        return [.. existing];
      }
      _onLogged += CheckThreshold;
    }
    try {
      await tcs.Task.WaitAsync(timeout, cancellationToken);
    } finally {
      lock (_gate) {
        _onLogged -= CheckThreshold;
      }
    }
    lock (_gate) {
      return [.. _byEventId[eventId]];
    }
  }

  /// <summary>
  /// Every message captured so far, across event ids, so a test that times out can say what the
  /// connection reported instead of only that it never came up.
  /// </summary>
  public IReadOnlyList<string> AllMessages() {
    lock (_gate) {
      return [.. _byEventId.Values.SelectMany(entries => entries)
        .Select(entry => entry.Exception is null ? entry.Message : $"{entry.Message} ({entry.Exception.GetType().Name}: {entry.Exception.Message})")];
    }
  }
}
