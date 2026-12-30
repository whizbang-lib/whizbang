// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Data;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Issue #3199: every schema initialization command in <see cref="PostgresSchemaInitializer"/> uses the schema
/// budget (<see cref="SchemaCommandTimeout"/>: ten minutes by default, or the initialization connection string's
/// <c>Command Timeout</c>), never hard-coded 30-second or 10-second timeouts.
/// </summary>
/// <remarks>
/// #3220: no statement here sleeps. A slow statement is a migration (or a perspective's DDL) that waits on an advisory
/// lock the test holds, so it can end only when the test releases the lock or when its command times out. With a budget
/// of one second and the lock never released, the only way it ends is the budget's timeout, which is asserted by its
/// type (Npgsql's <see cref="TimeoutException"/>); the wait for it is bounded by a hang guard well under the 30-second
/// default a hard-coded timeout would have used. With the default budget the test waits for the server's own report
/// that the migration waits on the lock, then releases it, and the migration completes.
/// </remarks>
/// <docs>operations/configuration/configuration-reference#command-timeouts</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/PostgresSchemaInitializer.cs</code-under-test>
[Category("Integration")]
public class PostgresSchemaInitializerTimeoutTests : PostgresTestBase {
  // The advisory lock a slow statement waits on; advisory locks are per database, and each test has its own.
  private const long HOLD = 3_199_001;

  private sealed class CustomMigrationProvider(string version, MigrationScript[] migrations) : IMigrationProvider {
    public string Version => version;
    public string? ReleaseNotes => null;
    public IReadOnlyList<MigrationScript> GetMigrations() => migrations;
  }

  private static MigrationScript _bootstrapMigration() =>
    new PostgresMigrationProvider().GetMigrations()
      .First(m => m.Name.StartsWith("000", StringComparison.Ordinal));

  /// <summary>SQL that waits on <see cref="HOLD"/> while the test holds it, then creates <paramref name="table"/>.</summary>
  private static string _waitingThenCreates(string table, string key = "INT") =>
    $"SELECT pg_advisory_xact_lock({HOLD}); CREATE TABLE IF NOT EXISTS {table} (id {key} PRIMARY KEY);";

