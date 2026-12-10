// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3019: behind a transaction-mode pooler a session setting belongs to the server connection, so a session-level
/// <c>SET default_transaction_read_only = on</c> another client left on a pooled server connection made every later write
/// on it fail with SQLSTATE 25006 until the pooler recycled it. The framework heals it: a command that meets 25006 on a
/// connection that keeps sessions across borrowers (<c>No Reset On Close</c>, which a connection marked
/// <c>TransactionPooler</c> sets) runs once more in one transaction that sets itself read-write and resets the session's
/// default, when, and only when, the read-only default came from a session. A database-, role- or server-level default is
/// deliberate and surfaces unchanged.
/// </summary>
/// <remarks>
/// A direct Npgsql pool of one connection with <c>No Reset On Close</c> hands the same server session to every borrower,
/// as a transaction-mode pooler hands its server connection to its clients, so a session setting one borrower leaves
/// reaches the next.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/WhizbangCommand.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ReadOnlySessionHeal.cs</code-under-test>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
[Category("Integration")]
[NotInParallel("ReadOnlySessionHeal")]   // the heal's logger and counter are process-wide
public class ReadOnlySessionHealSqlTests : PostgresTestBase {
  [Test]
  public async Task APooledSessionLeftReadOnly_IsHealed_AndTheWriteSucceeds_WithinOneRetryAsync() {
    var pooled = await _pooledWithTableAsync();
    await _poisonAsync(pooled);
    var logger = new CapturingLogger();
    ReadOnlySessionHeal.Configure(logger);
    using var heals = new HealCounter();

    await using (var conn = new NpgsqlConnection(pooled)) {
      await conn.OpenAsync();
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
      insert.Parameters.AddWithValue("id", 1);
      await Assert.That(await insert.ExecuteNonQueryAsync()).IsEqualTo(1)
        .Because("the write runs again in a transaction that set itself read-write, on whichever server session it landed");
    }

    await Assert.That(await _scalarAsync<long>(ConnectionString, "SELECT count(*) FROM heal_probe")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<string>(pooled, "SHOW default_transaction_read_only")).IsEqualTo("off")
      .Because("the session's read-only default was reset in the same transaction, so the next borrower writes at once");
    await Assert.That(heals.Healed).IsEqualTo(1L).Because("one heal is counted");
    await Assert.That(logger.Warnings.Count(w => w.Contains("read-only", StringComparison.Ordinal)
        && w.Contains("backend", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("one warning names the backend whose session was read-only");
    NpgsqlConnection.ClearPool(new NpgsqlConnection(pooled));
  }

  [Test]
  public async Task APositionalCommand_AndAScalar_AreHealedTooAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    await _poisonAsync(pooled);

    await using (var conn = new NpgsqlConnection(pooled)) {
      await conn.OpenAsync();
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES ($1) RETURNING id";
      insert.Parameters.Add(new NpgsqlParameter { Value = 7 });
      await Assert.That(await insert.ExecuteScalarAsync()).IsEqualTo(7)
        .Because("a positional command runs again with its parameters, and its own result is the first the caller reads");
    }
    await _poisonAsync(pooled);
    await using (var conn = new NpgsqlConnection(pooled)) {
      await conn.OpenAsync();
      await using var read = conn.CreateWhizbangCommand();
      read.CommandText = "INSERT INTO heal_probe (id) VALUES (@id) RETURNING id";
      read.Parameters.AddWithValue("id", 8);
      // As Dapper runs a query: through DbCommand, whose reader the attributed command heals. (NpgsqlCommand hides
      // ExecuteReaderAsync with a method of its own, which a command held as NpgsqlCommand calls instead.)
      await using var reader = await ((System.Data.Common.DbCommand)read).ExecuteReaderAsync();
      await Assert.That(await reader.ReadAsync()).IsTrue();
      await Assert.That(reader.GetInt32(0)).IsEqualTo(8).Because("a reader reads the command's own rows first");
    }
    NpgsqlConnection.ClearPool(new NpgsqlConnection(pooled));
  }

  /// <summary>
  /// The retry can land on a session that is not read-only (a pooler hands it another server connection): the statement
  /// runs, nothing is reset, and nothing is counted. Other notices the statement raises are not taken for a heal.
  /// </summary>
  [Test]
  public async Task ARetryOnASessionThatIsNotReadOnly_RunsTheStatement_AndCountsNoHealAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await _executeAsync(ConnectionString, """
      CREATE SEQUENCE heal_calls;
      CREATE FUNCTION heal_once() RETURNS INTEGER AS $$
      BEGIN
        IF nextval('heal_calls') = 1 THEN
          RAISE EXCEPTION USING ERRCODE = '25006', MESSAGE = 'read-only, once';
        END IF;
        RAISE NOTICE 'another notice';
        RAISE NOTICE 'whizbang.read_only_session_healed=not-a-backend';
        RETURN 5;
      END $$ LANGUAGE plpgsql;
      """);

    await using (var conn = new NpgsqlConnection(pooled)) {
      await conn.OpenAsync();
      await using var call = conn.CreateWhizbangCommand();
      call.CommandText = "SELECT heal_once()";
      await Assert.That(await call.ExecuteScalarAsync()).IsEqualTo(5).Because("the statement runs again and returns its own result");
    }

    await Assert.That(heals.Healed).IsEqualTo(0L).Because("no session's default was reset, so no heal is counted");
    NpgsqlConnection.ClearPool(new NpgsqlConnection(pooled));
  }

  [Test]
  public async Task ADatabaseLevelReadOnlyDefault_IsNeverOverridden_AndSurfacesUnchangedAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    var database = new NpgsqlConnectionStringBuilder(ConnectionString).Database!;
    await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" SET default_transaction_read_only = on");
    try {
      await using var conn = new NpgsqlConnection(pooled);
      await conn.OpenAsync();
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
      insert.Parameters.AddWithValue("id", 2);

      var failure = await Assert.That(async () => await insert.ExecuteNonQueryAsync()).Throws<PostgresException>();
      await Assert.That(failure!.SqlState).IsEqualTo("25006").Because("a database's own read-only default is deliberate");
      await using var source = conn.CreateCommand();
      source.CommandText = "SELECT source FROM pg_settings WHERE name = 'default_transaction_read_only'";
      await Assert.That(await source.ExecuteScalarAsync()).IsEqualTo("database")
        .Because("the default is left where the database set it, on the same session");
      await Assert.That(heals.Healed).IsEqualTo(0L);
    } finally {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(pooled));
      await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" RESET default_transaction_read_only");
    }
    await Assert.That(await _scalarAsync<long>(ConnectionString, "SELECT count(*) FROM heal_probe")).IsEqualTo(0L);
  }

  [Test]
  public async Task ARoleLevelReadOnlyDefault_IsNeverOverridden_AndSurfacesUnchangedAsync() {
    await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    var role = "heal_ro_" + Guid.NewGuid().ToString("N")[..12];
    await _executeAsync(ConnectionString, $"CREATE ROLE {role} LOGIN PASSWORD 'heal-probe'");
    await _executeAsync(ConnectionString, $"GRANT INSERT, SELECT ON heal_probe TO {role}");
    await _executeAsync(ConnectionString, $"ALTER ROLE {role} SET default_transaction_read_only = on");
    var asRole = new NpgsqlConnectionStringBuilder(ConnectionString) {
      Username = role,
      Password = "heal-probe",
      NoResetOnClose = true,
      MaxPoolSize = 1,
      ApplicationName = role,
    }.ConnectionString;
    try {
      await using var conn = new NpgsqlConnection(asRole);
      await conn.OpenAsync();
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
      insert.Parameters.AddWithValue("id", 3);

      var failure = await Assert.That(async () => await insert.ExecuteNonQueryAsync()).Throws<PostgresException>();
      await Assert.That(failure!.SqlState).IsEqualTo("25006").Because("a role's own read-only default is deliberate");
    } finally {
      NpgsqlConnection.ClearPool(new NpgsqlConnection(asRole));
      await _executeAsync(ConnectionString, $"DROP OWNED BY {role}; DROP ROLE {role}");
    }
  }

  [Test]
  public async Task AConnectionThatResetsItsSession_IsNotHealed_AndTheFailureSurfacesAsync() {
    await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using (var set = conn.CreateCommand()) {
      set.CommandText = "SET default_transaction_read_only = on";
      await set.ExecuteNonQueryAsync();
    }
    await using var insert = conn.CreateWhizbangCommand();
    insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
    insert.Parameters.AddWithValue("id", 4);

    var failure = await Assert.That(async () => await insert.ExecuteNonQueryAsync()).Throws<PostgresException>();
    await Assert.That(failure!.SqlState).IsEqualTo("25006")
      .Because("a connection reset on every return is never shared with another client, so its session is its own");
    await Assert.That(heals.Healed).IsEqualTo(0L);
  }

  // ===== Helpers =====

  /// <summary>A pool of one server session that keeps its settings across borrowers, over a table to write to.</summary>
  private async Task<string> _pooledWithTableAsync() {
    await _executeAsync(ConnectionString, "CREATE TABLE heal_probe (id INTEGER PRIMARY KEY)");
    return new NpgsqlConnectionStringBuilder(ConnectionString) {
      NoResetOnClose = true,
      MaxPoolSize = 1,
      ApplicationName = "heal-" + Guid.NewGuid().ToString("N")[..12],
    }.ConnectionString;
  }

  /// <summary>Another client of the pool leaves its session read-only, as a session-level SET through a pooler does.</summary>
  private static Task _poisonAsync(string pooled) => _executeAsync(pooled, "SET default_transaction_read_only = on");

  private static async Task _executeAsync(string connectionString, string sql) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(string connectionString, string sql) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Counts the heals the process records while it is alive.</summary>
  private sealed class HealCounter : IDisposable {
    private readonly MeterListener _listener = new();
    private long _healed;

    public HealCounter() {
      _listener.InstrumentPublished = (instrument, listener) => {
        if (instrument.Meter.Name == DbStatementMetrics.METER_NAME && instrument.Name == ReadOnlySessionHeal.HEALS) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _healed, value));
      _listener.Start();
    }

    public long Healed => Interlocked.Read(ref _healed);

    public void Dispose() => _listener.Dispose();
  }

  private sealed class CapturingLogger : ILogger {
    public ConcurrentQueue<string> All { get; } = new();
    public IEnumerable<string> Warnings => All;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        All.Enqueue(formatter(state, exception));
      }
    }
  }
}
