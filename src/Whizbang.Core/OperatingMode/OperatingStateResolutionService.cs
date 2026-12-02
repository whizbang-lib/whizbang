// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.RunControl;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// Resolves the operating state at startup (#2712), once the schema is in place and before Whizbang's workers take
/// work: it reads the persisted runtime state and runs the environment fence, and retries until both succeed. Until
/// then the messaging capabilities and schedules are held. A fence that refuses the start
/// (<see cref="RestoreResponse.RefuseStart"/>) takes the one exit path as a startup failure.
/// </summary>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/OperatingStateResolutionServiceTests.cs</tests>
public sealed partial class OperatingStateResolutionService : BackgroundService, Whizbang.Core.Observability.IDbMechanismOwner {
  private readonly IOperatingState _state;
  private readonly IWhizbangInstanceExit? _exit;
  private readonly TimeProvider _time;
  private readonly TimeSpan _retryDelay;
  private readonly ILogger _logger;

  /// <summary>Creates the service.</summary>
  /// <param name="state">The operating state to resolve.</param>
  /// <param name="exit">The one exit path a refused start takes; null rethrows instead.</param>
  /// <param name="timeProvider">The clock the retry delay runs on.</param>
  /// <param name="retryDelay">How long to wait between attempts.</param>
  /// <param name="logger">The logger.</param>
  public OperatingStateResolutionService(
      IOperatingState state, IWhizbangInstanceExit? exit, TimeProvider? timeProvider, TimeSpan retryDelay,
      ILogger<OperatingStateResolutionService>? logger) {
    ArgumentNullException.ThrowIfNull(state);
    _state = state;
    _exit = exit;
    _time = timeProvider ?? TimeProvider.System;
    _retryDelay = retryDelay;
    _logger = logger ?? NullLogger<OperatingStateResolutionService>.Instance;
  }

  /// <summary>Its statements (the fence and the persisted state) are startup work.</summary>
  public Whizbang.Core.Observability.DbMechanism DbMechanism => Whizbang.Core.Observability.DbMechanism.Startup;

  /// <summary>
  /// Raised after each failed attempt, once the retry is waiting on the clock (its delay is already scheduled, so a test
  /// that advances a fake clock on this signal always releases the retry): the signal a test waits on.
  /// </summary>
  public event Action<Exception>? AttemptFailed;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    while (!stoppingToken.IsCancellationRequested) {
      Exception failure;
      try {
        _ = await _state.EnsureResolvedAsync(stoppingToken).ConfigureAwait(false);
        // #2713: the resolved state is reported once, so a fleet that just started reports its state without being asked.
        if (_state is OperatingStateEngine engine) {
          await engine.AnnounceAsync(stoppingToken).ConfigureAwait(false);
        }
        return;
      } catch (EnvironmentFenceException refused) {
        LogRefused(_logger, refused.Message);
        if (_exit is null) {
          throw;
        }
        _exit.RequestExit(new InstanceExitRequest(ExitCause.StartupFailure, refused.Message, refused));
        return;
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        return;
      } catch (Exception ex) {
        LogAttemptFailed(_logger, ex, _retryDelay.TotalSeconds);
        failure = ex;
      }
      // The delay is scheduled before the failure is reported, so whoever hears it finds the retry already waiting.
      var delay = Task.Delay(_retryDelay, _time, stoppingToken);
      AttemptFailed?.Invoke(failure);
      try {
        await delay.ConfigureAwait(false);
      } catch (OperationCanceledException) {
        return;
      }
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Critical,
    Message = "Operating state: the environment fence refused the start (OnRestoreDetected = RefuseStart): {Reason}")]
  static partial void LogRefused(ILogger logger, string reason);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Operating state: resolution failed; messaging and schedules stay held, and it is tried again in {Seconds}s")]
  static partial void LogAttemptFailed(ILogger logger, Exception exception, double seconds);
}
