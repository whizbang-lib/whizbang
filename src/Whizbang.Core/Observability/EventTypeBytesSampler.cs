// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Observability;

/// <summary>
/// Samples the event store by event type for the <c>Whizbang.TableStatistics</c> meter, on one instance of the
/// fleet per window.
/// </summary>
/// <remarks>
/// <para>
/// The window is <see cref="TableStatisticsOptions.EventTypeSampleInterval"/> long and is one of the database's
/// <see cref="SampleWindows"/> (#2911): shifted past each multiple of the interval by a phase read from the database's
/// name, so the databases sharing a server sample at different times, with each run started at a random point in the head
/// of its window. Every instance of one database names the same window the same way. The provider claims the window; the
/// instance that takes it samples and reports, and every other instance clears its reading. That keeps one instance
/// reporting at a time, so a dashboard that sums across instances does not count the store twice. A start waits for its
/// database's next window.
/// </para>
/// <para>
/// A failed sample is logged and costs that window only. An interval of zero turns the sampler off.
/// </para>
/// </remarks>
/// <param name="scopeFactory">Resolves the provider for each sample.</param>
/// <param name="metrics">The meter the sample is reported on.</param>
/// <param name="options">The interval, the share sampled and the cap on event types.</param>
/// <param name="logger">Optional logger.</param>
/// <param name="timeProvider">The clock the window is read from; null is the system clock.</param>
/// <param name="random">Draws each run's jitter inside its window; null is the shared random source.</param>
/// <docs>operations/observability/metrics#event-type-bytes</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Observability/EventTypeBytesSamplerTests.cs</tests>
public sealed partial class EventTypeBytesSampler(
    IServiceScopeFactory scopeFactory,
    TableStatisticsMetrics metrics,
    IOptions<TableStatisticsOptions> options,
    ILogger<EventTypeBytesSampler>? logger,
    TimeProvider? timeProvider = null,
    Random? random = null) : BackgroundService {

  private const string CLAIM_PREFIX = "whizbang:event-type-bytes:";

  private static readonly IReadOnlyDictionary<string, EventTypeBytes> _nothing = new Dictionary<string, EventTypeBytes>();

  private readonly TableStatisticsOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
  private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private readonly Random _random = random ?? Random.Shared;

  /// <summary>Raised after each sample, with whether this instance took the window.</summary>
  public event Action<bool>? SampleCompleted;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    var interval = _options.EventTypeSampleInterval;
    if (interval <= TimeSpan.Zero) {
      LogSampleOff(_logger);
      return;
    }

    // #2911: windows shifted by this database's phase, and each run drawn into the head of its window, so the databases
    // sharing a server do not all read at once. The first reading waits for the database's next window.
    if (await _windowsAsync(interval, stoppingToken).ConfigureAwait(false) is not { } windows) {
      return;
    }
    var (window, wait) = windows.Next(_time.GetUtcNow(), _random.NextDouble());
    while (true) {
      try {
        await Task.Delay(wait, _time, stoppingToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        return;
      }
      try {
        await using var scope = scopeFactory.CreateAsyncScope();
        // Registered: the windows were read through it, and a registration does not come and go.
        var provider = scope.ServiceProvider.GetRequiredService<ITableStatisticsProvider>();

        var sample = await provider.SampleEventTypeBytesAsync(
          new EventTypeSampleRequest(
            CLAIM_PREFIX + window.ToString(CultureInfo.InvariantCulture),
            _options.EventTypeSamplePercent,
            _options.MaxEventTypes,
            _options.EventTypeSampleMaxRows),
          stoppingToken).ConfigureAwait(false);
        metrics.UpdateEventTypeBytes(sample ?? _nothing);
        SampleCompleted?.Invoke(sample is not null);
      } catch (ObjectDisposedException) {
        return;  // the host is shutting down
      } catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested) {
        LogSampleFailed(_logger, ex);
      }

      // The next window, measured from now, so a slow reading never makes an instance late for it.
      (window, wait) = windows.Next(_time.GetUtcNow(), _random.NextDouble(), after: window);
    }
  }

  /// <summary>
  /// This database's windows (#2911), their phase read from the database's name; null when no provider is registered
  /// or the host is shutting down. A name that cannot be read is logged and phases the windows as an unnamed database.
  /// </summary>
  private async Task<SampleWindows?> _windowsAsync(TimeSpan interval, CancellationToken stoppingToken) {
    string? database;
    try {
      await using var scope = scopeFactory.CreateAsyncScope();
      var provider = scope.ServiceProvider.GetService<ITableStatisticsProvider>();
      if (provider is null) {
        LogProviderNotRegistered(_logger);
        return null;
      }
      database = await provider.GetDatabaseNameAsync(stoppingToken).ConfigureAwait(false);
    } catch (ObjectDisposedException) {
      return null;  // the host is shutting down
    } catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested) {
      LogDatabaseNotNamed(_logger, ex);
      database = null;
    }
    return SampleWindows.For(interval, database ?? string.Empty, _options.SampleJitter);
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The database's name could not be read, so its sample windows are phased as an unnamed database's")]
  private static partial void LogDatabaseNotNamed(ILogger logger, Exception exception);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Event-type sample is off: Whizbang:TableStatistics:EventTypeSampleInterval is 00:00:00")]
  private static partial void LogSampleOff(ILogger logger);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Event-type sample stopped: no table statistics provider is registered")]
  private static partial void LogProviderNotRegistered(ILogger logger);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Event-type sample of the event store failed; the next window is sampled as usual")]
  private static partial void LogSampleFailed(ILogger logger, Exception exception);
}
