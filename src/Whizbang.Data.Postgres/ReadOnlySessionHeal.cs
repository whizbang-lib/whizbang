// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Heals a pooled server session another client left read-only (#3019). Behind a transaction-mode pooler a session setting
/// belongs to the server connection, not the client: a session-level <c>SET default_transaction_read_only = on</c> issued
/// through the pooler by any client of the same database and login makes every later transaction on that server
/// connection read-only until the pooler recycles it, and every write fails with SQLSTATE 25006.
/// </summary>
/// <remarks>
/// <para>
/// A framework statement (every one runs as a <see cref="WhizbangNpgsqlCommand"/>) that meets 25006 on a connection that
/// keeps its session across borrowers (<c>No Reset On Close</c>, which <see cref="PostgresTransactionPooler"/> sets on a
/// connection marked <c>Whizbang:Postgres:&lt;name&gt;:TransactionPooler</c>) runs once more in one transaction: the
/// transaction first sets itself read-write and resets the session's read-only default, then runs the statement as it
/// was written, then commits. Heal and retry are one transaction because the pooler hands a server connection to one
/// client for a whole transaction, and may hand the next transaction a different one. The default is reset only when it came from a session (<c>pg_settings.source = 'session'</c>); a
/// database-, role- or server-level default is deliberate, so the heal raises 25006 itself and the original failure
/// surfaces unchanged, as it does on a standby, where no transaction can be read-write.
/// </para>
/// <para>
/// A statement inside a transaction cannot run again: the transaction has failed, and a transaction sets itself
/// read-write only before its first statement. The retry meets the failed transaction (25P02), so the session is healed
/// while that transaction still holds it, the transaction is replaced by an empty one for its caller to roll back, and
/// the original failure surfaces: the caller's retry (a transient failure, <c>read_only_session</c>; Entity Framework
/// Core's retrying strategy, given <see cref="READ_ONLY_SQL_STATE"/>) then writes on a healed session.
/// </para>
/// <para>
/// Nothing is added to a statement that succeeds. Each heal is counted (<see cref="HEALS"/>), and the first heal of each
/// server backend is logged once, naming its process id, so the client that sets the default can be found.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionHealSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionRouteSqlTests.cs</tests>
public static partial class ReadOnlySessionHeal {
#pragma warning disable CA1707
  /// <summary>The counter of read-only sessions healed, on the <see cref="DbStatementMetrics.METER_NAME"/> meter.</summary>
  public const string HEALS = "whizbang.db.read_only_session_heals";
#pragma warning restore CA1707

  /// <summary>The logging category the heal warns under.</summary>
  internal const string LOGGER_CATEGORY = "Whizbang.Data.Postgres.ReadOnlySessionHeal";

#pragma warning disable CA1707
  /// <summary>
  /// SQLSTATE read_only_sql_transaction, which the heal answers and which a retrying Entity Framework Core strategy must
  /// retry: a transaction that met it fails once, after the session is healed.
  /// </summary>
  public const string READ_ONLY_SQL_STATE = "25006";
#pragma warning restore CA1707

  /// <summary>SQLSTATE in_failed_sql_transaction: the retry ran inside a transaction that had already failed.</summary>
  internal const string IN_FAILED_TRANSACTION_SQL_STATE = "25P02";

  /// <summary>The notice the heal raises when it reset a session's default, followed by the backend's process id.</summary>
  internal const string HEALED_NOTICE = "whizbang.read_only_session_healed=";

  /// <summary>
  /// The heal: a session's read-only default is reset; any other read-only default is left as set, and the transaction
  /// fails as the statement did. No result set, so the statement's own results are the first the caller reads.
  /// </summary>
  internal const string HEAL_SQL = """
    DO $whizbang_heal$
    BEGIN
      IF current_setting('default_transaction_read_only') = 'on' THEN
        IF (SELECT s.source FROM pg_catalog.pg_settings s WHERE s.name = 'default_transaction_read_only') = 'session' THEN
          PERFORM set_config('default_transaction_read_only', 'off', false);
          RAISE NOTICE 'whizbang.read_only_session_healed=%', pg_backend_pid();
        ELSE
          RAISE EXCEPTION USING ERRCODE = '25006',
            MESSAGE = 'the read-only default was not set by a session; it is left as set';
        END IF;
      END IF;
    END
    $whizbang_heal$
    """;

  /// <summary>
  /// What a retry sends first, in one round trip: a transaction, read-write whatever the session's default, with the heal
  /// as its first statement.
  /// </summary>
  internal const string BEGIN_SQL = "BEGIN;\nSET TRANSACTION READ WRITE;\n" + HEAL_SQL;

  /// <summary>The heal of a session a failed transaction holds: see <see cref="HealRetry.Abandon"/>.</summary>
  internal const string FAILED_TRANSACTION_HEAL_SQL = "ROLLBACK;\nBEGIN;\n" + HEAL_SQL + ";\nCOMMIT;\nBEGIN";

