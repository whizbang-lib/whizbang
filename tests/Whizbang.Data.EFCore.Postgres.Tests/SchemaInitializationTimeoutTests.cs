// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Issue #3199: every schema initialization command emitted by the EF Core source generator uses the schema
/// budget (<c>_schemaCommandTimeoutSeconds</c>: ten minutes by default, or the initialization timeout), never
/// hard-coded 30-second timeouts.
/// </summary>
/// <docs>operations/configuration/configuration-reference#command-timeouts</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/Templates/DbContextSchemaExtensionTemplate.cs</code-under-test>
[Category("Shard5")]
public class SchemaInitializationTimeoutTests : EFCoreTestBase {
  private sealed class CapturingLogger(Action<string>? onMessage = null) : ILogger {
    private readonly List<(LogLevel Level, EventId EventId, string Message)> _entries = [];

    public IReadOnlyList<(LogLevel Level, EventId EventId, string Message)> Entries {
      get { lock (_entries) { return [.. _entries]; } }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      var message = formatter(state, exception);
      lock (_entries) { _entries.Add((logLevel, eventId, message)); }
      onMessage?.Invoke(message);
    }
  }

  [Test]
  public async Task EnsureWhizbangDatabaseInitializedAsync_StatementOutlastingThirtySeconds_SucceedsUnderDefaultSchemaBudgetAsync() {
    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync();

    // Hold an ACCESS EXCLUSIVE lock on wh_schema_migrations until _bulkGetHashesAsync is observed waiting on it,
    // then keep holding it for 31s so _bulkGetHashesAsync itself must wait past the old 30s timeout.
    await using var blocker = new NpgsqlConnection(ConnectionString);
    await blocker.OpenAsync();
    await using var tx = await blocker.BeginTransactionAsync();
    await using (var lockCmd = new NpgsqlCommand("LOCK TABLE wh_schema_migrations IN ACCESS EXCLUSIVE MODE", blocker, tx)) {
      await lockCmd.ExecuteNonQueryAsync();
    }

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var releaseTask = Task.Run(async () => {
      await using var observer = new NpgsqlConnection(ConnectionString);
      await observer.OpenAsync(cts.Token);
      while (!cts.Token.IsCancellationRequested) {
        await using var probe = new NpgsqlCommand(
          "SELECT EXISTS(SELECT 1 FROM pg_locks WHERE relation = 'wh_schema_migrations'::regclass AND NOT granted)",
          observer);
        var blocked = (bool)(await probe.ExecuteScalarAsync(cts.Token) ?? false);
        if (blocked) {
          break;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(100), cts.Token); // review-checks:allow: polls pg_locks while real Postgres backend waits on table lock
      }
      await Task.Delay(TimeSpan.FromSeconds(31), cts.Token); // review-checks:allow: holds real PostgreSQL ACCESS EXCLUSIVE lock past 30s default command timeout
      await tx.CommitAsync(cts.Token);
    }, cts.Token);

    var logger = new CapturingLogger();
    await using var verifyContext = CreateDbContext();
    await verifyContext.EnsureWhizbangDatabaseInitializedAsync(logger: logger, cancellationToken: cts.Token);
    await releaseTask;

    var entries = logger.Entries;
    await Assert.That(entries.Any(e => e.Message.Contains("Schema up to date", StringComparison.OrdinalIgnoreCase))).IsTrue()
      .Because("the fast-path hash query must wait 31s under the 600s schema budget instead of timing out at 30s");
    await Assert.That(entries.Any(e => e.Message.Contains("Schema changes detected", StringComparison.OrdinalIgnoreCase))).IsFalse()
      .Because("the fast-path hash query must not fail at 30s and fall through to the slow path");
  }

  [Test]
  public async Task EnsureWhizbangDatabaseInitializedAsync_RespectsConfiguredShortCommandTimeoutBudgetAsync() {
    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync();

    // Hold the lock until the 1s command timeout fires inside _ensureTrackingTablesAsync so it cannot outlast the lock.
    await using var blocker = new NpgsqlConnection(ConnectionString);
    await blocker.OpenAsync();
    await using var tx = await blocker.BeginTransactionAsync();
    await using (var lockCmd = new NpgsqlCommand("LOCK TABLE wh_schema_migrations IN ACCESS EXCLUSIVE MODE", blocker, tx)) {
      await lockCmd.ExecuteNonQueryAsync();
    }

    var stopwatch = Stopwatch.StartNew(); // review-checks:allow: measures real PostgreSQL Npgsql statement timeout duration
    TimeSpan? lockLoggedAt = null;
    TimeSpan? timeoutLoggedAt = null;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var logger = new CapturingLogger(message => {
      if (message.Contains("Acquiring advisory lock", StringComparison.OrdinalIgnoreCase)) {
        lockLoggedAt ??= stopwatch.Elapsed; // review-checks:allow: records wall-clock timestamp when real Postgres lock acquisition logs
      } else if (message.Contains("Migration tracking tables could not be initialized", StringComparison.OrdinalIgnoreCase)
          || message.Contains("retrying", StringComparison.OrdinalIgnoreCase)) {
        timeoutLoggedAt ??= stopwatch.Elapsed; // review-checks:allow: records wall-clock timestamp when real Postgres timeout logs
        cts.Cancel();
      }
    });

    await using var shortContext = CreateDbContext();
    try {
      await shortContext.EnsureWhizbangDatabaseInitializedAsync(
        logger: logger,
        cancellationToken: cts.Token,
        commandTimeoutSeconds: 1);
    } catch (OperationCanceledException) {
      // Expected once cts cancels right after the 1s command timeout fires and logs.
    } finally {
      await tx.CommitAsync();
    }

    await Assert.That(timeoutLoggedAt.HasValue).IsTrue()
      .Because($"with commandTimeoutSeconds: 1, blocked schema initialization must time out; logged: {string.Join(" | ", logger.Entries.Select(e => e.Message))}");
    await Assert.That(lockLoggedAt.HasValue).IsTrue();
    var blockedDuration = timeoutLoggedAt!.Value - lockLoggedAt!.Value;
    await Assert.That(blockedDuration).IsLessThan(TimeSpan.FromSeconds(10))
      .Because($"with commandTimeoutSeconds: 1, blocked schema DDL must time out around 1s after acquiring the advisory lock rather than waiting 30s (observed {blockedDuration.TotalSeconds:F2}s)");
  }
}
