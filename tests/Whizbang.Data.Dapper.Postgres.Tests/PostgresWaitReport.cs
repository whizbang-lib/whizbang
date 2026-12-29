// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Core;

namespace Whizbang.Tests.PostgresDiagnostics;

/// <summary>
/// Writes, while a test runs, what the sessions on its database are doing, to the test's output (#3403). A test that
/// reaches its limit then says which step it was on and what each session was waiting for: a lock and the session
/// holding it, the disk, the client.
/// </summary>
/// <remarks>
/// <para>
/// A diagnostic only: nothing waits on it and nothing it reads decides an outcome. Every
/// <see cref="DEFAULT_EVERY"/> (configurable) it reads <c>pg_stat_activity</c> for the database's other client sessions
/// that are not idle, over a connection of its own. It stops when the test's token is canceled or it is disposed, and
/// when it cannot read the database it writes why and stops, so a database dropped under it ends the report, not the test.
/// </para>
/// <para>
/// Dispose it before the database is dropped, in the test or a hook that runs before the base class's teardown.
/// </para>
/// </remarks>
internal sealed class PostgresWaitReport : IAsyncDisposable {
  /// <summary>How often the sessions are read, unless the test says otherwise.</summary>
  internal static readonly TimeSpan DEFAULT_EVERY = TimeSpan.FromSeconds(10);

  private readonly string _connectionString;
  private readonly Action<string> _write;
  private readonly TimeProvider _clock;
  private readonly long _started;
  private readonly CancellationTokenSource _stop;
  private readonly Task _loop;
  private volatile string _step = "start";

  private PostgresWaitReport(string connectionString, Action<string> write, TimeProvider clock, TimeSpan every,
      CancellationToken testToken) {
    _connectionString = connectionString;
    _write = write;
    _clock = clock;
    _started = clock.GetTimestamp();
    _stop = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    _loop = _runAsync(every, _stop.Token);
  }

  /// <summary>Starts a report on <paramref name="connectionString"/>'s database, written to <paramref name="test"/>'s output.</summary>
  public static PostgresWaitReport Start(string connectionString, TestContext? test, CancellationToken testToken = default) =>
    Start(connectionString, line => test?.Output.StandardOutput.WriteLine(line), TimeProvider.System, DEFAULT_EVERY, testToken); // review-checks:allow diagnostic sampling only: the report never decides an outcome, and tests drive it on a FakeTimeProvider

  /// <summary>Starts a report written to <paramref name="write"/>, read every <paramref name="every"/> on <paramref name="clock"/>.</summary>
  internal static PostgresWaitReport Start(string connectionString, Action<string> write, TimeProvider clock, TimeSpan every,
      CancellationToken testToken = default) =>
    new(connectionString, write, clock, every, testToken);

  /// <summary>Marks the step the test is on: written at once, and named by every later read.</summary>
  public void Step(string name) {
    _step = name;
    _write($"{_elapsed()} step: {name}");
  }

  /// <summary>Reads the database's other client sessions that are not idle, one line each.</summary>
  internal async Task<List<string>> SampleAsync(CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("""
      SELECT pid, state, coalesce(wait_event_type || ':' || wait_event, 'nothing'),
             extract(epoch FROM clock_timestamp() - coalesce(state_change, backend_start))::numeric(10, 1)::text,
             array_to_string(pg_blocking_pids(pid), ', '), left(regexp_replace(query, '\s+', ' ', 'g'), 200)
      FROM pg_stat_activity
      WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend' AND state <> 'idle'
      ORDER BY pid
      """, connection);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var lines = new List<string>();
    while (await reader.ReadAsync(cancellationToken)) {
      var blockers = reader.GetString(4);
      lines.Add(string.Create(CultureInfo.InvariantCulture,
        $"pid {reader.GetInt32(0)} {reader.GetString(1)} for {reader.GetString(3)}s, waiting on {reader.GetString(2)}"
        + $"{(blockers.Length > 0 ? $", blocked by {blockers}" : "")}: {reader.GetString(5)}"));
    }
    return lines;
  }

  private async Task _runAsync(TimeSpan every, CancellationToken stop) {
    using var timer = new PeriodicTimer(every, _clock);
    try {
      while (await timer.WaitForNextTickAsync(stop)) {
        var lines = await SampleAsync(stop);
        _write($"{_elapsed()} during step '{_step}': {lines.Count} active session(s)");
        lines.ForEach(_write);
      }
    } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
      // The test ended or was canceled: the report ends with it.
    } catch (NpgsqlException ex) {
      // A diagnostic must never fail the test it watches; it says why it stopped instead.
      _write($"wait report stopped: {ex.Message}");
    }
  }

  private string _elapsed() =>
    string.Create(CultureInfo.InvariantCulture, $"+{_clock.GetElapsedTime(_started).TotalSeconds:0.0}s");

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    await _stop.CancelAsync();
    await _loop;
    _stop.Dispose();
  }
}
