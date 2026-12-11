// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3019, every route: a framework statement that meets a pooled session another client left read-only is healed
/// whichever way the framework built and ran it. A command the framework constructs, one its factory hands out read
/// through the factory's own type, a synchronous call, a command of several statements, a command a data source creates,
/// and a Dapper call on a connection the Dapper driver opened each write on the poisoned session within one retry. A
/// statement inside a transaction cannot be run again (the transaction has failed, and a transaction sets itself
/// read-write only before its first statement), so it fails once, as its caller's retry expects, and the session is healed
/// before the pooler can hand it to anyone else. A statement that succeeds runs as the one statement it is.
/// </summary>
/// <remarks>
/// A direct Npgsql pool of one connection with <c>No Reset On Close</c> hands the same server session to every borrower,
/// as a transaction-mode pooler hands its server connection to its clients, so a session setting one borrower leaves
/// reaches the next.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/WhizbangNpgsqlCommand.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ReadOnlySessionHeal.cs</code-under-test>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
[Category("Integration")]
[NotInParallel("ReadOnlySessionHeal")]   // the heal's logger and counter are process-wide
public class ReadOnlySessionRouteSqlTests : PostgresTestBase {
  [Test]
  public async Task AFactoryCommand_ReadThroughItsOwnType_IsHealedAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    await _poisonAsync(pooled);

    await using (var conn = await _openAsync(pooled)) {
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id) RETURNING id";
      insert.Parameters.AddWithValue("id", 1);
      await using var reader = await insert.ExecuteReaderAsync();
      await Assert.That(await reader.ReadAsync()).IsTrue();
      await Assert.That(reader.GetInt32(0)).IsEqualTo(1).Because("the factory's command reads through the heal as its own type");
    }
    await _poisonAsync(pooled);
    await using (var conn = await _openAsync(pooled)) {
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES ($1) RETURNING id";
      insert.Parameters.Add(new NpgsqlParameter { Value = 2 });
      await using var reader = await insert.ExecuteReaderAsync(CommandBehavior.SingleRow);
      await Assert.That(await reader.ReadAsync()).IsTrue();
      await Assert.That(reader.GetInt32(0)).IsEqualTo(2).Because("so does a read that names its behavior");
    }
    _clear(pooled);
  }

  [Test]
#pragma warning disable S6966, RCS1261 // the synchronous calls are what is under test
  public async Task SynchronousStatements_AreHealedAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();

    await _poisonAsync(pooled);
    await using (var conn = await _openAsync(pooled)) {
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
      insert.Parameters.AddWithValue("id", 1);
      await Assert.That(insert.ExecuteNonQuery()).IsEqualTo(1);
    }
    await _poisonAsync(pooled);
    await using (var conn = await _openAsync(pooled)) {
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES ($1) RETURNING id";
      insert.Parameters.Add(new NpgsqlParameter { Value = 2 });
      await Assert.That(insert.ExecuteScalar()).IsEqualTo(2);
    }
    await _poisonAsync(pooled);
    await using (var conn = await _openAsync(pooled)) {
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id) RETURNING id";
      insert.Parameters.AddWithValue("id", 3);
      using var reader = insert.ExecuteReader();
      await Assert.That(reader.Read()).IsTrue();
      await Assert.That(reader.GetInt32(0)).IsEqualTo(3);
    }

    await Assert.That(await _scalarAsync<long>(ConnectionString, "SELECT count(*) FROM heal_probe")).IsEqualTo(3L);
    await Assert.That(heals.Healed).IsEqualTo(3L).Because("each synchronous statement healed the session it met");
    _clear(pooled);
  }