  private const string COMMIT_SQL = "COMMIT";
  private const string ROLLBACK_SQL = "ROLLBACK";

  private static readonly Meter _meter = new(DbStatementMetrics.METER_NAME);
  private static readonly Counter<long> _heals = _meter.CreateCounter<long>(
    HEALS, description: "Pooled server sessions another client left read-only that the framework healed (#3019)");
  private static readonly ConcurrentDictionary<int, byte> _warned = new();
  private static ILogger _logger = NullLogger.Instance;

  /// <summary>
  /// Gives the heal the logger it warns on. Called by the schema initialization registration as the host builds its
  /// initializer; a test configures its own. Configuring again starts the once-per-backend warnings over.
  /// </summary>
  /// <param name="logger">The logger, or <see langword="null"/> to warn nowhere.</param>
  public static void Configure(ILogger? logger) {
    _logger = logger ?? NullLogger.Instance;
    _warned.Clear();
  }

  /// <summary>
  /// Whether <paramref name="failure"/> is a read-only transaction on a connection whose session other borrowers share.
  /// Read only after a failure: a statement that succeeds pays nothing.
  /// </summary>
  internal static bool Applies(PostgresException failure, NpgsqlConnection connection) =>
    failure.SqlState == READ_ONLY_SQL_STATE
    && new NpgsqlConnectionStringBuilder(connection.ConnectionString).NoResetOnClose;

  /// <summary>
  /// Runs <paramref name="command"/> once more in a transaction that first sets itself read-write and heals the session.
  /// When the retry fails as well, the original failure is thrown, unchanged; when it failed because the statement was in
  /// a transaction, which has failed and so cannot run it again, the session is healed first, while that transaction
  /// still holds it.
  /// </summary>
  internal static T Retry<T>(NpgsqlCommand command, PostgresException original, Func<HealRetry, T> run) {
    using var retry = new HealRetry(command);
    T result = default!;
    var failedAgain = false;
    try {
      retry.Begin();
      result = run(retry);
    } catch (PostgresException again) {
      failedAgain = true;
      retry.Abandon(again);
    }
    if (failedAgain) {
      ExceptionDispatchInfo.Throw(original);
    }
    return result;
  }

  /// <inheritdoc cref="Retry{T}(NpgsqlCommand, PostgresException, Func{HealRetry, T})"/>
  internal static async Task<T> RetryAsync<T>(
      NpgsqlCommand command, PostgresException original, Func<HealRetry, CancellationToken, Task<T>> run,
      CancellationToken cancellationToken) {
    using var retry = new HealRetry(command);
    T result = default!;
    var failedAgain = false;
    try {
      await retry.BeginAsync(cancellationToken).ConfigureAwait(false);
      result = await run(retry, cancellationToken).ConfigureAwait(false);
    } catch (PostgresException again) {
      failedAgain = true;
      await retry.AbandonAsync(again, cancellationToken).ConfigureAwait(false);
    }
    if (failedAgain) {
      ExceptionDispatchInfo.Throw(original);
    }
    return result;
  }

  /// <summary>
  /// One retry of a failed statement on the statement's own connection; it watches the connection's notices for the heal
  /// while it lives, and counts the heal once it ends.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The retry is one transaction, which the pooler cannot split across server connections: one round trip begins it,
  /// sets it read-write and heals the session (<see cref="BEGIN_SQL"/>); the statement then runs as it was written, with
  /// its parameters, so its results, and the per-statement row counts a caller such as Entity Framework Core reads by
  /// position, are its own; the transaction commits after a non-query or a scalar, and as a reader closes.
  /// </para>
  /// <para>
  /// A reader belongs to its caller, so the command a reader runs on is left to the collector rather than disposed under
  /// it: it holds no unmanaged resource of its own.
  /// </para>
  /// </remarks>
  internal sealed class HealRetry : IDisposable {
    private readonly NpgsqlCommand _command;
    private readonly NpgsqlConnection _connection;
    private int? _healedBackend;

    internal HealRetry(NpgsqlCommand command) {
      _command = command;
      _connection = command.Connection!;
      _connection.Notice += _onNotice;
    }

    /// <summary>Begins the retry's transaction, read-write, with the session healed.</summary>
    internal void Begin() {
      using var begin = _plain(BEGIN_SQL);
      begin.ExecuteNonQuery();
    }

    /// <inheritdoc cref="Begin"/>
    internal async Task BeginAsync(CancellationToken cancellationToken) {
      await using var begin = _plain(BEGIN_SQL);
      await begin.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal int ExecuteNonQuery() {
      using var again = _again();
      var rows = again.ExecuteNonQuery();
      _commit();
      return rows;
    }

    internal async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) {
      await using var again = _again();
      var rows = await again.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      await _commitAsync(cancellationToken).ConfigureAwait(false);
      return rows;
    }

    internal object? ExecuteScalar() {
      using var again = _again();
      var value = again.ExecuteScalar();
      _commit();
      return value;
    }

    internal async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) {
      await using var again = _again();
      var value = await again.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
      await _commitAsync(cancellationToken).ConfigureAwait(false);
      return value;
    }

