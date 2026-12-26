// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// PostgreSQL-backed implementation of <see cref="IPinnedConnectionPool"/>.
/// Holds <see cref="WhizbangPinnedPoolOptions.Size"/> long-lived
/// <see cref="NpgsqlConnection"/> instances open against the configured
/// direct PG endpoint (NOT pgbouncer). Workers borrow per transaction and
/// return on dispose; the connections themselves stay open for
/// <see cref="WhizbangPinnedPoolOptions.ConnectionLifetimeSeconds"/> before
/// being recycled.
/// </summary>
/// <remarks>
/// <para>
/// Worker eligibility is delegated to <see cref="PinnedWorkerRegistry"/>
/// using the snapshotted <see cref="WhizbangPinnedPoolOptions"/>. Ineligible
/// callers receive a no-op borrow with a <c>null</c> connection so the
/// borrow-site code reads identically regardless of eligibility.
/// </para>
/// <para>
/// The pool is realised by Npgsql's own
/// <c>NpgsqlDataSource</c> with <c>MinPoolSize=MaxPoolSize=Size</c> — letting
/// the SDK handle physical connection management, keepalives, and recycle
/// timing instead of reimplementing them. <c>NpgsqlDataSource.OpenConnectionAsync</c>
/// blocks (honouring the supplied CT) when the pool is at capacity.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/pinned-connection-pool</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_BorrowAndDispose_RoundTripsConnectionAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_Size1_SecondBorrowBlocksUntilFirstDisposesAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_DisposeReusesConnection_NoDiscardAllOnSuccessivePinAsync</tests>
public sealed class PinnedConnectionPool : IPinnedConnectionPool, IAsyncDisposable {
  private readonly WhizbangPinnedPoolOptions _options;
  private readonly PinnedWorkerRegistry _registry;
  private readonly PinnedPoolMetrics? _metrics;
  private readonly NpgsqlDataSource _dataSource;
  private bool _disposed;

  /// <summary>The clock a borrow's deadline runs on; a test drives it instead of waiting the deadline out.</summary>
  internal TimeProvider Clock { get; init; } = TimeProvider.System;

  // Test-only accessor used by PinnedPoolRegistrationTests to verify which connection-string
  // source won (ConnectionStringName-via-IConfiguration vs inline ConnectionString). Internal
  // because tests need visibility but the value would leak passwords if surfaced publicly.
  // The constructor refuses options without a connection string.
  internal string ConnectionStringForTesting => _options.ConnectionString!.Reveal();

  /// <summary>Builds the pool from options + worker registry. The Npgsql connection pool is constructed once and reused for the pool's lifetime.</summary>
  /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="registry"/> is null.</exception>
  /// <exception cref="InvalidOperationException">Options are misconfigured (no connection string set when constructing the real pool).</exception>
  public PinnedConnectionPool(
      WhizbangPinnedPoolOptions options,
      PinnedWorkerRegistry registry,
      PinnedPoolMetrics? metrics = null) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(registry);

    _options = options;
    _registry = registry;
    _metrics = metrics;

    if (string.IsNullOrWhiteSpace(options.ConnectionString?.Reveal())) {
      throw new InvalidOperationException(
        "PinnedConnectionPool requires a non-empty WhizbangPinnedPoolOptions.ConnectionString; " +
        "register NoOpPinnedConnectionPool when the pool is disabled instead.");
    }

    var poolSize = options.Size < 1 ? 1 : options.Size;
    var connStrBuilder = new NpgsqlConnectionStringBuilder(options.ConnectionString.Reveal()) {
      MinPoolSize = poolSize,
      MaxPoolSize = poolSize,
      ConnectionLifetime = options.ConnectionLifetimeSeconds,
    };
    _dataSource = NpgsqlDataSource.Create(connStrBuilder.ConnectionString);
  }

  /// <inheritdoc />
  public async ValueTask<IBorrowedConnection> TryPinForAsync(Type workerType, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(workerType);
    ObjectDisposedException.ThrowIf(_disposed, this);
    cancellationToken.ThrowIfCancellationRequested();

    if (!_registry.IsEligible(workerType, _options)) {
      return new NoOpBorrow();
    }

    // A non-positive borrow timeout means "no deadline": the borrow waits as long as the caller does.
    using var deadline = new CancellationTokenSource(
      _options.BorrowTimeoutMilliseconds > 0
        ? TimeSpan.FromMilliseconds(_options.BorrowTimeoutMilliseconds)
        : Timeout.InfiniteTimeSpan);
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

    _ = Clock;
    var sw = Stopwatch.StartNew();
    NpgsqlConnection conn;
    try {
      conn = await _dataSource.OpenConnectionAsync(linked.Token).ConfigureAwait(false);
    } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
      // Caller's CT didn't fire — the borrow timeout deadline did. Record timeout and
      // surface as OCE rooted at the original CT so callers don't confuse a pool-starvation
      // timeout with their own cancellation.
      _metrics?.BorrowTimeouts.Add(1, new KeyValuePair<string, object?>("worker", TypeNameFormatter.ForLog(workerType)));
      throw new OperationCanceledException(
        $"Pinned pool borrow timed out after {_options.BorrowTimeoutMilliseconds} ms (worker={TypeNameFormatter.ForLog(workerType)}). " +
        "Raise WhizbangPinnedPoolOptions.Size or investigate worker that's holding too long.");
    }
    sw.Stop();
    _metrics?.BorrowDuration.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("worker", TypeNameFormatter.ForLog(workerType)));

    return new ActiveBorrow(conn);
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    await _dataSource.DisposeAsync().ConfigureAwait(false);
  }

  /// <summary>Borrow handle for an ineligible worker; <see cref="Connection"/> is always null and dispose is a no-op.</summary>
  private sealed class NoOpBorrow : IBorrowedConnection {
    public DbConnection? Connection => null;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  /// <summary>Borrow handle for an eligible worker; <see cref="Connection"/> is the borrowed Npgsql conn; dispose returns it to the pool.</summary>
  private sealed class ActiveBorrow(NpgsqlConnection conn) : IBorrowedConnection {
    private readonly NpgsqlConnection _conn = conn;
    private bool _disposed;

    public DbConnection? Connection => _conn;

    public async ValueTask DisposeAsync() {
      if (_disposed) {
        return;
      }
      _disposed = true;
      await _conn.DisposeAsync().ConfigureAwait(false);
    }
  }
}
