// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;
using Whizbang.Tests.PostgresDiagnostics;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3403: a test on a database says, in its output, what the database's sessions were waiting on while it ran, so a
/// test that reaches its limit shows the lock, the session holding it, or the step it was on.
/// </summary>
/// <code-under-test>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresWaitReport.cs</code-under-test>
public class PostgresWaitReportTests {
  /// <summary>Catches only a report that never writes: every wait below is on the line or the state it waits for.</summary>
  private const int HANG_GUARD_MILLISECONDS = 60_000;

  private static readonly TimeSpan _every = TimeSpan.FromSeconds(10);

  private PerTestDatabase _database;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _database = await PerTestDatabaseFactory.CreateAsync("wait_report");
  }

  [After(Test)]
  public async Task TeardownAsync() {
    NpgsqlConnection.ClearAllPools();
    await PerTestDatabaseFactory.DropAsync(_database.Name);
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken ct) {
    var connection = new NpgsqlConnection(_database.ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection connection, string sql, CancellationToken ct) {
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync(ct);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task ASample_NamesTheSessionWaitingOnALock_AndTheSessionHoldingItAsync(CancellationToken ct) {
    await using var holder = await _openAsync(ct);
    await _execAsync(holder, "CREATE TABLE wait_probe (id int)", ct);
    await using var transaction = await holder.BeginTransactionAsync(ct);
    await _execAsync(holder, "LOCK TABLE wait_probe IN ACCESS EXCLUSIVE MODE", ct);
    await using var waiter = await _openAsync(ct);
    var blocked = _execAsync(waiter, "SELECT count(*) FROM wait_probe", ct);
    await using var observer = await _openAsync(ct);
    // The waiter's own state is the signal: the read is queued behind the holder's lock once the server says so.
    while (!await _isBlockedByAsync(observer, waiter.ProcessID, holder.ProcessID, ct)) {
      ct.ThrowIfCancellationRequested();
    }
    await using var report = PostgresWaitReport.Start(_database.ConnectionString, _ => { }, new FakeTimeProvider(), _every, ct);

    var sample = await report.SampleAsync(ct);

    await transaction.RollbackAsync(ct);
    await blocked;
    var line = sample.Single(l => l.StartsWith($"pid {waiter.ProcessID} ", StringComparison.Ordinal));
    await Assert.That(line).Contains("waiting on Lock:relation").And.Contains($"blocked by {holder.ProcessID}")
      .And.Contains("SELECT count(*) FROM wait_probe");
    await Assert.That(sample).Contains(l => l.StartsWith($"pid {holder.ProcessID} ", StringComparison.Ordinal)
      && l.Contains("idle in transaction", StringComparison.Ordinal))
      .Because("the session holding the lock is named with what it is doing: here, nothing, inside its transaction");
    await Assert.That(sample).DoesNotContain(l => l.StartsWith($"pid {observer.ProcessID} ", StringComparison.Ordinal))
      .Because("an idle session is waiting on nothing");
  }

  private static async Task<bool> _isBlockedByAsync(NpgsqlConnection observer, int waiter, int holder, CancellationToken ct) {
    await using var command = new NpgsqlCommand("SELECT @holder = ANY (pg_blocking_pids(@waiter))", observer);
    command.Parameters.AddWithValue(nameof(holder), holder);
    command.Parameters.AddWithValue(nameof(waiter), waiter);
    return (bool)(await command.ExecuteScalarAsync(ct))!;
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task EveryInterval_TheReportWritesTheStepTheTestIsOn_AndWhatItsSessionsAreDoingAsync(CancellationToken ct) {
    var clock = new FakeTimeProvider();
    var lines = new List<string>();
    var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var report = PostgresWaitReport.Start(_database.ConnectionString, line => {
      lock (lines) {
        lines.Add(line);
      }
      if (line.Contains("during step 'restoring'", StringComparison.Ordinal)) {
        sampled.TrySetResult();
      }
    }, clock, _every, ct);

    report.Step("restoring");
    clock.Advance(_every);
    await sampled.Task.WaitAsync(ct);

    await Assert.That(lines[0]).IsEqualTo("+0.0s step: restoring")
      .Because("a step is written when the test reaches it, so the output says how far a test that stalls got");
    await Assert.That(lines[1]).IsEqualTo("+10.0s during step 'restoring': 0 active session(s)");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AReportThatCannotReadTheDatabase_SaysWhyAndStops_WithoutFailingTheTestAsync(CancellationToken ct) {
    var clock = new FakeTimeProvider();
    var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var missing = new NpgsqlConnectionStringBuilder(_database.ConnectionString) { Database = _database.Name + "_dropped" };
    var report = PostgresWaitReport.Start(missing.ConnectionString, line => {
      if (line.StartsWith("wait report stopped", StringComparison.Ordinal)) {
        stopped.TrySetResult(line);
      }
    }, clock, _every, ct);

    clock.Advance(_every);
    var line = await stopped.Task.WaitAsync(ct);
    await report.DisposeAsync();

    await Assert.That(line).Contains("does not exist");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AReportWhoseTestIsCanceled_Stops_AndReadsNothingMoreAsync(CancellationToken ct) {
    var clock = new FakeTimeProvider();
    var lines = new List<string>();
    using var test = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var report = PostgresWaitReport.Start(_database.ConnectionString, lines.Add, clock, _every, test.Token);

    await test.CancelAsync();
    clock.Advance(_every);
    await report.DisposeAsync();

    await Assert.That(lines).IsEmpty();
  }
}
