// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Runs the service's retention sweep (#3009) when the service starts accepting work and then every
/// <see cref="SubjectRetentionOptions.SweepInterval"/>, on the service's clock. With no retention policy it does nothing
/// and ends at once. Every instance runs the worker; the sweep's own lock lets one of them sweep at a time.
/// </summary>
/// <remarks>
/// A sweep that fails (the key store cannot be reached, for example) erased nothing it had not finished, is logged, and
/// is tried again at the next interval: every batch is its own erasure, and a key not yet erased is found again.
/// </remarks>
/// <param name="sweeper">The service's retention sweeper.</param>
/// <param name="options">The sweep interval and the policies.</param>
/// <param name="timeProvider">The clock the interval runs on; the system clock when <see langword="null"/>.</param>
/// <param name="logger">Logs each failed sweep.</param>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/DataProtection/SubjectRetentionWorkerTests.cs</tests>
public sealed partial class SubjectRetentionWorker(
    ISubjectRetentionSweeper sweeper, IOptions<SubjectRetentionOptions> options, TimeProvider? timeProvider,
    ILogger<SubjectRetentionWorker>? logger) : BackgroundService, RunControl.IObeysRunPermit {
  private readonly SubjectRetentionOptions _options = options.Value;
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private readonly ILogger _logger = logger ?? NullLogger<SubjectRetentionWorker>.Instance;

  /// <summary>The run permit the sweep obeys: an instance standing down, paused or stopping starts no sweep.</summary>
  public RunControl.WhizbangRunPermit RunPermit { get; } = new();

  /// <summary>Raised after every sweep that completed, with what it erased: the signal a test or a monitor waits on.</summary>
  public event Action<SubjectRetentionSweepResult>? Swept;

  /// <summary>Raised after every sweep that failed, with why; the next interval tries again.</summary>
  public event Action<Exception>? SweepFailed;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (_options.Policies.Count == 0) {
      return;
    }
    using var wakes = new Async.WakeSet(_time, stoppingToken);
    while (true) {
      // The interval runs from the sweep's start.
      wakes.StartTimeout(_options.SweepInterval);
      try {
        SubjectRetentionSweepResult result;
        using (await RunPermit.EnterAsync(stoppingToken).ConfigureAwait(false)) {
          result = await sweeper.SweepAsync(dryRun: false, stoppingToken).ConfigureAwait(false);
        }
        Swept?.Invoke(result);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        return;
      } catch (Exception ex) {
        LogSweepFailed(_logger, ex, _options.SweepInterval.TotalSeconds);
        SweepFailed?.Invoke(ex);
      }
      if ((await wakes.WaitAsync().ConfigureAwait(false)).IsStopped) {
        return;
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Retention sweep failed; what it had not erased is found again at the next sweep, in {Seconds}s")]
  static partial void LogSweepFailed(ILogger logger, Exception exception, double seconds);
}
