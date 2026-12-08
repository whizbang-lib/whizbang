// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// One slot of a connection lane: a single unpooled connection, opened when first needed and closed when its
/// <see cref="LaneConnectionRecyclePolicy"/> says, so the PostgreSQL backend that ran heavy work exits and gives back
/// what it cached.
/// </summary>
/// <remarks>
/// <para>
/// The connection is unpooled (<c>Pooling=false</c>): closing a pooled connection returns it to the Npgsql pool and
/// the backend lives on with everything it compiled and cached. For the same reason the connection string must reach
/// the server directly; behind a transaction-mode pooler a client close does not end the server backend. The lane's
/// connection string resolver supplies it.
/// </para>
/// <para>
/// The application name is suffixed with the slot's name, so the backend shows in <c>pg_stat_activity</c> as the lane
/// slot it is. One borrower at a time: a slot is used by the one loop that owns it.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/backend-memory#recycling-a-lane-connection</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BackendMemory/RecyclingLaneConnectionTests.cs</tests>
public sealed class RecyclingLaneConnection : IAsyncDisposable {
  private const string DEFAULT_APPLICATION_NAME = "whizbang";

  private readonly LaneConnectionRecyclePolicy _policy;
  private readonly TimeProvider _timeProvider;
  private readonly NpgsqlDataSource _dataSource;
  private NpgsqlConnection? _connection;
  private DateTimeOffset _openedAt;
  private bool _disposed;

  /// <summary>Creates the slot. Nothing is opened until <see cref="AcquireAsync"/>.</summary>
  /// <param name="connectionString">The lane's resolved connection string.</param>
  /// <param name="slotName">The slot's name, appended to the application name (for example <c>maintenance-heavy</c>).</param>
  /// <param name="policy">When to recycle.</param>
  /// <param name="timeProvider">The clock the connection's age is read from.</param>
  /// <param name="configure">Configures the slot's data source as the service's own is (JSON, type mappings), or null.</param>
  public RecyclingLaneConnection(string connectionString, string slotName, LaneConnectionRecyclePolicy policy,
      TimeProvider timeProvider, Action<NpgsqlDataSourceBuilder>? configure = null) {
    ArgumentNullException.ThrowIfNull(policy);
    ArgumentNullException.ThrowIfNull(timeProvider);
    _policy = policy;
    _timeProvider = timeProvider;
    ConnectionString = ShapeConnectionString(connectionString, slotName);
    var builder = new NpgsqlDataSourceBuilder(ConnectionString);
    configure?.Invoke(builder);
    _dataSource = builder.Build();
  }

  /// <summary>The connection string the slot opens: the lane's, unpooled and named for the slot.</summary>
  public string ConnectionString { get; }

  /// <summary>Whether the slot holds a connection: one it opened and has not closed to recycle or release.</summary>
  public bool HoldsConnection => _connection is not null;

  /// <summary>How many times the slot has closed its connection to recycle it.</summary>
  public int Recycles { get; private set; }

  /// <summary>
  /// The slot's connection, opened if it is not open. A connection closed under the slot (a retrying EF Core execution
  /// strategy closes a broken one) is replaced, so a cycle never starts on a dead connection.
  /// </summary>
  /// <param name="cancellationToken">Cancels the open.</param>
  /// <returns>The open connection; the slot owns it, so the caller must not dispose it.</returns>
  public async ValueTask<NpgsqlConnection> AcquireAsync(CancellationToken cancellationToken = default) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (_connection is { State: not System.Data.ConnectionState.Open }) {
      await ReleaseAsync().ConfigureAwait(false);
    }
    if (_connection is null) {
      _connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
      _openedAt = _timeProvider.GetUtcNow();
    }
    return _connection;
  }

  /// <summary>Ends a cycle: closes the connection when the policy says to recycle it.</summary>
  /// <param name="heavyCycleEnded">True when the cycle ran heavy work (a maintenance pass, an integrity sweep).</param>
  /// <returns>True when the connection was closed.</returns>
  public async ValueTask<bool> EndCycleAsync(bool heavyCycleEnded) {
    if (_connection is null || !_policy.ShouldRecycle(_timeProvider.GetUtcNow() - _openedAt, heavyCycleEnded)) {
      return false;
    }
    await ReleaseAsync().ConfigureAwait(false);
    Recycles++;
    return true;
  }

  /// <summary>Closes the connection, if open (for example when the instance loses the role the lane serves).</summary>
  public async ValueTask ReleaseAsync() {
    var connection = _connection;
    _connection = null;
    if (connection is not null) {
      // Unpooled, so disposing closes the session and the backend exits with everything it cached.
      await connection.DisposeAsync().ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Closes the connection, if open, without awaiting: for the role-loss release, which runs inside the duty check every
  /// role-gated worker makes. Unpooled, so the close sends the server its terminate message and the backend exits.
  /// </summary>
  public void Release() {
    var connection = _connection;
    _connection = null;
    connection?.Dispose();
  }

  /// <summary>The slot's connection string: <paramref name="connectionString"/>, unpooled, its application name suffixed.</summary>
  /// <param name="connectionString">The lane's resolved connection string.</param>
  /// <param name="slotName">The slot's name.</param>
  /// <returns>The connection string the slot opens.</returns>
  public static string ShapeConnectionString(string connectionString, string slotName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
    var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
    var name = string.IsNullOrEmpty(builder.ApplicationName) ? DEFAULT_APPLICATION_NAME : builder.ApplicationName;
    builder.ApplicationName = name + "-" + slotName;
    return builder.ConnectionString;
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    if (_disposed) {
      return;
    }
    _disposed = true;
    await ReleaseAsync().ConfigureAwait(false);
    await _dataSource.DisposeAsync().ConfigureAwait(false);
  }
}
