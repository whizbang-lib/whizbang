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
/// A framework command that meets 25006 on a connection that keeps its session across borrowers
/// (<c>No Reset On Close</c>, which <see cref="PostgresTransactionPooler"/> sets on a connection marked
/// <c>Whizbang:Postgres:&lt;name&gt;:TransactionPooler</c>) runs once more, as one batch and so one transaction: the
/// transaction first sets itself read-write, then resets the session's read-only default, then runs the statement. Heal
/// and retry are one transaction because the pooler may hand the next transaction a different server connection. The
/// default is reset only when it came from a session (<c>pg_settings.source = 'session'</c>); a database-, role- or
/// server-level default is deliberate, so the batch raises 25006 itself and the original failure surfaces unchanged, as it
/// does on a standby, where no transaction can be read-write.
/// </para>
/// <para>
/// Nothing is added to a statement that succeeds. Each heal is counted (<see cref="HEALS"/>), and the first heal of each
/// server backend is logged once, naming its process id, so the client that sets the default can be found.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ReadOnlySessionHealSqlTests.cs</tests>
public static partial class ReadOnlySessionHeal {
#pragma warning disable CA1707
  /// <summary>The counter of read-only sessions healed, on the <see cref="DbStatementMetrics.METER_NAME"/> meter.</summary>
  public const string HEALS = "whizbang.db.read_only_session_heals";
#pragma warning restore CA1707

  /// <summary>The logging category the heal warns under.</summary>
  internal const string LOGGER_CATEGORY = "Whizbang.Data.Postgres.ReadOnlySessionHeal";

  /// <summary>SQLSTATE read_only_sql_transaction.</summary>
  internal const string READ_ONLY_SQL_STATE = "25006";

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
  /// Runs <paramref name="command"/> once more with the heal in front of it, as one batch. When the retry fails as well,
  /// the original failure is thrown, unchanged.
  /// </summary>
  internal static async Task<T> RetryAsync<T>(
      NpgsqlCommand command, PostgresException original, Func<NpgsqlBatch, NpgsqlBatchCommand, Task<T>> run) {
    var connection = command.Connection!;
    // A batch holds no unmanaged resource of its own, and a reader run on it is the caller's to dispose, so the batch is
    // left to the collector rather than disposed under a reader still being read.
#pragma warning disable CA2000
    var batch = new NpgsqlBatch(connection, command.Transaction) { Timeout = command.CommandTimeout };
#pragma warning restore CA2000
    batch.BatchCommands.Add(new NpgsqlBatchCommand("SET TRANSACTION READ WRITE"));
    batch.BatchCommands.Add(new NpgsqlBatchCommand(HEAL_SQL));
    var statement = new NpgsqlBatchCommand(command.CommandText);
    foreach (NpgsqlParameter parameter in command.Parameters) {
      statement.Parameters.Add(parameter.Clone());
    }
    batch.BatchCommands.Add(statement);
    int? healedBackend = null;
    void onNotice(object sender, NpgsqlNoticeEventArgs e) {
      if (e.Notice.MessageText.StartsWith(HEALED_NOTICE, StringComparison.Ordinal)
          && int.TryParse(e.Notice.MessageText.AsSpan(HEALED_NOTICE.Length), out var pid)) {
        healedBackend = pid;
      }
    }
    connection.Notice += onNotice;
    T result = default!;
    var failedAgain = false;
    try {
      result = await run(batch, statement).ConfigureAwait(false);
    } catch (PostgresException) {
      // The retry failed too (a deliberate read-only default, a standby, or a failure of the statement's own): the caller
      // sees the failure it first met.
      failedAgain = true;
    } finally {
      connection.Notice -= onNotice;
    }
    if (failedAgain) {
      ExceptionDispatchInfo.Throw(original);
    }
    if (healedBackend is { } backend) {
      _healed(backend);
    }
    return result;
  }

  /// <summary>Runs a read the caller consumes: the batch lives as long as its reader.</summary>
  internal static Task<DbDataReader> RetryReaderAsync(
      NpgsqlCommand command, PostgresException original, CommandBehavior behavior, CancellationToken cancellationToken) =>
    RetryAsync<DbDataReader>(command, original, async (batch, _) =>
      await batch.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false));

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
}
