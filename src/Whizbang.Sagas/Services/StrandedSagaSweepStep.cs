// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;
using Whizbang.Sagas.Helpers;

namespace Whizbang.Sagas.Services;

/// <summary>
/// The maintenance step that re-arms the completion watchdog of sagas whose chain has ended.
/// </summary>
/// <remarks>
/// <para>
/// A watchdog chain is armed once, when a saga starts, and each tick arms the next. A tick lost to an
/// instance that stopped, or delivered to a version where nothing received it, ends the chain, and the
/// saga stays in progress forever. This step finds such sagas and has their service arm one tick.
/// </para>
/// <para>
/// A maintenance step rather than a timer of its own, so it runs only once the schema is ready and the
/// service has settled, on the interval operators already configure for housekeeping. It asks the work
/// coordinator which sagas still have a tick waiting in the outbox or an inbox; those are left alone.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepStepTests.cs</tests>
public sealed partial class StrandedSagaSweepStep(ILogger<StrandedSagaSweepStep> logger) : IMaintenanceStep {

  private static readonly string[] _tickTypeNames = [
    TypeNameFormatter.Format(typeof(SagaCompletionWatchdogTickEvent)),
  ];

  private static readonly string[] _reclaimTypeNames = [
    TypeNameFormatter.Format(typeof(SagaReclaimDueEvent)),
  ];

  /// <summary>How many closed claims one pass of the closed-run scan reads (#2762), armed or not.</summary>
  internal const int CLOSED_RUN_SCAN_WINDOW = 500;

