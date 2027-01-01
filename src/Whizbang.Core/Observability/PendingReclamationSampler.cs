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
/// Reads how much storage cleanup has left to do into the <c>Whizbang.Maintenance</c> meter, on one instance of the fleet
/// per window (#2289).
/// </summary>
/// <remarks>
/// <para>
/// The maintenance meter reports what each cleanup task removed; this reports what each would remove now and has not, so
/// a dashboard can tell "nothing left to clean" from "cleanup is falling behind", for example while the sweep is not
/// admitted. It runs on its own window, <see cref="TableStatisticsOptions.PendingReclamationSampleInterval"/>, never
/// inside the maintenance cycle, and each task's count reads at most
/// <see cref="TableStatisticsOptions.PendingReclamationCountCap"/> rows through the task's index, so a reading costs the
/// same however large the backlog is.
/// </para>
/// <para>
/// The windows are <see cref="SampleWindows"/> (#2911), as the event-type sample's are: shifted past each multiple of the
/// interval by a phase read from the database's name, so the databases sharing a server read at different times, and each
/// run starts at a random point in the head of its window (<see cref="TableStatisticsOptions.SampleJitter"/>). Every
/// instance of one database names a window the same way, one takes it and reports, and the others clear their reading, so
/// the readings are not counted twice when summed across instances. A start waits for its database's next window. A
/// failed reading is logged and costs that window only. An interval of zero turns the sampler off.
/// </para>
/// </remarks>
/// <param name="scopeFactory">Resolves the provider for each reading.</param>
/// <param name="metrics">The meter the reading is reported on.</param>
/// <param name="options">The interval and the cap.</param>
/// <param name="logger">Optional logger.</param>
/// <param name="timeProvider">The clock the window is read from; null is the system clock.</param>
/// <param name="random">Draws each run's jitter inside its window; null is the shared random source.</param>
/// <docs>operations/observability/metrics#pending-reclamation</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Observability/PendingReclamationSamplerTests.cs</tests>
public sealed partial class PendingReclamationSampler(
    IServiceScopeFactory scopeFactory,
    MaintenanceMetrics metrics,
    IOptions<TableStatisticsOptions> options,
    ILogger<PendingReclamationSampler>? logger,
    TimeProvider? timeProvider = null,
    Random? random = null) : BackgroundService {

  private const string CLAIM_PREFIX = "whizbang:pending-reclamation:";

  private readonly TableStatisticsOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
  private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private readonly Random _random = random ?? Random.Shared;

  /// <summary>Raised after each reading, with whether this instance took the window.</summary>
  /// <docs>operations/observability/metrics#pending-reclamation</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Observability/PendingReclamationSamplerTests.cs:TheInstanceThatTakesTheWindow_ReportsTheReadingAsync</tests>
  public event Action<bool>? SampleCompleted;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    var interval = _options.PendingReclamationSampleInterval;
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

        var reading = await provider.SamplePendingReclamationAsync(
          new PendingReclamationRequest(
            CLAIM_PREFIX + window.ToString(CultureInfo.InvariantCulture), _options.PendingReclamationCountCap),
          stoppingToken).ConfigureAwait(false);
        metrics.UpdatePendingReclamation(reading ?? PendingReclamation.None);
        SampleCompleted?.Invoke(reading is not null);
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
    Message = "Pending-reclamation reading is off: Whizbang:TableStatistics:PendingReclamationSampleInterval is 00:00:00")]
  private static partial void LogSampleOff(ILogger logger);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Pending-reclamation reading stopped: no table statistics provider is registered")]
  private static partial void LogProviderNotRegistered(ILogger logger);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Reading how much storage cleanup has left to do failed; the next window is read as usual")]
  private static partial void LogSampleFailed(ILogger logger, Exception exception);
}
