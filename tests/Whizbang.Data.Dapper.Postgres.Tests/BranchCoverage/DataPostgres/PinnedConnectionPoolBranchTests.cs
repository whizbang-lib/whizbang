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

namespace Whizbang.Data.Dapper.Postgres.Tests.BranchCoverage.DataPostgres;

/// <summary>
/// The pinned pool's remaining decisions against a real server: a non-positive size, and the two
/// metrics it records when metrics are registered (a borrow's duration, and a borrow that timed out
/// waiting for a connection).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PinnedConnectionPool.cs</code-under-test>
public class PinnedConnectionPoolBranchTests : PostgresTestBase {

  // A misconfigured size of zero (or less) must give a working single-connection pool rather than a
  // pool that can never hand out a connection, and it must still be a pool of exactly one: a second
  // borrow asked for while the first is held is served the first's physical connection once it is
  // returned, never a connection of its own.
  //
  // Neither borrow has a deadline. A borrow's deadline also bounds opening the physical connection,
  // so a short one made the first borrow fail whenever the server was slow to accept a connection;
  // here only the transitions decide the outcome, and the test's own timeout bounds the whole.
  [Test]
  public async Task NonPositiveSize_BehavesAsASingleConnectionPoolAsync(CancellationToken cancellationToken) {
    var options = _options(size: 0);
    await using var pool = new PinnedConnectionPool(options, _registry());

    var first = await pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken);
    int firstProcess;
    Task<IBorrowedConnection> second;
    try {
      await Assert.That(first.Connection).IsNotNull();
      await Assert.That(first.Connection!.State).IsEqualTo(ConnectionState.Open);
      firstProcess = ((NpgsqlConnection)first.Connection).ProcessID;

      second = pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken).AsTask();
      await Assert.That(second.IsCompleted).IsFalse()
        .Because("the size is clamped to one, so the one connection is already held");
    } finally {
      await first.DisposeAsync();
    }

    await using var borrowed = await second;
    await Assert.That(((NpgsqlConnection)borrowed.Connection!).ProcessID).IsEqualTo(firstProcess)
      .Because("a pool of one serves the second borrow with the connection the first returned");
  }

  [Test]
  public async Task Borrow_WithMetrics_RecordsTheBorrowDurationAsync(CancellationToken cancellationToken) {
    var metrics = new PinnedPoolMetrics();
    var recorded = 0;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (ReferenceEquals(instrument, metrics.BorrowDuration)) {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref recorded));
    listener.Start();
    await using var pool = new PinnedConnectionPool(_options(size: 1), _registry(), metrics);

    await using (var borrow = await pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken)) {
      await Assert.That(borrow.Connection).IsNotNull();
    }

    await Assert.That(Volatile.Read(ref recorded)).IsEqualTo(1)
      .Because("each successful borrow records how long the caller waited for its connection");
  }

  [Test]
  public async Task Borrow_TimingOutWithMetrics_CountsTheTimeoutAsync(CancellationToken cancellationToken) {
    var metrics = new PinnedPoolMetrics();
    // The first borrow opens the pool's one connection with no deadline: a deadline also bounds the
    // physical open, so a short one failed this borrow whenever the server was slow to accept.
    var options = _options(size: 1);
    var clock = new FakeTimeProvider();
    await using var pool = new PinnedConnectionPool(options, _registry(), metrics) { Clock = clock };

    var held = await pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken);
    try {
      // The one connection is held, so the next borrow can end only at its deadline, on the test's clock.
      // The pool reads the deadline at each borrow, and the borrow starts it before it returns its task.
      options.BorrowTimeoutMilliseconds = 3_600_000;
      var starved = pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken).AsTask();
      clock.Advance(TimeSpan.FromHours(1));
      await Assert.That(async () => await starved).Throws<OperationCanceledException>();
    } finally {
      await held.DisposeAsync();
    }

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

    await Assert.That(timeouts).IsEqualTo(1L)
      .Because("pool starvation is what the timeout counter exists to make visible");
  }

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

  private static PinnedWorkerRegistry _registry() {
    var registry = new PinnedWorkerRegistry();
    registry.AddOptIn(typeof(PinnedWorker));
    return registry;
  }

  /// <summary>Stand-in worker type used as the eligibility key.</summary>
  private sealed class PinnedWorker;
}
