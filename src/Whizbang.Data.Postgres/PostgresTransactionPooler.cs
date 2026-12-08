// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Whether a connection goes through a transaction-mode pooler (#2347):
/// <c>Whizbang:Postgres:&lt;connection&gt;:TransactionPooler</c>, keyed by the connection's name the same way its
/// connection string and its command timeout are. Off by default.
/// </summary>
/// <remarks>
/// Npgsql resets a pooled session with <c>DISCARD ALL</c> each time a connection returns to its pool. Behind a
/// transaction-mode pooler that reset does nothing useful (the pooler hands out a different server session per
/// transaction) and costs one statement per return, so a connection marked as behind one sets
/// <c>No Reset On Close=true</c>. Against a direct server the reset keeps one borrower's session state from reaching the
/// next, and W! cannot tell from a connection string whether a pooler sits behind the host, so the operator says so.
/// Auto-prepare is left as it is (off unless the consumer set it): prepared statements do not survive a pooler that
/// swaps the server session. Called by generated code and by the pooled connection lanes.
/// <para>
/// A client connection to a transaction-mode pooler holds no server backend between transactions, but opening one costs
/// the pooler a login, which on a managed pooler includes an authentication lookup. Npgsql closes an idle pooled
/// connection after 300 seconds, so every periodic job spaced further apart than that logged in again (#2910). A marked
/// connection therefore stays open for <c>Whizbang:ConnectionLanes:PooledIdleLifetimeSeconds</c> (default 1800) and
/// keeps <c>PooledMinPoolSize</c> connections warm (default 1, never more than the pool's maximum), and has no
/// <c>Connection Lifetime</c> cap (Npgsql's default is an hour). A value the connection string sets itself wins.
/// </para>
/// </remarks>
/// <docs>operations/configuration/configuration-reference#transaction-mode-poolers</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresTransactionPoolerTests.cs</tests>
public static class PostgresTransactionPooler {
  /// <summary>Whether <paramref name="connectionName"/> is marked as behind a transaction-mode pooler.</summary>
  /// <param name="configuration">The configuration, or null.</param>
  /// <param name="connectionName">The connection's name.</param>
  /// <returns>True only when the key is set to true.</returns>
  public static bool IsConfigured(IConfiguration? configuration, string connectionName) =>
    Whizbang.Core.Configuration.WhizbangConnectionStrings.IsMarkedTransactionPooler(configuration, connectionName);

  /// <summary>Stops the session reset on close when the connection is marked as behind a pooler.</summary>
  /// <param name="configuration">The configuration, or null.</param>
  /// <param name="connectionName">The connection's name.</param>
  /// <param name="builder">The connection string being built.</param>
  public static void Apply(IConfiguration? configuration, string connectionName, NpgsqlConnectionStringBuilder builder) {
    ArgumentNullException.ThrowIfNull(builder);
    if (!IsConfigured(configuration, connectionName)) {
      return;
    }
    builder.NoResetOnClose = true;
    var written = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = builder.ConnectionString };
    var lanes = configuration!.GetSection(ConnectionLaneOptions.SECTION);
    if (!written.ContainsKey(IDLE_LIFETIME_KEYWORD)) {
      builder.ConnectionIdleLifetime = _read(lanes, nameof(ConnectionLaneOptions.PooledIdleLifetimeSeconds),
        ConnectionLaneOptions.DEFAULT_POOLED_IDLE_LIFETIME_SECONDS);
    }
    // Npgsql closes a connection an hour after it opened by default; a client connection to a pooler pins no backend, so
    // that is a login an hour for nothing.
    if (!written.ContainsKey(LIFETIME_KEYWORD)) {
      builder.ConnectionLifetime = 0;
    }
    if (!written.ContainsKey(MIN_POOL_SIZE_KEYWORD)) {
      builder.MinPoolSize = Math.Min(builder.MaxPoolSize,
        _read(lanes, nameof(ConnectionLaneOptions.PooledMinPoolSize), ConnectionLaneOptions.DEFAULT_POOLED_MIN_POOL_SIZE));
    }
  }

  // The keywords NpgsqlConnectionStringBuilder writes a set value under, whichever synonym the string used.
  private const string IDLE_LIFETIME_KEYWORD = "Connection Idle Lifetime";
  private const string MIN_POOL_SIZE_KEYWORD = "Minimum Pool Size";
  private const string LIFETIME_KEYWORD = "Connection Lifetime";

  private static int _read(IConfiguration section, string key, int fallback) =>
    int.TryParse(section[key], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
      ? value
      : fallback;
}
