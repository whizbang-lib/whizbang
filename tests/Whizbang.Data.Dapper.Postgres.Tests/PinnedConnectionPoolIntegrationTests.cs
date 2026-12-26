// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions.Extensions;
using TUnit.Core;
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
    // Observed through Npgsql's own count of requests waiting on this pool, not a timer: the second borrow is seen
    // waiting for a connection while the first holds the only one, and is then served that same connection.
    var marker = "pinned-" + Guid.NewGuid().ToString("N");
    var opts = _options(size: 1);
    opts.ConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = marker, Timeout = 0 }.ConnectionString;
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker)));

    var first = await pool.TryPinForAsync(typeof(PinnedWorker), ct);
    var firstProcess = ((NpgsqlConnection)first.Connection!).ProcessID;
    using var pending = new PendingRequests(marker);
    var second = pool.TryPinForAsync(typeof(PinnedWorker), ct).AsTask();

    await pending.UntilWaitingAsync(second, ct);
    await Assert.That(second.IsCompleted).IsFalse()
      .Because("Size=1 means the second borrow MUST wait while the first is held, proving serialization.");
    await Assert.That(pending.Waiting.IsCompleted).IsTrue();

    await first.DisposeAsync();

    await using var borrowed = await second;
    await Assert.That(((NpgsqlConnection)borrowed.Connection!).ProcessID).IsEqualTo(firstProcess)
      .Because("After the first borrow releases, the waiting borrow MUST be served the connection it returned.");
  }

  /// <summary>Npgsql's own count of requests waiting for a connection of the pool whose name carries a marker.</summary>
  private sealed class PendingRequests : IDisposable {
    private const string INSTRUMENT = "db.client.connection.npgsql.pending_requests";
    private const string POOL_NAME = "db.client.connection.pool.name";
    private readonly MeterListener _listener = new();
    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    /// <summary>Completes once a request is waiting on the pool.</summary>
    public Task Waiting => _waiting.Task;

    /// <summary>Completes once <paramref name="borrow"/> is waiting on the pool, or has ended without waiting.</summary>
    public async Task UntilWaitingAsync(Task borrow, CancellationToken ct) {
      while (!Waiting.IsCompleted && !borrow.IsCompleted) {
        // A pool that reports its waiters only when asked is asked again; the loop ends on a state, never on time.
        _listener.RecordObservableInstruments();
        await Task.WhenAny(Waiting, borrow, Task.Delay(10, ct)); // review-checks:allow paces reads of an observable instrument (it answers only when asked); the loop ends on the pool's state, never on time
      }
    }

    public void Dispose() => _listener.Dispose();

    private void _record(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags) {
      foreach (var tag in tags) {
        if (tag.Key == POOL_NAME && tag.Value is string name && name.Contains(_marker, StringComparison.Ordinal)) {
          // An observable instrument reports the count itself, a counter its changes.
          var pending = instrument.IsObservable ? value : Interlocked.Add(ref _pending, value);
          if (pending > 0) {
            _waiting.TrySetResult();
          }
        }
      }
    }
  }

  /// <summary>
  /// #3197: a borrow waits out exactly its configured deadline and then times out. The clock is the test's, so the
  /// deadline passes when the test says, however slow the server is: the borrow is seen waiting on the pool first, is
  /// still waiting one millisecond short of the deadline, and ends at it. The deadline is an hour, so a borrow that ran on
  /// the real clock would hang here rather than pass.
  /// </summary>
  [Test]
  public async Task RealPool_Size1_BorrowTimeout_ThrowsOperationCanceledAsync(CancellationToken ct) {
    var marker = "pinned-" + Guid.NewGuid().ToString("N");
    var opts = _options(size: 1);
    opts.ConnectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = marker, Timeout = 0 }.ConnectionString;
    var clock = new FakeTimeProvider();
    await using var pool = new PinnedConnectionPool(opts, _registry(typeof(PinnedWorker))) { Clock = clock };
    await using var held = await pool.TryPinForAsync(typeof(PinnedWorker), ct);

    // The pool reads the deadline at each borrow.
    opts.BorrowTimeoutMilliseconds = 3_600_000;
    using var pending = new PendingRequests(marker);
    var second = pool.TryPinForAsync(typeof(PinnedWorker), ct).AsTask();
    await pending.UntilWaitingAsync(second, ct);
    clock.Advance(TimeSpan.FromMilliseconds(3_599_999));
    var endedBeforeTheDeadline = second.IsCompleted;
    clock.Advance(TimeSpan.FromMilliseconds(1));

    var timeout = await Assert.That(async () => await second).Throws<OperationCanceledException>()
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
    // No bound of Npgsql's own either: its connect timeout (15 s by default) also ends a wait for a pooled connection.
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