    // Read as DbCommand: the retry's command is a plain Npgsql one, and DbCommand's reader is virtual.
    internal DbDataReader ExecuteReader(CommandBehavior behavior) =>
      _commitOnClose(((DbCommand)_again()).ExecuteReader(behavior));

    internal async Task<DbDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
      _commitOnClose(await ((DbCommand)_again()).ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Ends a retry that failed. When it failed because the statement's own transaction had failed (25P02), the session
    /// is healed while that transaction still holds it: the transaction is rolled back (it has failed, and would be), the
    /// session's default is reset in a transaction of its own, and a new transaction is begun in its place, so the
    /// caller's transaction is still there to roll back; one round trip, so the pooler cannot hand the session over
    /// between. A heal the default's source refuses fails the new transaction, which the caller's rollback ends. Any other
    /// failure (a deliberate default, a standby, the statement's own) rolls back the retry's transaction.
    /// </summary>
    internal void Abandon(PostgresException failure) {
      if (failure.SqlState != IN_FAILED_TRANSACTION_SQL_STATE) {
        _execute(ROLLBACK_SQL);
        return;
      }
      try {
        _execute(FAILED_TRANSACTION_HEAL_SQL);
      } catch (PostgresException refused) {
        _logNotHealed(refused);
      }
    }

    /// <inheritdoc cref="Abandon"/>
    internal async Task AbandonAsync(PostgresException failure, CancellationToken cancellationToken) {
      if (failure.SqlState != IN_FAILED_TRANSACTION_SQL_STATE) {
        await _executeAsync(ROLLBACK_SQL, cancellationToken).ConfigureAwait(false);
        return;
      }
      try {
        await _executeAsync(FAILED_TRANSACTION_HEAL_SQL, cancellationToken).ConfigureAwait(false);
      } catch (PostgresException refused) {
        _logNotHealed(refused);
      }
    }

    public void Dispose() {
      _connection.Notice -= _onNotice;
      if (_healedBackend is { } backend) {
        _healed(backend);
      }
    }

    private void _commit() => _execute(COMMIT_SQL);

    private Task _commitAsync(CancellationToken cancellationToken) => _executeAsync(COMMIT_SQL, cancellationToken);

    // The retry's transaction ends with its reader: a reader the caller abandons mid-way commits what the server ran,
    // and one a failure ended answers COMMIT with a rollback. Npgsql reuses one reader per connection, so the handler
    // leaves before it commits, or the commit's own reader closing would run it again.
    private DbDataReader _commitOnClose(DbDataReader reader) {
      var npgsqlReader = (NpgsqlDataReader)reader;
      EventHandler? onClosed = null;
      onClosed = (_, _) => {
        npgsqlReader.ReaderClosed -= onClosed;
        _commit();
      };
      npgsqlReader.ReaderClosed += onClosed;
      return reader;
    }

    private void _execute(string sql) {
      using var command = _plain(sql);
      command.ExecuteNonQuery();
    }

    private async Task _executeAsync(string sql, CancellationToken cancellationToken) {
      await using var command = _plain(sql);
      await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

#pragma warning disable RS0030, CA2000 // the heal's own commands, on the session it heals; a reader's are its caller's
    private NpgsqlCommand _plain(string sql) =>
      new(sql, _connection, _command.Transaction) { CommandTimeout = _command.CommandTimeout };

    private NpgsqlCommand _again() {
      var again = _plain(_command.CommandText);
      foreach (NpgsqlParameter parameter in _command.Parameters) {
        again.Parameters.Add(parameter.Clone());
      }
      return again;
    }
#pragma warning restore RS0030, CA2000

    private void _onNotice(object sender, NpgsqlNoticeEventArgs e) {
      if (e.Notice.MessageText.StartsWith(HEALED_NOTICE, StringComparison.Ordinal)
          && int.TryParse(e.Notice.MessageText.AsSpan(HEALED_NOTICE.Length), out var pid)) {
        _healedBackend = pid;
      }
    }
  }

  private static void _logNotHealed(PostgresException refused) => LogNotHealed(_logger, refused.SqlState, refused.MessageText);

  private static void _healed(int backend) {
    _heals.Add(1);
    if (_warned.TryAdd(backend, 0)) {
      LogHealed(_logger, backend);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "A pooled database session was read-only by a session-level default another client left on it (server " +
              "backend {BackendPid}): every write on it failed with SQLSTATE 25006. Whizbang reset the session's default " +
              "and ran the statement again. Find the client that sets default_transaction_read_only through the pooler " +
              "with this service's login; this is logged once per backend (#3019)")]
  private static partial void LogHealed(ILogger logger, int backendPid);

  [LoggerMessage(EventId = 2, Level = LogLevel.Debug,
    Message = "A failed transaction's read-only session was not healed ({SqlState}: {Reason}); the statement's own failure " +
              "surfaces (#3019)")]
  private static partial void LogNotHealed(ILogger logger, string sqlState, string reason);
}
