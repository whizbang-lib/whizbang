// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Integration coverage for <see cref="PinnedConnectionPool"/> against a real
/// PostgreSQL container. Slice 6 of the pinned-pool PR.
/// </summary>
/// <docs>fundamentals/workers/pinned-connection-pool</docs>
public class PinnedConnectionPoolIntegrationTests : PostgresTestBase {

  [Test]
  public async Task RealPool_BorrowAndDispose_RoundTripsConnectionAsync() {
    var opts = _options(size: 2);
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker)));

    await using var borrow = await pool.TryPinForAsync(typeof(PinnedWorker), CancellationToken.None);

    await Assert.That(borrow.Connection).IsNotNull()
      .Because("Eligible worker against an enabled pool MUST receive an open conn.");
    await Assert.That(borrow.Connection!.State).IsEqualTo(ConnectionState.Open);

    // Round-trip a trivial query to prove the conn actually talks to PG.
    await using var cmd = borrow.Connection.CreateCommand();
    cmd.CommandText = "SELECT 1";
    var result = await cmd.ExecuteScalarAsync();
    await Assert.That(Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(1);
  }

  [Test]
  public async Task RealPool_NoBorrowTimeout_BorrowsWithoutADeadlineAsync() {
    // A borrow timeout of zero means "no deadline", not "time out at once": the borrow is bounded only
    // by the caller's token, and an idle pool hands over an open connection.
    var opts = _options(size: 1);
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker)));

    await using var borrow = await pool.TryPinForAsync(typeof(PinnedWorker), CancellationToken.None);

    await Assert.That(borrow.Connection).IsNotNull();
    await Assert.That(borrow.Connection!.State).IsEqualTo(ConnectionState.Open)
      .Because("a zero timeout read as an immediate deadline would cancel every borrow before it could open");
  }

  [Test]
  public async Task RealPool_IneligibleWorker_ReturnsNoOpBorrowAsync() {
    var opts = _options(size: 1);
    opts.ExcludeWorkers.Add(nameof(PinnedWorker));
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker)));

    await using var borrow = await pool.TryPinForAsync(typeof(PinnedWorker), CancellationToken.None);

    await Assert.That(borrow.Connection).IsNull()
      .Because("ExcludeWorkers naming this worker MUST yield a no-op borrow with no actual pool conn acquired.");
  }

  [Test]
  public async Task RealPool_Size1_SecondBorrowBlocksUntilFirstDisposesAsync(CancellationToken ct) {
    // The borrow takes its turn before it returns its task, so a task that is not completed is a borrow that is waiting.
    await using var pool = new PinnedConnectionPool(_options(size: 1), _registry(typeof(PinnedWorker)));

    var first = await pool.TryPinForAsync(typeof(PinnedWorker), ct);
    var firstProcess = ((NpgsqlConnection)first.Connection!).ProcessID;
    var second = pool.TryPinForAsync(typeof(PinnedWorker), ct).AsTask();

    await Assert.That(second.IsCompleted).IsFalse()
      .Because("Size=1 means the second borrow MUST wait while the first is held, proving serialization.");

    await first.DisposeAsync();

    await using var borrowed = await second;
    await Assert.That(((NpgsqlConnection)borrowed.Connection!).ProcessID).IsEqualTo(firstProcess)
      .Because("After the first borrow releases, the waiting borrow MUST be served the connection it returned.");
  }

  /// <summary>
  /// #3338: a borrow with no deadline waits for a connection until its token is canceled. Npgsql ends a wait in its own
  /// pool at the connect timeout, so the borrow must not be waiting there: with the one connection held, nothing is
  /// waiting in Npgsql's pool, and the borrow ends when its caller cancels it, uncounted.
  /// </summary>
  /// <remarks>A pool of Npgsql's own, exhausted the same way, proves the count is one that would have seen the wait.</remarks>
  [Test]
  public async Task RealPool_NoBorrowTimeout_ExhaustedPool_WaitsOutsideTheConnectTimeoutUntilCanceledAsync(CancellationToken ct) {
    var marker = "pinned-" + Guid.NewGuid().ToString("N");
    var opts = _options(size: 1);
    // Npgsql's default connect timeout, as a host that sets no borrow deadline has it.
    opts.ConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = marker }.ConnectionString;
    var metrics = new PinnedPoolMetrics();
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker)), metrics);
    using var pending = new PendingRequests(marker);
    await using var held = await pool.TryPinForAsync(typeof(PinnedWorker), ct);
    using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);

    var waiting = pool.TryPinForAsync(typeof(PinnedWorker), caller.Token).AsTask();
    var waitingInNpgsql = pending.Read();
    var waitingAtAll = !waiting.IsCompleted;
    await caller.CancelAsync();

    await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
    await Assert.That(waitingAtAll).IsTrue();
    await Assert.That(waitingInNpgsql).IsEqualTo(0L)
      .Because("a wait in Npgsql's pool ends at its connect timeout, 15 seconds by default, whatever the borrow asked for");
    await Assert.That(_timeouts(metrics)).IsEqualTo(0L)
      .Because("a caller that stops waiting did not time out");
    await Assert.That(await _requestsWaitingInAnExhaustedNpgsqlPoolAsync(ct)).IsEqualTo(1L)
      .Because("a count that never sees a waiting request would make the zero above mean nothing");
  }

  private async Task<long> _requestsWaitingInAnExhaustedNpgsqlPoolAsync(CancellationToken ct) {
    var marker = "control-" + Guid.NewGuid().ToString("N");
    await using var source = NpgsqlDataSource.Create(
      new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = marker, MaxPoolSize = 1 }.ConnectionString);
    using var pending = new PendingRequests(marker);
    await using var held = await source.OpenConnectionAsync(ct);
    using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var waiting = source.OpenConnectionAsync(caller.Token).AsTask();
    var count = pending.Read();
    await caller.CancelAsync();
    await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
    return count;
  }

  private static long _timeouts(PinnedPoolMetrics metrics) {
    long timeouts = 0;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (ReferenceEquals(instrument, metrics.BorrowTimeouts.Instrument)) {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<long>((_, value, _, _) => timeouts += value);
    listener.Start();
    listener.RecordObservableInstruments();
    return timeouts;
  }

  /// <summary>Npgsql's own count of requests waiting for a connection of the pool whose name carries a marker.</summary>
  private sealed class PendingRequests : IDisposable {
    private const string INSTRUMENT = "db.client.connection.npgsql.pending_requests";
    private const string POOL_NAME = "db.client.connection.pool.name";
    private readonly MeterListener _listener = new();
    private readonly string _marker;
    private long _pending;

    public PendingRequests(string marker) {
      _marker = marker;
      _listener.InstrumentPublished = (instrument, listener) => {
        if (instrument.Meter.Name == "Npgsql" && instrument.Name == INSTRUMENT) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => _record(instrument, value, tags));
      _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => _record(instrument, value, tags));
      _listener.Start();
    }

    /// <summary>How many requests are waiting on the pool now.</summary>
    public long Read() {
      _listener.RecordObservableInstruments();
      return Interlocked.Read(ref _pending);
    }

    public void Dispose() => _listener.Dispose();

    private void _record(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags) {
      foreach (var tag in tags) {
        if (tag.Key == POOL_NAME && tag.Value is string name && name.Contains(_marker, StringComparison.Ordinal)) {
          // An observable instrument reports the count itself, a counter its changes.
          if (instrument.IsObservable) {
            Interlocked.Exchange(ref _pending, value);
          } else {
            Interlocked.Add(ref _pending, value);
          }
        }
      }
    }
  }

  /// <summary>
  /// #3197: a borrow waits out exactly its configured deadline and then times out. The clock is the test's, so the
  /// deadline passes when the test says, however slow the server is: the borrow is still
  /// waiting one millisecond short of the deadline, and ends at it. The deadline is an hour, so a borrow that ran on
  /// the real clock would hang here rather than pass.
  /// #3445: it ends in a <see cref="TimeoutException"/>, never a cancellation: nobody canceled it, and a worker that takes
  /// it for its own stop ends for the life of the process.
  /// </summary>
  [Test]
  public async Task RealPool_Size1_BorrowTimeout_ThrowsTimeoutAsync(CancellationToken ct) {
    var opts = _options(size: 1);
    var clock = new FakeTimeProvider();
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker))) { Clock = clock };
    await using var held = await pool.TryPinForAsync(typeof(PinnedWorker), ct);

    // The pool reads the deadline at each borrow.
    opts.BorrowTimeoutMilliseconds = 3_600_000;
    var second = pool.TryPinForAsync(typeof(PinnedWorker), ct).AsTask();
    clock.Advance(TimeSpan.FromMilliseconds(3_599_999));
    var endedBeforeTheDeadline = second.IsCompleted;
    clock.Advance(TimeSpan.FromMilliseconds(1));

    var timeout = await Assert.That(async () => await second).Throws<TimeoutException>()
      .Because("With Size=1 already held and a borrow deadline set, the second borrow MUST time out, confirming the timeout knob is wired.");
    await Assert.That(timeout!.Message).Contains("3600000 ms", StringComparison.Ordinal);
    await Assert.That(endedBeforeTheDeadline).IsFalse();
  }

  [Test]
  public async Task RealPool_DisposeReusesConnection_NoDiscardAllOnSuccessivePinAsync() {
    // Two borrows on Size=1 against the same pool. With Npgsql's MinPool=MaxPool=Size, the
    // SAME physical conn is handed out each time. A pg_stat-derived assertion against
    // DISCARD ALL count would need superuser; instead we assert the Npgsql ProcessID
    // is identical, which is only possible when the underlying conn is the same.
    var opts = _options(size: 1);
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker)));

    int? firstPid = null;
    int? secondPid = null;

    await using (var first = await pool.TryPinForAsync(typeof(PinnedWorker), CancellationToken.None)) {
      firstPid = (first.Connection as NpgsqlConnection)?.ProcessID;
    }
    await using (var second = await pool.TryPinForAsync(typeof(PinnedWorker), CancellationToken.None)) {
      secondPid = (second.Connection as NpgsqlConnection)?.ProcessID;
    }

    await Assert.That(firstPid.HasValue).IsTrue();
    await Assert.That(firstPid).IsEqualTo(secondPid)
      .Because("MinPoolSize=MaxPoolSize=1 means the Npgsql pool holds exactly one physical conn. Successive borrow + dispose MUST hand out the same conn — that's the DISCARD-ALL-skip guarantee at the SDK level.");
  }

  [Test]
  public async Task RealPool_PinnedConnFlowsThroughCoordinatorScopeAsync() {
    // Verifies the end-to-end wiring: pin via pool → push to PinnedConnectionContext →
    // CoordinatorConnectionScope.AcquireAsync sees it → returns the pinned (not a fresh) conn.
    var opts = _options(size: 1);
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker)));

    await using var borrow = await pool.TryPinForAsync(typeof(PinnedWorker), CancellationToken.None);
    using var ctx = PinnedConnectionContext.Push(borrow.Connection);

    await using var scope = await CoordinatorConnectionScope.AcquireAsync(
      "Host=ignored;Database=ignored;Username=x;Password=x;Timeout=1",
      CancellationToken.None);

    await Assert.That(scope.Connection).IsSameReferenceAs(borrow.Connection)
      .Because("Pinned conn in context MUST be returned by AcquireAsync without touching the fresh-conn-string fallback.");

    // Dispose the SCOPE — the conn MUST stay open (pool owns it).
    await scope.DisposeAsync();
    await Assert.That(borrow.Connection!.State).IsEqualTo(ConnectionState.Open)
      .Because("Coordinator scope MUST NOT close a pinned conn it didn't open — the pool owns lifetime.");
  }

  // ============================================================
  // Helpers
  // ============================================================

  private WhizbangPinnedPoolOptions _options(int size) => new() {
    Enabled = true,
    // No connect timeout either, so a loaded server is slow rather than an error.
    ConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Timeout = 0 }.ConnectionString,
    Size = size,
    IncludeFlushWorkers = false,
    // No deadline unless a test sets one: a deadline also bounds opening the physical connection, so on a loaded
    // server a borrow that is not about the deadline failed at it (#3197).
    BorrowTimeoutMilliseconds = 0,
    ConnectionLifetimeSeconds = 1_800,
  };

  private static PinnedWorkerRegistry _registry(Type optInWorker) {
    var registry = new PinnedWorkerRegistry();
    registry.AddOptIn(optInWorker);
    return registry;
  }

  /// <summary>Stand-in worker type used as the eligibility key; not a real BackgroundService.</summary>
  private sealed class PinnedWorker;
}
