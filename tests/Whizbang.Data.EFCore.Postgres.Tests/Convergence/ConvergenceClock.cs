// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The clock a convergence run drives (#3010): every mechanism of the consumer reads it, and only the runner moves it, one
/// cycle length at a time, so a back-off, a daily re-ask or a re-check interval falls due exactly when the cycle it belongs
/// to runs. Nothing waits on real time.
/// </summary>
internal sealed class ConvergenceClock(DateTimeOffset start) : TimeProvider {
  private DateTimeOffset _now = start;

  /// <inheritdoc />
  public override DateTimeOffset GetUtcNow() => _now;

  /// <summary>Moves the clock forward.</summary>
  public void Advance(TimeSpan by) => _now += by;
}

/// <summary>One line an engine component logged during a convergence run, with the cycle it was logged in.</summary>
internal sealed record ConvergenceLogEntry(int Cycle, string Category, LogLevel Level, int EventId, string Message);

/// <summary>
/// Captures what the engine logs during a convergence run (#3010): the engine's own account of what it decided (a seal
/// narrowed, a repair refused, an ask capped) is part of the report, so the next blocker is named in the engine's words as
/// well as the census's. Information and above only.
/// </summary>
internal sealed class ConvergenceLogs : ILoggerFactory, ILoggerProvider {
  private readonly List<ConvergenceLogEntry> _entries = [];
  private readonly Lock _gate = new();

  /// <summary>The cycle the next lines belong to; the runner sets it.</summary>
  public int Cycle { get; set; }

  /// <summary>
  /// #3045: called with each captured line and the values its message template named, as the line is logged, so a line can
  /// be judged against the stores as they are at that moment (a gap warning against what the consumer holds then).
  /// </summary>
  public Action<ConvergenceLogEntry, IReadOnlyList<KeyValuePair<string, object?>>>? OnLogged { get; set; }

  /// <summary>Every captured line, in order.</summary>
  public IReadOnlyList<ConvergenceLogEntry> Entries {
    get {
      lock (_gate) {
        return [.. _entries];
      }
    }
  }

  /// <inheritdoc />
  public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

  /// <inheritdoc />
  public void AddProvider(ILoggerProvider provider) {
    // The capture is the only provider a run has.
  }

  /// <inheritdoc />
  public void Dispose() {
    // Nothing to release: the lines stay readable after the run.
  }

  private void _add(ConvergenceLogEntry entry) {
    lock (_gate) {
      _entries.Add(entry);
    }
  }

  private sealed class Sink(ConvergenceLogs owner, string category) : ILogger {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (!IsEnabled(logLevel)) {
        return;
      }
      var message = formatter(state, exception);
      if (exception is not null) {
        message += " | " + exception.GetType().Name + ": " + exception.Message;
      }
      var entry = new ConvergenceLogEntry(owner.Cycle, category, logLevel, eventId.Id, message);
      owner._add(entry);
      owner.OnLogged?.Invoke(entry, state as IReadOnlyList<KeyValuePair<string, object?>> ?? []);
    }
  }
}
