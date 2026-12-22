// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Reconciles the stored form of each protected perspective member again on an interval while the instance runs
/// (#3186): a change that waited for a mixed fleet queues its rebuild once the last instance writing another form is
/// gone, and a change toward ciphertext another instance recorded reaches this instance's query guards within one
/// interval. A pass that fails is logged and the next one tries again.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/PerspectiveProtectedFormsTests.cs</tests>
internal sealed partial class PerspectiveProtectedFormsWorker(
    Func<CancellationToken, Task> reconcile, TimeSpan interval, TimeProvider time, ILogger<PerspectiveProtectedFormsWorker> logger)
    : BackgroundService {
  /// <summary>Raised after each pass: true when it reconciled, false when it failed.</summary>
  public event Action<bool> OnPassCompleted = static _ => { };

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    while (true) {
      await Task.Delay(interval, time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      if (stoppingToken.IsCancellationRequested) {
        return;
      }
      var reconciled = false;
      try {
        await reconcile(stoppingToken).ConfigureAwait(false);
        reconciled = true;
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        // The host is stopping; what the pass did not finish, the next start does.
        return;
      } catch (Exception ex) {
        LogPassFailed(logger, ex);
      }
      OnPassCompleted(reconciled);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Reconciling the stored forms of protected perspective members failed; the next pass tries again, and members already converting stay queried as ciphertext.")]
  static partial void LogPassFailed(ILogger logger, Exception exception);
}
