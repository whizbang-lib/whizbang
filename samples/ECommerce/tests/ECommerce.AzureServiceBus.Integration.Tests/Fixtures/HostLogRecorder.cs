// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// Keeps the fixture hosts' most recent log lines in memory, for the failure diagnostics a failed test writes (#3113),
/// and every Service Bus entity a host was told does not exist, for the emulator configuration guard (#3118).
/// </summary>
/// <remarks>
/// The TRX keeps only the last megabyte of a test's output, and a broker error storm can fill it on its own, so the
/// lines that explain a failure are kept here, bounded, and written to a file only when a test fails.
/// </remarks>
public sealed class HostLogRecorder {
  private readonly ConcurrentQueue<string> _lines = new();
  private readonly ConcurrentDictionary<string, byte> _missingEntities = new(StringComparer.Ordinal);
  private readonly int _capacity;

  /// <summary>Creates a recorder that keeps the last <paramref name="capacity"/> lines.</summary>
  public HostLogRecorder(int capacity) {
    ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
    _capacity = capacity;
  }

  /// <summary>The kept lines, oldest first.</summary>
  public IReadOnlyList<string> Lines => [.. _lines];

  /// <summary>Every entity a host's broker reported missing, as the broker named it.</summary>
  public IReadOnlyCollection<string> MissingEntities => [.. _missingEntities.Keys.Order(StringComparer.Ordinal)];

  /// <summary>A logger provider that records into this recorder, its lines tagged with <paramref name="host"/>.</summary>
  public ILoggerProvider ProviderFor(string host) => new Provider(this, host);

  private void _record(string host, string category, LogLevel level, string message, Exception? exception) {
    if (exception is ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityNotFound } missing) {
      _missingEntities.TryAdd(_entityOf(missing.Message), 0);
    }
    var line = string.Create(CultureInfo.InvariantCulture,
      $"{DateTimeOffset.UtcNow:HH:mm:ss.fff} {host} {level} {category}: {message}{(exception is null ? "" : $" | {exception.GetType().Name}: {exception.Message}")}");
    _lines.Enqueue(line);
    while (_lines.Count > _capacity && _lines.TryDequeue(out _)) {
    }
  }

  // "The messaging entity 'sb://namespace/topic/subscriptions/name' could not be found." names the entity in quotes.
  private static string _entityOf(string message) {
    var start = message.IndexOf('\'', StringComparison.Ordinal);
    var end = start < 0 ? -1 : message.IndexOf('\'', start + 1);
    return end > start ? message[(start + 1)..end] : message;
  }

  private sealed class Provider(HostLogRecorder recorder, string host) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new Logger(recorder, host, categoryName);

    public void Dispose() {
    }
  }

  private sealed class Logger(HostLogRecorder recorder, string host, string category) : ILogger {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      recorder._record(host, category, logLevel, formatter(state, exception), exception);
  }
}
