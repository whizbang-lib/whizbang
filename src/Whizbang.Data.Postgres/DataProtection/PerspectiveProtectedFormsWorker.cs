// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Reconciles the stored form of each protected perspective member again on an interval while the instance runs
/// (#3186): a change that waited for a mixed fleet queues its rebuild once the last instance writing another form is
/// gone, and a change toward ciphertext another instance recorded reaches this instance's query guards within one
/// interval. A pass that fails is logged and the next one tries again.
/// </summary>
/// <remarks>
/// Each pass writes (this instance's declarations, the recorded forms, a queued rebuild), so it holds the run permit
/// (#2045): a paused instance writes nothing, and a stopped one ends the loop. Its statements are attributed to
/// <see cref="DbMechanism.Rebuild"/>, the work it starts.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/DataProtection/PerspectiveProtectedFormsWorkerTests.cs</tests>
internal sealed partial class PerspectiveProtectedFormsWorker : BackgroundService, IObeysRunPermit, IDbMechanismOwner {
  private readonly Func<CancellationToken, Task> _reconcile;
  private readonly TimeSpan _interval;
  private readonly TimeProvider _time;
  private readonly ILogger<PerspectiveProtectedFormsWorker> _logger;

  /// <summary>Creates the worker.</summary>
  /// <param name="reconcile">One reconcile pass.</param>
  /// <param name="interval">How long the worker waits between passes.</param>
  /// <param name="time">The clock the interval is kept by.</param>
  /// <param name="logger">Where a failed pass is said.</param>
  /// <param name="runPermit">The instance's run permit; a worker given none is under no run control.</param>
  public PerspectiveProtectedFormsWorker(
      Func<CancellationToken, Task> reconcile, TimeSpan interval, TimeProvider time, ILogger<PerspectiveProtectedFormsWorker> logger,
      WhizbangRunPermit? runPermit = null) {
    _reconcile = reconcile;
    _interval = interval;
    _time = time;
    _logger = logger;
    RunPermit = runPermit ?? new WhizbangRunPermit();
  }

  /// <summary>The run permit every pass holds while it writes (#2045).</summary>
  public WhizbangRunPermit RunPermit { get; }

  /// <summary>The mechanism this worker's statements are attributed to: <see cref="DbMechanism.Rebuild"/>.</summary>
  public DbMechanism DbMechanism => DbMechanism.Rebuild;

  /// <summary>Raised after each pass: true when it reconciled, false when it failed.</summary>
  public event Action<bool> OnPassCompleted = static _ => { };

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    while (true) {
      await Task.Delay(_interval, _time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      if (stoppingToken.IsCancellationRequested) {
        return;
      }
      var reconciled = false;
      try {
        using (await RunPermit.EnterAsync(stoppingToken).ConfigureAwait(false)) {
          await _reconcile(stoppingToken).ConfigureAwait(false);
        }
        reconciled = true;
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || RunPermit.State == RunState.Stopped) {
        // The host or the run control is stopping; what the pass did not finish, the next start does.
        return;
      } catch (Exception ex) {
        LogPassFailed(_logger, ex);
      }
      OnPassCompleted(reconciled);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Reconciling the stored forms of protected perspective members failed; the next pass tries again, and members already converting stay queried as ciphertext.")]
  static partial void LogPassFailed(ILogger logger, Exception exception);
}