#pragma warning restore S6966, RCS1261

  [Test]
  public async Task ACommandOfSeveralStatements_IsHealed_WithItsNamedParametersAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    await _poisonAsync(pooled);

    await using (var conn = await _openAsync(pooled)) {
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@a); INSERT INTO heal_probe (id) VALUES (@b)";
      insert.Parameters.AddWithValue("a", 1);
      insert.Parameters.AddWithValue("b", 2);
      await Assert.That(await insert.ExecuteNonQueryAsync()).IsEqualTo(2)
        .Because("every statement of the command runs again, in the one transaction the heal sets read-write");
    }
    await _poisonAsync(pooled);
    await using (var conn = await _openAsync(pooled)) {
      await using var read = conn.CreateWhizbangCommand();
      read.CommandText = "INSERT INTO heal_probe (id) VALUES (3); SELECT count(*) FROM heal_probe";
      await Assert.That(await read.ExecuteScalarAsync()).IsEqualTo(3L).Because("so does a command of several with no parameters");
    }
    _clear(pooled);
  }

  [Test]
  public async Task AStatementInATransaction_FailsOnce_AndTheSessionIsHealedBeforeAnyoneElseHasItAsync() {
    var pooled = await _pooledWithTableAsync();
    var logger = new CapturingLogger();
    ReadOnlySessionHeal.Configure(logger);
    using var heals = new HealCounter();
    await _poisonAsync(pooled);

    await using (var conn = await _openAsync(pooled)) {
      await using var transaction = await conn.BeginTransactionAsync();
      await using var insert = conn.CreateWhizbangCommand();
      insert.Transaction = transaction;
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
      insert.Parameters.AddWithValue("id", 1);

      var failure = await Assert.That(async () => await insert.ExecuteNonQueryAsync()).Throws<PostgresException>();
      await Assert.That(failure!.SqlState).IsEqualTo("25006")
        .Because("a failed transaction cannot run its statement again: the caller sees the failure it met, and retries");
      await transaction.RollbackAsync();
    }

    await Assert.That(await _scalarAsync<string>(pooled, "SHOW default_transaction_read_only")).IsEqualTo("off")
      .Because("the session was healed while the failed transaction still held it, so the caller's retry writes");
    await Assert.That(heals.Healed).IsEqualTo(1L);
    await Assert.That(logger.Warnings.Count(w => w.Contains("backend", StringComparison.Ordinal))).IsEqualTo(1);
    await using (var conn = await _openAsync(pooled)) {
      await using var transaction = await conn.BeginTransactionAsync();
      await using var insert = conn.CreateWhizbangCommand();
      insert.Transaction = transaction;
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
      insert.Parameters.AddWithValue("id", 1);
      await Assert.That(await insert.ExecuteNonQueryAsync()).IsEqualTo(1);
      await transaction.CommitAsync();
    }
    await Assert.That(await _scalarAsync<long>(ConnectionString, "SELECT count(*) FROM heal_probe")).IsEqualTo(1L)
      .Because("the failed attempt wrote nothing; only the retry did");
    _clear(pooled);
  }

  [Test]
  public async Task AStatementInATransaction_OnADatabaseDefault_LeavesTheDefaultAsSetAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    var database = new NpgsqlConnectionStringBuilder(ConnectionString).Database!;
    await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" SET default_transaction_read_only = on");
    try {
      await using var conn = await _openAsync(pooled);
      await using (var transaction = await conn.BeginTransactionAsync()) {
        await using var insert = conn.CreateWhizbangCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO heal_probe (id) VALUES (@id)";
        insert.Parameters.AddWithValue("id", 1);

        var failure = await Assert.That(async () => await insert.ExecuteNonQueryAsync()).Throws<PostgresException>();
        await Assert.That(failure!.SqlState).IsEqualTo("25006");
        await transaction.RollbackAsync();
      }
      await using var source = conn.CreateWhizbangCommand();
      source.CommandText = "SELECT source FROM pg_settings WHERE name = 'default_transaction_read_only'";
      await Assert.That(await source.ExecuteScalarAsync()).IsEqualTo("database")
        .Because("a database's own read-only default is deliberate, in a transaction as outside one");
      await Assert.That(heals.Healed).IsEqualTo(0L);
    } finally {
      _clear(pooled);
      await _executeAsync(ConnectionString, $"ALTER DATABASE \"{database}\" RESET default_transaction_read_only");
    }
  }

  /// <summary>A command the framework constructs, run as a scalar and read as a reader (the operation ledger's).</summary>
  [Test]
  public async Task TheOperationLedger_AConstructedCommand_WritesOnAPoisonedSessionAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    var instance = Guid.CreateVersion7();
    var ledger = new PgOperationLedger(
      new PostgresArchiveConnection(async ct => await _openAsync(pooled, ct), null),
      new Whizbang.Core.Observability.ServiceInstanceProvider(instance, "test", "test-host", 1));
    var request = new OperationRequest(Guid.CreateVersion7(), "Test.Balance", RebuildMode.InPlace, null,
      new RebuildOrigin(null, RebuildTrigger.Requested, null));

    await _poisonAsync(pooled);
    await Assert.That(await ledger.RequestAsync(request, OperationStart.Queued, CancellationToken.None)).IsTrue()
      .Because("a constructed command's scalar is healed");
    await _poisonAsync(pooled);
    var claimed = await ledger.ClaimAsync(3, CancellationToken.None);
    await Assert.That(claimed?.Request.OperationId).IsEqualTo(request.OperationId)
      .Because("so is a constructed command's reader, which a claim that writes reads through");
    await Assert.That(heals.Healed).IsEqualTo(2L);
    _clear(pooled);
  }

  /// <summary>A command run on a connection the framework opened, through its connection's own factory (a migration's record).</summary>
  [Test]
  public async Task AConnectionsCreatedCommand_WritesOnAPoisonedSessionAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await _poisonAsync(pooled);

    await using var conn = await _openAsync(pooled);
    await MigrationReversal.RecordAsync(conn, "wh_schema_migrations", "heal-probe.sql", MigrationReversal.Irreversible, CancellationToken.None);

    await Assert.That(heals.Healed).IsEqualTo(1L).Because("the record's update met the read-only session and healed it");
    _clear(pooled);
  }

  /// <summary>A command a data source creates (the subject key store's), on a session its login left read-only.</summary>
  [Test]
  public async Task ADataSourceCommand_WritesOnAPoisonedSessionAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    var application = new NpgsqlConnectionStringBuilder(pooled).ApplicationName!;
    await _poisonEveryLoginAsync(application);
    try {
      var store = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
        ConnectionString = pooled,
        KeyEncryptionKey = Convert.ToBase64String(new byte[32]),
        Schema = "heal_keys",
      });
      await store.EnsureSchemaAsync();

      await Assert.That(await _scalarAsync<long>(ConnectionString,
        "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'heal_keys'")).IsGreaterThan(0L)
        .Because("the store's schema was created on the session its login had left read-only");
      await Assert.That(heals.Healed).IsEqualTo(1L);
    } finally {
      await _executeAsync(ConnectionString, "DROP EVENT TRIGGER heal_poison_login");
    }
  }

  /// <summary>Dapper on a connection the Dapper driver's factory opened (the event store's, the request store's).</summary>
  [Test]
  public async Task DapperOnTheDriversConnectionFactory_IsHealedAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await _poisonAsync(pooled);

    using (var conn = await new PostgresConnectionFactory(pooled).CreateConnectionAsync()) {
      await Assert.That(await new DapperDbExecutor().ExecuteAsync(conn, "INSERT INTO heal_probe (id) VALUES (@Id)", new { Id = 1 }))
        .IsEqualTo(1);
    }
    await _poisonAsync(pooled);
    using (var conn = await new PostgresConnectionFactory(pooled).CreateConnectionAsync()) {
      await Assert.That(await conn.ExecuteScalarAsync<int>("INSERT INTO heal_probe (id) VALUES (@Id) RETURNING id", new { Id = 2 }))
        .IsEqualTo(2);
    }

    await Assert.That(heals.Healed).IsEqualTo(2L);
    _clear(pooled);
  }

  /// <summary>
  /// The heal costs nothing until it is needed: a statement that succeeds is sent once, as itself, with nothing before it.
  /// </summary>
  [Test]
  public async Task ASuccessfulStatement_IsSentOnce_AsItselfAsync() {
    var pooled = await _pooledWithTableAsync();
    var marker = "heal_marker_" + Guid.NewGuid().ToString("N")[..8];
    using var sent = new SentStatements(marker);

    await using (var conn = await _openAsync(pooled)) {
      await using var insert = conn.CreateWhizbangCommand();
      insert.CommandText = $"INSERT INTO heal_probe (id) SELECT 1 WHERE '{marker}' IS NOT NULL";
      await Assert.That(await insert.ExecuteNonQueryAsync()).IsEqualTo(1);
      await using var read = conn.CreateWhizbangCommand();
      read.CommandText = $"SELECT id FROM heal_probe WHERE '{marker}' IS NOT NULL";
      await using (var reader = await read.ExecuteReaderAsync()) {
        await Assert.That(await reader.ReadAsync()).IsTrue();
      }
      await using var scalar = conn.CreateWhizbangCommand();
      scalar.CommandText = $"SELECT count(*) FROM heal_probe WHERE '{marker}' IS NOT NULL";
      await Assert.That(await scalar.ExecuteScalarAsync()).IsEqualTo(1L);
    }

    await Assert.That(sent.Texts.Count).IsEqualTo(3).Because("three successful calls send three statements, and only those");
    await Assert.That(sent.Texts.All(t => !t.Contains("default_transaction_read_only", StringComparison.Ordinal)
        && !t.Contains("READ WRITE", StringComparison.Ordinal))).IsTrue()
      .Because("nothing of the heal is sent with a statement that succeeds");
    _clear(pooled);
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

  /// <summary>
  /// Every new session of <paramref name="application"/> on this database starts read-only by a session-level setting, as
  /// a session another client poisoned would be: for a pool the test cannot borrow from itself.
  /// </summary>
  private Task _poisonEveryLoginAsync(string application) => _executeAsync(ConnectionString, $"""
    CREATE FUNCTION heal_poison_login() RETURNS event_trigger LANGUAGE plpgsql AS $$
    BEGIN
      IF current_setting('application_name') = '{application}' THEN
        PERFORM set_config('default_transaction_read_only', 'on', false);
      END IF;
    END $$;
    CREATE EVENT TRIGGER heal_poison_login ON login EXECUTE FUNCTION heal_poison_login();
    """);

  private static async Task<NpgsqlConnection> _openAsync(string connectionString, CancellationToken cancellationToken = default) {
    var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    return conn;
  }

  private static void _clear(string pooled) {
    using var conn = new NpgsqlConnection(pooled);
    NpgsqlConnection.ClearPool(conn);
  }

  private static async Task _executeAsync(string connectionString, string sql) {
    await using var conn = await _openAsync(connectionString);
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(string connectionString, string sql) {
    await using var conn = await _openAsync(connectionString);
    await using var cmd = conn.CreateWhizbangCommand();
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

  /// <summary>
  /// The statements Npgsql sends whose text carries <c>marker</c>, one per execution, from Npgsql's own trace of each
  /// command and batch it runs: what reached the server, not what the caller asked for.
  /// </summary>
  private sealed class SentStatements : IDisposable {
    private readonly ActivityListener _listener;

    public SentStatements(string marker) {
      _listener = new ActivityListener {
        ShouldListenTo = source => source.Name == "Npgsql",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        ActivityStopped = activity => {
          var text = activity.GetTagItem("db.query.text") as string ?? activity.GetTagItem("db.statement") as string;
          if (text?.Contains(marker, StringComparison.Ordinal) == true) {
            Texts.Enqueue(text!);
          }
        },
      };
      ActivitySource.AddActivityListener(_listener);
    }

    public ConcurrentQueue<string> Texts { get; } = new();

    public void Dispose() => _listener.Dispose();
  }

  private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger {
    public ConcurrentQueue<string> Warnings { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) {
        Warnings.Enqueue(formatter(state, exception));
      }
    }
  }
}