  /// <summary>Holds <see cref="HOLD"/> on a session of the test's own until the returned connection is disposed.</summary>
  /// <remarks>Unpooled: a pooled connection's dispose keeps its session, and a session-level advisory lock with it.</remarks>
  private async Task<NpgsqlConnection> _holdAsync() {
    var holder = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString);
    await holder.OpenAsync();
    await holder.ExecuteAsync($"SELECT pg_advisory_lock({HOLD})");
    return holder;
  }

  private async Task<bool> _tableExistsAsync(string table) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return await conn.ExecuteScalarAsync<bool>(
      $"SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}')");
  }

  /// <summary>
  /// The failure of <paramref name="running"/>, which waits on a lock nobody releases, so only its command's timeout can
  /// end it. The guard is a hang guard only: twenty seconds is far past a one-second budget and short of the 30-second
  /// default a hard-coded timeout would have used, so a budget that never reached the command fails here, by name.
  /// </summary>
  private static async Task<Exception?> _failureOfAsync(Task running) {
    try {
      await running.WaitAsync(TimeSpan.FromSeconds(20)); // review-checks:allow: a hang guard only; nothing asserts elapsed time
      return null;
    } catch (TimeoutException) when (!running.IsCompleted) {
      throw new InvalidOperationException("The statement waited past the one-second budget: the budget never reached its command.");
    } catch (Exception ex) when (running.IsCompleted) {
      return ex;
    }
  }

  /// <summary>Whether <paramref name="failure"/> is, or was caused by, Npgsql's command timeout.</summary>
  private static bool _isCommandTimeout(Exception? failure) {
    for (var ex = failure; ex is not null; ex = ex.InnerException) {
      if (ex is TimeoutException) {
        return true;
      }
    }
    return false;
  }

  /// <summary>Waits for the server's report that a session waits on <see cref="HOLD"/>, or for <paramref name="running"/> to end.</summary>
  private async Task _untilWaitingAsync(Task running) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var guard = System.Diagnostics.Stopwatch.StartNew(); // review-checks:allow: a hang guard only; nothing waits on elapsed time or asserts it
    while (guard.Elapsed < TimeSpan.FromSeconds(60)) {
      if (running.IsCompleted) {
        await running;
        throw new InvalidOperationException("The migration finished without waiting on the held lock; the scenario's premise is broken.");
      }
      if (await conn.ExecuteScalarAsync<long>(
            $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objid = {HOLD}") > 0) {
        return;
      }
    }
    throw new TimeoutException("No session waited on the held lock within a minute.");
  }

  [Test]
  public async Task InitializeSchemaAsync_WithNoCommandTimeoutSet_AMigrationWaitsOnItsLockUntilFreed_UnderTheTenMinuteBudgetAsync() {
    var waiting = new MigrationScript("990_slow_migration", _waitingThenCreates("wh_timeout_probe"));
    var provider = new CustomMigrationProvider("9.9.99-timeout", [_bootstrapMigration(), waiting]);
    await Assert.That(SchemaCommandTimeout.Resolve(ConnectionString)).IsEqualTo(SchemaCommandTimeout.DEFAULT_SECONDS)
      .Because("precondition: the test's connection string sets no Command Timeout, so the budget is the ten-minute default");
    var holder = await _holdAsync();

    var initializer = new PostgresSchemaInitializer(ConnectionString, perspectiveSchemaSql: null, migrationProvider: provider);
    var running = initializer.InitializeSchemaAsync();
    await _untilWaitingAsync(running);
    await holder.DisposeAsync();
    await running;

    await Assert.That(await _tableExistsAsync("wh_timeout_probe")).IsTrue()
      .Because("a migration waiting under the default budget completes once what it waits on is freed");
  }

  [Test]
  public async Task InitializeSchemaAsync_MigrationOutlastingTheConfiguredBudget_TimesOut_AndCompletesUnderAnAmpleOneAsync() {
    var waiting = new MigrationScript("991_budget_probe", _waitingThenCreates("wh_budget_probe"));
    var provider = new CustomMigrationProvider("9.9.99-budget", [_bootstrapMigration(), waiting]);
    var shortConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 1 }.ConnectionString;

    await using (await _holdAsync()) {
      var failure = await _failureOfAsync(
        new PostgresSchemaInitializer(shortConn, perspectiveSchemaSql: null, migrationProvider: provider).InitializeSchemaAsync());

      await Assert.That(_isCommandTimeout(failure)).IsTrue()
        .Because($"with Command Timeout=1 the migration's command times out on the schema budget (was: {failure?.GetType().Name}: {failure?.Message})");
    }

    var ampleConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 0 }.ConnectionString;
    await new PostgresSchemaInitializer(ampleConn, perspectiveSchemaSql: null, migrationProvider: provider).InitializeSchemaAsync();

    await Assert.That(await _tableExistsAsync("wh_budget_probe")).IsTrue();
  }

  [Test]
  public async Task InitializeSchemaAsync_PerspectiveDdl_TimesOutOnTheConfiguredBudgetAsync() {
    var entries = new[] {
      new KeyValuePair<string, string>("SlowPerspective", _waitingThenCreates("wh_per_slow_probe", key: "UUID")),
    };
    var provider = new CustomMigrationProvider("9.9.99-persp", [_bootstrapMigration()]);
    var shortConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 1 }.ConnectionString;

    await using (await _holdAsync()) {
      var failure = await _failureOfAsync(new PostgresSchemaInitializer(shortConn, entries, provider).InitializeSchemaAsync());

      await Assert.That(_isCommandTimeout(failure)).IsTrue()
        .Because($"perspective DDL honors the configured schema budget (was: {failure?.GetType().Name}: {failure?.Message})");
    }

    var ampleConn = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 0 }.ConnectionString;
    await new PostgresSchemaInitializer(ampleConn, entries, provider).InitializeSchemaAsync();

    await Assert.That(await _tableExistsAsync("wh_per_slow_probe")).IsTrue();
  }

  [Test]
  public async Task InitializeSchemaAsync_ExplicitCommandTimeoutOverride_SupersedesConnectionStringBudgetAsync() {
    var waiting = new MigrationScript("992_override_probe", _waitingThenCreates("wh_override_probe"));
    var provider = new CustomMigrationProvider("9.9.99-override", [_bootstrapMigration(), waiting]);

    await using (await _holdAsync()) {
      var initializer = new PostgresSchemaInitializer(ConnectionString, perspectiveSchemaSql: null, migrationProvider: provider) {
        CommandTimeoutSeconds = 1,
      };
      var failure = await _failureOfAsync(initializer.InitializeSchemaAsync());

      await Assert.That(_isCommandTimeout(failure)).IsTrue()
        .Because($"an explicit CommandTimeoutSeconds overrides the ten-minute default (was: {failure?.GetType().Name}: {failure?.Message})");
    }
  }
}