  /// <inheritdoc />
  public string Name => "stranded-saga-sweep";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var wakes = new CoordinatorWakeLookup(services.GetService<IWorkCoordinator>());
    foreach (var participant in services.GetServices<ISagaWatchdogParticipant>()) {
      try {
        var armed = await participant.ArmStrandedSagasAsync(wakes, cancellationToken).ConfigureAwait(false);
        if (armed > 0) {
          LogArmed(logger, armed, participant.SagaName);
        }
      } catch (OperationCanceledException) {
        throw;
      } catch (Exception ex) {
        LogSweepFailed(logger, participant.SagaName, ex);
      }
    }
    try {
      await _armRunsWhoseTriggerDeadLetteredAsync(services, cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogDeadLetteredReleaseFailed(logger, ex);
    }
    try {
      await _armClosedRunsFromTheirClaimsAsync(services, wakes, cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogClosedRunScanFailed(logger, ex);
    }
  }

  /// <summary>How many closed runs one pass releases and arms again because their trigger dead-lettered (#3077).</summary>
  internal const int DEAD_LETTERED_RELEASE_LIMIT = 100;

  /// <summary>How many times one run's trigger is armed again after it dead-lettered, before it waits for an operator.</summary>
  internal const int MAX_REARMS_PER_RUN = 3;

  /// <summary>
  /// Arms again each closed run whose reclaim trigger was armed and then dead-lettered for good (#3077): the driver gives
  /// back its reclaim claim, which otherwise reads as armed forever, and settles the dead letters as superseded, for the
  /// sagas this host reclaims (known, and not keeping their progress), at most <see cref="DEAD_LETTERED_RELEASE_LIMIT"/>
  /// per pass and <see cref="MAX_REARMS_PER_RUN"/> times per run. Each is armed in its tenant, as the closed-run scan arms.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#a-trigger-that-dead-lettered</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/ClosedRunReclaimSweepTests.cs:Sweep_ClosedRunWhoseTriggerDeadLettered_IsArmedAgainInItsTenantAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/ClosedRunReclaimSweepTests.cs:Sweep_ReleaseFails_IsLogged_AndTheScanStillRunsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaBackgroundTriggerSecurityTests.cs:DeadLetteredTriggerOfARunWithNoTenant_IsArmedAgain_AndTheRunIsReclaimedAsync</tests>
  private async Task _armRunsWhoseTriggerDeadLetteredAsync(IServiceProvider services, CancellationToken cancellationToken) {
    if (services.GetService<SagaOptions>() is not { } options || services.GetService<ISagaEventEmitter>() is not { } emitter) {
      return;
    }
    var reclaimed = options.KnownSagaNames()
      .Where(name => options.ProgressDispositionFor(name) != SagaProgressDisposition.Keep)
      .ToList();
    var released = await emitter.ReleaseDeadLetteredReclaimsAsync(reclaimed, DEAD_LETTERED_RELEASE_LIMIT, MAX_REARMS_PER_RUN, cancellationToken)
      .ConfigureAwait(false);
    if (released is not { Count: > 0 }) {
      return;
    }
    var armed = 0;
    foreach (var run in released) {
      if (await _armReclaimAsync(emitter, options, run, cancellationToken).ConfigureAwait(false)) {
        armed++;
      }
    }
    LogDeadLetteredRunsArmed(logger, released.Count, armed);
  }

  /// <summary>
  /// Gives each closed run whose reclaim was never armed its trigger, found straight from the claim table (#2762): one
  /// window of closed claims per pass, resuming where the last pass ended, so every saga is reached, a <c>[Saga]</c>-declared
  /// one and a hand-written one whose own listing returns only open runs alike.
  /// </summary>
  /// <remarks>
  /// A run of a saga this host does not know (no abandon timeframe declares it) is left for a host that does, since nothing
  /// here would receive its trigger; a saga that keeps its progress is given none; a run with a trigger still waiting in the
  /// outbox or an inbox is left alone, and so is every run when that cannot be told. The trigger is published once, under
  /// the run's reclaim claim, in the tenant of the run's closing event, for the close plus the saga's grace.
  /// </remarks>
  private async Task _armClosedRunsFromTheirClaimsAsync(IServiceProvider services, ISagaWakeLookup wakes, CancellationToken cancellationToken) {
    if (services.GetService<SagaOptions>() is not { } options || services.GetService<ISagaEventEmitter>() is not { } emitter) {
      return;
    }
    var cursor = services.GetService<ClosedRunScanCursor>() ?? new ClosedRunScanCursor();
    var scan = await emitter.ScanClosedRunsAsync(cursor.ResumeAfter, CLOSED_RUN_SCAN_WINDOW, cancellationToken).ConfigureAwait(false);
    if (scan is null) {
      return;
    }
    cursor.ResumeAfter = scan.ResumeAfter;

    var due = scan.Unarmed
      .Where(r => options.AbandonAfterFor(r.SagaName) is not null && options.ProgressDispositionFor(r.SagaName) != SagaProgressDisposition.Keep)
      .ToList();
    if (due.Count == 0) {
      return;
    }
    // Unknown is answered as "a trigger is coming", as for ticks: a run left for the next cycle costs one interval.
    var coming = await wakes.WithPendingReclaimAsync([.. due.Select(r => r.RunId)], cancellationToken).ConfigureAwait(false);
    if (coming is null) {
      return;
    }
    var armed = 0;
    foreach (var run in due.Where(r => !coming.Contains(r.RunId))) {
      if (await _armReclaimAsync(emitter, options, run, cancellationToken).ConfigureAwait(false)) {
        armed++;
      }
    }
    if (armed > 0) {
      LogClosedRunsArmed(logger, armed);
    }
  }

  /// <summary>Arms one run's trigger in its tenant; a failure is that run's alone, logged and retried on a later cycle.</summary>
  private async Task<bool> _armReclaimAsync(ISagaEventEmitter emitter, SagaOptions options, UnarmedClosedRun run, CancellationToken cancellationToken) {
    var trigger = new SagaReclaimDueEvent { SagaName = run.SagaName, EntityId = run.EntityId, StreamId = run.RunId, ClosedAt = run.ClosedAt };
    try {
      return await emitter.RunInTenantAsync(run.TenantId,
          ct => emitter.PublishOnceAsync(SagaReclaimGuard.ClaimKey(run.SagaName, run.RunId), trigger, run.ClosedAt + options.ReclaimGraceFor(run.SagaName), ct),
          cancellationToken)
        .ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
      LogClosedRunArmFailed(logger, run.SagaName, run.RunId, ex);
      return false;
    }
  }

  /// <summary>Answers from the work coordinator's outbox and inbox, for ticks and reclaim triggers; unknown when there is none.</summary>
  private sealed class CoordinatorWakeLookup(IWorkCoordinator? coordinator) : ISagaWakeLookup {
    public Task<IReadOnlySet<Guid>?> WithPendingWakeAsync(IReadOnlyList<Guid> sagaIds, CancellationToken cancellationToken)
      => coordinator is null
        ? Task.FromResult<IReadOnlySet<Guid>?>(null)
        : coordinator.GetStreamsWithPendingMessagesAsync(sagaIds, _tickTypeNames, cancellationToken);

    public Task<IReadOnlySet<Guid>?> WithPendingReclaimAsync(IReadOnlyList<Guid> sagaIds, CancellationToken cancellationToken)
      => coordinator is null
        ? Task.FromResult<IReadOnlySet<Guid>?>(null)
        : coordinator.GetStreamsWithPendingMessagesAsync(sagaIds, _reclaimTypeNames, cancellationToken);
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Re-armed the completion watchdog of {Count} stranded {SagaName} saga(s) whose chain had ended")]
  private static partial void LogArmed(ILogger logger, int count, string sagaName);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Stranded-saga sweep for {SagaName} failed; the other sagas were still swept and this one retries next cycle")]
  private static partial void LogSweepFailed(ILogger logger, string sagaName, Exception exception);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Armed the reclaim of {Count} closed saga run(s) found from their closed claims with none armed")]
  private static partial void LogClosedRunsArmed(ILogger logger, int count);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Arming the reclaim of closed {SagaName} run {RunId} failed; the other runs were still armed and this one retries on a later cycle")]
  private static partial void LogClosedRunArmFailed(ILogger logger, string sagaName, Guid runId, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Released the reclaim claim of {Released} closed saga run(s) whose trigger was dead-lettered for good, settling those dead letters as superseded, and armed {Armed} again")]
  private static partial void LogDeadLetteredRunsArmed(ILogger logger, int released, int armed);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Releasing the closed saga runs whose reclaim trigger dead-lettered failed; the release retries next cycle")]
  private static partial void LogDeadLetteredReleaseFailed(ILogger logger, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Scanning the closed saga runs for missing reclaim triggers failed; the scan retries next cycle")]
  private static partial void LogClosedRunScanFailed(ILogger logger, Exception exception);
}
