// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// Per-event tracking state that drives lifecycle stage transitions.
/// Encapsulates receptor invocation and tag processing.
/// </summary>
/// <remarks>
/// Thread-safe via <see cref="Lock"/> for stage transitions.
/// The <see cref="AdvanceToAsync"/> method resolves <see cref="IReceptorInvoker"/>
/// from the scoped provider and delegates invocation.
/// </remarks>
/// <docs>fundamentals/lifecycle/lifecycle-coordinator#tracking-state</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/LifecycleCoordinatorTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/LifecycleCoordinatorTests.cs:BeginTracking_CreatesTracking_AtEntryStageAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/LifecycleCoordinatorTests.cs:AdvanceTo_InvokesReceptors_AndUpdatesCurrentStageAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/LifecycleCoordinatorTests.cs:GetTracking_ReturnsCurrentStage_DuringProcessingAsync</tests>
internal sealed partial class LifecycleTrackingState(
  Guid eventId,
  IMessageEnvelope envelope,
  LifecycleStage entryStage,
  MessageSource source,
  Guid? streamId,
  Type? perspectiveType,
  ILogger logger) : ILifecycleTracking {
  private const string STAGE_TAG = "stage";
  private readonly IMessageEnvelope _envelope = envelope;
  private readonly MessageSource _source = source;
  private readonly Guid? _streamId = streamId;
  private readonly Type? _perspectiveType = perspectiveType;
  private readonly ILogger _logger = logger;
  private readonly DebugAwareStopwatch _totalStopwatch = DebugAwareStopwatch.StartNew();
  private readonly List<StageRecord> _stageHistory = [];
  private readonly HashSet<LifecycleStage> _firedStages = [];
  private readonly List<Task> _detachedTasks = [];
  private readonly Lock _lock = new();
  private LifecycleStage _currentStage = entryStage;
  private bool _isComplete;
  private readonly TimeProvider _clock = TimeProvider.System;
  private DateTimeOffset _lastActivityUtc = TimeProvider.System.GetUtcNow();

  /// <summary>
  /// The coordinator's metrics, or null when the host registered none: each stage this entry enters is counted on
  /// <see cref="LifecycleCoordinatorMetrics.StageTransitions"/>, tagged by stage (#3500).
  /// </summary>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#observability</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/LifecycleCoordinatorMetricsTests.cs:AdvancingATrackedEvent_CountsEachStageItEnters_OnceAsync</tests>
  internal LifecycleCoordinatorMetrics? Metrics { get; init; }

  /// <summary>
  /// The clock activity is stamped on; the coordinator passes its own, so its inactivity sweep and these stamps
  /// read the same time (#1797). Setting it restarts the activity stamp on that clock.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/LifecycleTrackingEndsTests.cs:Sweep_KeepsAnUnreportedEntry_UntilTheInjectedClockPassesTheBoundAsync</tests>
  internal TimeProvider Clock {
    get => _clock;
    init {
      _clock = value;
      _lastActivityUtc = value.GetUtcNow();
    }
  }

  /// <inheritdoc/>
  public Guid EventId { get; } = eventId;

  /// <inheritdoc/>
  public LifecycleStage CurrentStage {
    get {
      lock (_lock) {
        return _currentStage;
      }
    }
  }

  /// <inheritdoc/>
  public bool IsComplete {
    get {
      lock (_lock) {
        return _isComplete;
      }
    }
  }

  /// <summary>
  /// Last time any activity occurred on this tracking instance.
  /// Used for debounce-style stale tracking cleanup — resets on every stage transition
  /// and perspective signal, creating a sliding inactivity window.
  /// </summary>
  public DateTimeOffset LastActivityUtc {
    get {
      lock (_lock) {
        return _lastActivityUtc;
      }
    }
  }

  /// <summary>
  /// Resets the inactivity timer. Called when a perspective signals completion
  /// to keep the tracking alive while perspectives are still trickling in.
  /// </summary>
  internal void TouchActivity() {
    lock (_lock) {
      _lastActivityUtc = Clock.GetUtcNow();
    }
  }

  /// <summary>
  /// Waits for all in-flight detached tasks to complete.
  /// Used for graceful shutdown and testing — production callers should not need this.
  /// </summary>
  public async ValueTask DrainDetachedAsync() {
    Task[] tasks;
    lock (_lock) {
      tasks = [.. _detachedTasks];
    }
    await Task.WhenAll(tasks).ConfigureAwait(false);
  }

  /// <summary>
  /// Returns a snapshot of in-flight detached tasks.
  /// Used by the coordinator to collect tasks from abandoned trackings.
  /// </summary>
  internal Task[] GetDetachedTasks() {
    lock (_lock) {
      return [.. _detachedTasks];
    }
  }

  /// <summary>
  /// Replay mode propagated from the worker before advancing terminal stages (#3129).
  /// </summary>
  /// <docs>fundamentals/receptors/lifecycle-receptors#processing-mode</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathChannelTests.BranchCoverage.cs:FirePostLifecycleDetached_WithRealLifecycleCoordinator_PropagatesIsNewFalseAndReplayModeAsync</tests>
  internal Messaging.ProcessingMode? ProcessingMode { get; set; }

  /// <summary>
  /// Whether the tracked event is newly processed (<see langword="true"/>) or was already processed
  /// before a replay (<see langword="false"/>). Defaults to <see langword="true"/> for live events.
  /// </summary>
  internal bool IsNewEvent { get; set; } = true;

  /// <inheritdoc/>
  public async ValueTask AdvanceToAsync(
    LifecycleStage stage,
    IServiceProvider scopedProvider,
    CancellationToken ct) {
    var stageStopwatch = DebugAwareStopwatch.StartNew();
    var startedAt = Clock.GetUtcNow();

    lock (_lock) {
      // Stage guard: each stage fires at most once per event (exactly-once guarantee)
      if (_isComplete || !_firedStages.Add(stage)) {
        return;
      }
      _currentStage = stage;
      _lastActivityUtc = Clock.GetUtcNow();
    }
    Metrics?.StageTransitions.Add(1, new KeyValuePair<string, object?>(STAGE_TAG, stage.ToString()));

    // Resolve scoped invoker
    var invoker = scopedProvider.GetService<IReceptorInvoker>();
    if (invoker is null) {
      _recordStage(stage, stageStopwatch, startedAt);
      return;
    }

    var context = new LifecycleExecutionContext {
      CurrentStage = stage,
      EventId = EventId,
      StreamId = _streamId,
      PerspectiveType = _perspectiveType,
      MessageSource = _source,
      AttemptNumber = 1,
      ProcessingMode = ProcessingMode,
      IsNewEvent = IsNewEvent
    };

    if (stage.IsDetached()) {
      // Detached stages: fire-and-forget with own DI scope.
      // The receptor runs independently — if it calls WaitForStreamAsync, it blocks its own task, not the pipeline.
      // The stage outlives the caller, so it never runs on the caller's token: a lease canceled when the dispatch
      // returns, or a request that ended, dropped it without a trace (#2661). Only the host stopping ends it, after the
      // grace period (#2683), and the task is started without a token so a stage the stop ends is still logged.
      _recordStage(stage, stageStopwatch, startedAt);
      var scopeFactory = scopedProvider.GetRequiredService<IServiceScopeFactory>();
      var detachedCt = DetachedStageCancellation.HostStopping(scopedProvider);
      var detachedTask = Task.Run(async () => {
        // Not part of the unit of work of the step that started it; its own handling holds its writes (#2944)
        DispatchOutboxCollector.ClearForDetachedWork();
        try {
          await using var detachedScope = scopeFactory.CreateAsyncScope();
          await SecurityContextHelper.EstablishFullContextAsync(_envelope, detachedScope.ServiceProvider, detachedCt);
          var detachedInvoker = detachedScope.ServiceProvider.GetService<IReceptorInvoker>();
          if (detachedInvoker is null) {
            return;
          }
          await detachedInvoker.InvokeAsync(_envelope, stage, context, detachedCt).ConfigureAwait(false);
        } catch (OperationCanceledException) when (detachedCt.IsCancellationRequested) {
          LogDetachedStageStopped(_logger, stage, _envelope.MessageId.Value);
        } catch (Exception ex) {
          // Errors normally surface via receptor telemetry, but a throw BEFORE telemetry (DI scope /
          // security-context failure) would fail the detached stage invisibly — always log it via the
          // injected logger (NullLogger no-ops only for manual construction / a log-free host).
          LogDetachedStageError(_logger, ex, stage, _envelope.MessageId.Value);
        }
      }, CancellationToken.None);
      lock (_lock) {
        _detachedTasks.Add(detachedTask);
      }
      // Recorded with the host, so its stop waits for the stage for the grace period before disposing the provider (#2683)
      scopedProvider.GetService<DetachedLifecycleWork>()?.Track(detachedTask);
    } else {
      // Inline stages: await directly — blocks the pipeline until all receptors complete
      await invoker.InvokeAsync(_envelope, stage, context, ct).ConfigureAwait(false);

      _recordStage(stage, stageStopwatch, startedAt);
    }

    // Mark complete after PostLifecycleInline
    if (stage == LifecycleStage.PostLifecycleInline) {
      lock (_lock) {
        _isComplete = true;
      }
      _totalStopwatch.Stop();
    }
  }

  private void _recordStage(LifecycleStage stage, DebugAwareStopwatch stageStopwatch, DateTimeOffset startedAt) {
    stageStopwatch.Stop();
    lock (_lock) {
      _stageHistory.Add(new StageRecord(stage, stageStopwatch.Elapsed, startedAt));
    }
  }

  [LoggerMessage(
    Level = LogLevel.Error,
    Message = "Detached lifecycle stage {Stage} failed for message {MessageId}"
  )]
  private static partial void LogDetachedStageError(ILogger logger, Exception ex, LifecycleStage stage, Guid messageId);

  [LoggerMessage(
    Level = LogLevel.Information,
    Message = "Detached lifecycle stage {Stage} for message {MessageId} did not finish: the host is stopping"
  )]
  private static partial void LogDetachedStageStopped(ILogger logger, LifecycleStage stage, Guid messageId);
}
