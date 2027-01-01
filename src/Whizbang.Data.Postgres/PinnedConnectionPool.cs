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
/// timing instead of reimplementing them.
/// </para>
/// <para>
/// A borrow waits for its turn here, not in Npgsql's pool (#3338). Npgsql ends a wait in its own pool at the connection
/// string's <c>Timeout</c>, 15 seconds by default, whatever the borrow asked for. With one place per connection held
/// here, Npgsql is asked only when it has a connection to give or to open, so the two waits stay apart: an exhausted
/// pool is waited for until the borrow's deadline or its caller's token, and <c>Timeout</c> bounds only opening a
/// connection, so a server that cannot be reached still fails the borrow with Npgsql's own error.
/// </para>
/// <para>
/// Npgsql does not observe the token while it logs in, so the borrow stops waiting for the open by itself: a server that
/// accepts the connection and then goes quiet cannot hold a borrow past its deadline or its caller's cancellation. The
/// abandoned open keeps its place until it ends (at <c>Timeout</c>), so the pool never opens more than its size.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/pinned-connection-pool</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_BorrowAndDispose_RoundTripsConnectionAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_Size1_SecondBorrowBlocksUntilFirstDisposesAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_Size1_BorrowTimeout_ThrowsTimeoutAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_NoBorrowTimeout_ExhaustedPool_WaitsOutsideTheConnectTimeoutUntilCanceledAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolCoverageTests.cs:Borrow_ServerRefusesTheConnection_FailsEveryTimeInsteadOfWaitingAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolCoverageTests.cs:Borrow_ServerGoesQuietDuringLogin_StillEndsAtTheDeadlineAndOnCancelAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolCoverageTests.cs:Borrow_OpenSucceedsAfterTheDeadline_ReturnsTheConnectionAndItsPlaceAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PinnedConnectionPoolIntegrationTests.cs:RealPool_DisposeReusesConnection_NoDiscardAllOnSuccessivePinAsync</tests>
public sealed class PinnedConnectionPool : IPinnedConnectionPool, IAsyncDisposable {
  private readonly WhizbangPinnedPoolOptions _options;
  private readonly PinnedWorkerRegistry _registry;
  private readonly PinnedPoolMetrics? _metrics;
  private readonly NpgsqlDataSource _dataSource;
  // One place per connection of the pool, held by a borrow from before it opens until its connection is returned.
  // Not disposed: a borrow returned after the pool is disposed still gives its place back, and a SemaphoreSlim that
  // never allocated a wait handle holds nothing to release.
  private readonly SemaphoreSlim _places;
  private bool _disposed;

  /// <summary>The clock a borrow's deadline runs on; a test drives it instead of waiting the deadline out.</summary>
  internal TimeProvider Clock { get; init; } = TimeProvider.System;

  /// <summary>Opens a connection of the pool; a test replaces it to decide when an open ends.</summary>
  internal Func<CancellationToken, ValueTask<NpgsqlConnection>> Opener { get; init; }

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
    Opener = _dataSource.OpenConnectionAsync;
    _places = new SemaphoreSlim(poolSize, poolSize);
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
        : Timeout.InfiniteTimeSpan,
      Clock);
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

    var sw = Stopwatch.StartNew();
    Task<NpgsqlConnection>? opening = null;
    NpgsqlConnection conn;
    try {
      await _places.WaitAsync(linked.Token).ConfigureAwait(false);
      opening = _openAsync(linked.Token);
      conn = await opening.WaitAsync(linked.Token).ConfigureAwait(false);
    } catch (Exception ex) {
      if (opening is not null) {
        // Already ended unless Npgsql is still logging in; then the place comes back when that ends, and nobody waits for it.
        _ = _giveBackPlaceAsync(opening);
      }
      if (ex is not OperationCanceledException || cancellationToken.IsCancellationRequested) {
        throw;
      }
      // The caller's token did not fire, the borrow's deadline did: a timeout, and never a cancellation (#3445), which a
      // worker takes for its own stop.
      _metrics?.BorrowTimeouts.Add(1, new KeyValuePair<string, object?>("worker", TypeNameFormatter.ForLog(workerType)));
      throw new TimeoutException(
        $"Pinned pool borrow timed out after {_options.BorrowTimeoutMilliseconds} ms (worker={TypeNameFormatter.ForLog(workerType)}). " +
        (opening is not null
          ? "The pool had room, but the server did not open a connection in that time; check that it can be reached."
          : "Raise WhizbangPinnedPoolOptions.Size or investigate worker that's holding too long."), ex);
    }
    sw.Stop();
    _metrics?.BorrowDuration.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("worker", TypeNameFormatter.ForLog(workerType)));

    return new ActiveBorrow(conn, _places);
  }

  // Async so that every failure to open, a synchronous one included, is the task's and gives the place back.
  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) =>
    await Opener(cancellationToken).ConfigureAwait(false);

  // Gives back the place of a borrow that failed, once its open has ended. The open's own failure is not reported again:
  // the borrow threw it, or threw that the server did not open a connection in time.
  private async Task _giveBackPlaceAsync(Task<NpgsqlConnection> opening) {
    await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    try {
      if (opening.IsCompletedSuccessfully) {
        // It opened just as the borrow gave up on it.
        await (await opening.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
      }
    } finally {
      _places.Release();
    }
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

  /// <summary>Borrow handle for an eligible worker; <see cref="Connection"/> is the borrowed Npgsql conn; dispose returns it, and its place, to the pool.</summary>
  private sealed class ActiveBorrow(NpgsqlConnection conn, SemaphoreSlim places) : IBorrowedConnection {
    private readonly NpgsqlConnection _conn = conn;
    private readonly SemaphoreSlim _places = places;
    private bool _disposed;

    public DbConnection? Connection => _conn;

    public async ValueTask DisposeAsync() {
      if (_disposed) {
        return;
      }
      _disposed = true;
      try {
        await _conn.DisposeAsync().ConfigureAwait(false);
      } finally {
        _places.Release();
      }
    }
  }
}
