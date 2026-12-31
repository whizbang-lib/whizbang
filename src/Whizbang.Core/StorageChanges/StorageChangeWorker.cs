// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Receives from every storage change source that pushes its changes (<see cref="StorageChangeCapabilities.Push"/>, such as a
/// queue) and that a watch names, and dispatches them as events (#3241). Every instance receives, each its share, with no
/// lock: the source gives a delivery to one receiver at a time. A source that is polled is read by its schedule
/// (<see cref="StorageChangePoller"/>), and one its provider calls (<see cref="IStorageChangeWebhookSource"/>) is not read. With
/// nothing to receive from, it ends at once.
/// </summary>
/// <remarks>
/// A receive that fails (the provider cannot be reached, a publish fails) is logged and raised on <see cref="ReceiveFailed"/>,
/// and tried again after <see cref="StorageChangeOptions.ReceiveRetryDelay"/>. Nothing it had not dispatched is lost and nothing
/// it had is dispatched again: the save step (<see cref="StorageChangeSaveStep"/>) sees to both, whoever receives.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#a-source-that-pushes</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/StorageChangeWorkerTests.cs</tests>
public sealed partial class StorageChangeWorker : BackgroundService, RunControl.IObeysRunPermit, IDbMechanismOwner {
  private readonly IReadOnlyList<IStorageChangeSource> _sources;
  private readonly StorageChangeOptions _options;
  private readonly StorageChangeSaveServices _services;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;

  /// <summary>Creates the worker.</summary>
  /// <param name="sources">The registered sources.</param>
  /// <param name="options">The watches and the settings.</param>
  /// <param name="services">What each source's changes are saved through.</param>
  /// <param name="runPermit">The instance's run permit; <see langword="null"/> for a worker under no run control.</param>
  /// <param name="timeProvider">The clock the wait after a failure runs on; the system clock when <see langword="null"/>.</param>
  /// <param name="logger">Logs what it receives from, and each failure.</param>
  public StorageChangeWorker(
      IEnumerable<IStorageChangeSource> sources, IOptions<StorageChangeOptions> options, StorageChangeSaveServices services,
      RunControl.WhizbangRunPermit? runPermit, TimeProvider? timeProvider, ILogger<StorageChangeWorker>? logger) {
    ArgumentNullException.ThrowIfNull(sources);
    ArgumentNullException.ThrowIfNull(options);
    _sources = [.. sources];
    _options = options.Value;
    _services = services ?? throw new ArgumentNullException(nameof(services));
    RunPermit = runPermit ?? new RunControl.WhizbangRunPermit();
    _time = timeProvider ?? TimeProvider.System;
    _logger = logger ?? NullLogger<StorageChangeWorker>.Instance;
  }

  /// <summary>The run permit every receive obeys: an instance standing down, paused or stopping starts none.</summary>
  public RunControl.WhizbangRunPermit RunPermit { get; }

  /// <inheritdoc />
  public DbMechanism DbMechanism => DbMechanism.StorageChanges;

  /// <summary>Raised after every receive, with what it did: the signal a test or a monitor waits on.</summary>
  public event Action<StorageChangePass> Dispatched = static _ => { };

  /// <summary>
  /// Raised with a source's name and why after a receive that failed, once the wait before the next one has begun.
  /// </summary>
  public event Action<string, Exception> ReceiveFailed = static (_, _) => { };

  /// <inheritdoc />
  protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
    Task.WhenAll(_sources
      .Where(static source => source is not IStorageChangeWebhookSource && !StorageChangePoller.IsPolled(source))
      .Select(source => new StorageChangeReader(source, _options, _services, _time, _sources))
      .Where(static reader => reader.HasWatches)
      .Select(reader => _receiveAsync(reader, stoppingToken)));

  // One source, until the stop. The source's own read waits for a change, so there is nothing to wait for between reads.
  private async Task _receiveAsync(StorageChangeReader reader, CancellationToken stoppingToken) {
    LogReceiving(_logger, reader.Source.Name);
    using var wakes = new Async.WakeSet(_time, stoppingToken);
    while (!stoppingToken.IsCancellationRequested) {
      try {
        StorageChangePass pass;
        using (await RunPermit.EnterAsync(stoppingToken).ConfigureAwait(false)) {
          pass = await reader.ReadNextAsync(stoppingToken).ConfigureAwait(false);
        }
        Dispatched(pass);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || RunPermit.State == RunControl.RunState.Stopped) {
        // A stopped permit never opens again, so the instance receives nothing more, whenever its host stops.
        return;
      } catch (Exception ex) {
        LogReceiveFailed(_logger, ex, reader.Source.Name, _options.ReceiveRetryDelay);
        wakes.StartTimeout(_options.ReceiveRetryDelay);
        ReceiveFailed(reader.Source.Name, ex);
        // A stop ends the wait too, and the loop with it.
        _ = await wakes.WaitAsync().ConfigureAwait(false);
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Storage changes: this instance receives from source {Source}")]
  static partial void LogReceiving(ILogger logger, string source);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Storage changes: receiving from source {Source} failed; it is tried again in {Delay}")]
  static partial void LogReceiveFailed(ILogger logger, Exception exception, string source, TimeSpan delay);
}
