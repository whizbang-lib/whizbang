// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Coverage-round tests for <see cref="PinnedConnectionPool"/> paths that
/// <see cref="PinnedConnectionPoolIntegrationTests"/> doesn't reach: the constructor's guard
/// against a missing connection string, and idempotent disposal of the pool itself. Neither needs
/// a live Postgres — <c>NpgsqlDataSource.Create</c> only parses/builds a pool descriptor, it does
/// not connect until something actually borrows from it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PinnedConnectionPool.cs</code-under-test>
public class PinnedConnectionPoolCoverageTests {

  // Silently limping along with no connection string would leave every borrow attempt failing
  // later with a confusing Npgsql error instead of a clear registration-time one. Failing fast
  // here is also what tells an operator to register NoOpPinnedConnectionPool instead when the
  // feature is meant to stay off.
  [Test]
  [Arguments("   ")]
  [Arguments(null)]
  public async Task Constructor_WithEmptyConnectionString_ThrowsInvalidOperationExceptionAsync(string? connectionString) {
    // Blank, or never set at all: neither is a connection string.
    var options = new WhizbangPinnedPoolOptions {
      Enabled = true,
      ConnectionString = connectionString,
      Size = 1,
    };
    var registry = new PinnedWorkerRegistry();

    await Assert.That(() => new PinnedConnectionPool(options, registry))
      .Throws<InvalidOperationException>()
      .Because("a pool with no usable connection string must fail at construction, not on the first borrow");
  }

  // A pool is typically released via `await using`; a caller path that also disposes explicitly,
  // or a shutdown sequence that disposes it more than once, must not attempt a second disposal of
  // the underlying NpgsqlDataSource.
  [Test]
  public async Task DisposeAsync_CalledTwice_IsIdempotentAsync() {
    var options = new WhizbangPinnedPoolOptions {
      Enabled = true,
      ConnectionString = "Host=localhost;Database=coverage;Username=coverage;Password=coverage",
      Size = 1,
    };
    var registry = new PinnedWorkerRegistry();
    var pool = new PinnedConnectionPool(options, registry);

    await pool.DisposeAsync();

    await Assert.That(async () => await pool.DisposeAsync()).ThrowsNothing()
      .Because("a second Dispose on the same pool must be a no-op, not a second attempt to dispose the underlying data source");
  }

  /// <summary>
  /// #3338: a server that cannot be reached fails the borrow with the server's own error, deadline or not, and gives the
  /// place in the pool back: a later borrow reports the same failure instead of waiting forever for a connection that
  /// never opened.
  /// </summary>
  [Test]
  public async Task Borrow_ServerRefusesTheConnection_FailsEveryTimeInsteadOfWaitingAsync(CancellationToken cancellationToken) {
    using var closed = new TcpListener(IPAddress.Loopback, 0);
    closed.Start();
    var port = ((IPEndPoint)closed.LocalEndpoint).Port;
    closed.Stop();
    await using var pool = new PinnedConnectionPool(_unreachable(port, borrowTimeoutMilliseconds: 0), _registry());

    await Assert.That(async () => await pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken)).Throws<NpgsqlException>();
    await Assert.That(async () => await pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken)).Throws<NpgsqlException>()
      .Because("the first failure must not keep the pool's only place");
  }

  /// <summary>
  /// #3338: a borrow that reaches its deadline while the server is not answering says so. Blaming the pool's size would
  /// send an operator to the wrong setting: nothing else is holding a connection.
  /// </summary>
  [Test]
  public async Task Borrow_DeadlineWhileTheServerDoesNotAnswer_NamesTheServerNotThePoolSizeAsync(CancellationToken cancellationToken) {
    using var silent = new TcpListener(IPAddress.Loopback, 0);
    silent.Start();
    var clock = new FakeTimeProvider();
    await using var pool = new PinnedConnectionPool(
      _unreachable(((IPEndPoint)silent.LocalEndpoint).Port, borrowTimeoutMilliseconds: 3_600_000), _registry()) { Clock = clock };

    var borrow = pool.TryPinForAsync(typeof(PinnedWorker), cancellationToken).AsTask();
    using var accepted = await silent.AcceptTcpClientAsync(cancellationToken);
    clock.Advance(TimeSpan.FromHours(1));

    var timeout = await Assert.That(async () => await borrow).Throws<OperationCanceledException>();
    await Assert.That(timeout!.Message).Contains("3600000 ms");
    await Assert.That(timeout.Message).Contains("the server did not open a connection");
    await Assert.That(timeout.Message).DoesNotContain("Raise WhizbangPinnedPoolOptions.Size");
  }

  private static WhizbangPinnedPoolOptions _unreachable(int port, int borrowTimeoutMilliseconds) => new() {
    Enabled = true,
    // No connect timeout: only the refusal or the borrow's own deadline can end these borrows.
    ConnectionString = $"Host=127.0.0.1;Port={port};Database=coverage;Username=coverage;Password=coverage;Timeout=0",
    Size = 1,
    BorrowTimeoutMilliseconds = borrowTimeoutMilliseconds,
  };

  private static PinnedWorkerRegistry _registry() {
    var registry = new PinnedWorkerRegistry();
    registry.AddOptIn(typeof(PinnedWorker));
    return registry;
  }

  /// <summary>Stand-in worker type used as the eligibility key; not a real BackgroundService.</summary>
  private sealed class PinnedWorker;
}

/// <summary>
/// Coverage for the one <see cref="PinnedConnectionPool"/> disposal path that DOES need a real
/// borrowed connection: an active (not no-op) borrow handle disposed twice.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PinnedConnectionPool.cs</code-under-test>
public class PinnedConnectionPoolActiveBorrowCoverageTests : PostgresTestBase {

  /// <summary>Stand-in worker type used as the eligibility key; not a real BackgroundService.</summary>
  private sealed class PinnedWorker;

  // A borrowed connection is normally released via `await using`; a caller path that also
  // disposes explicitly must not attempt a second return-to-pool of a connection that's already
  // back in the pool -- doing so risks handing the same physical connection out twice.
  [Test]
  public async Task ActiveBorrow_DisposedTwice_IsIdempotentAsync() {
    var options = new WhizbangPinnedPoolOptions {
      Enabled = true,
      ConnectionString = ConnectionString,
      Size = 1,
    };
    var registry = new PinnedWorkerRegistry();
    registry.AddOptIn(typeof(PinnedWorker));
    await using var pool = new PinnedConnectionPool(options, registry);

    var borrow = await pool.TryPinForAsync(typeof(PinnedWorker), CancellationToken.None);
    await Assert.That(borrow.Connection).IsNotNull()
      .Because("an eligible worker against an enabled pool must receive an open connection to actually exercise the active borrow path");

    await borrow.DisposeAsync();

    await Assert.That(async () => await borrow.DisposeAsync()).ThrowsNothing()
      .Because("a second Dispose on an active borrow must be a no-op, not a second attempt to dispose the connection it already returned to the pool");
  }
}
