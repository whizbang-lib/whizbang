// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.StartupParity;

/// <summary>The limit on one startup scenario: a hang guard, never the judge of an outcome.</summary>
/// <remarks>
/// A scenario runs several full schema starts, each on a database of its own; alone they take 30 to 45 seconds. In a
/// full net10 run, on a build server short of memory, two of them passed five minutes, the old limit, and failed with
/// no message. The limit stays well past the startup's own longest wait (a heavy-start permit, five minutes by default),
/// so a start that waits is decided by the startup's fallback, as it is in production, and the limit fires only on a
/// start that never returns. What a slow start waited on is in the test's output (<see cref="TestOutputLog"/>).
/// </remarks>
internal static class StartupParityHangGuard {
  public const int MILLISECONDS = 900_000;
}

/// <summary>
/// Writes an instance's log to the output of the test that composed it, so a scenario that stalls says where: the
/// permit it waited for, the ledger it could not reach, the lock it found held.
/// </summary>
internal sealed class TestOutputLog(TestContext? test) : ILoggerProvider {
  public ILogger CreateLogger(string categoryName) => new Writer(test, categoryName);

  public void Dispose() { }

  private sealed class Writer(TestContext? test, string category) : ILogger {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => test is not null && logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (!IsEnabled(logLevel)) {
        return;
      }
      var line = $"{DateTimeOffset.UtcNow:HH:mm:ss.fff} {logLevel} {category}: {formatter(state, exception)}"; // review-checks:allow a stamp on diagnostic output, so a stall shows how long it waited; nothing waits on it
      test!.Output.StandardOutput.WriteLine(exception is null ? line : $"{line}{Environment.NewLine}{exception}");
    }
  }
}
