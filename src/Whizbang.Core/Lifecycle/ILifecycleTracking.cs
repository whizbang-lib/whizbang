// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// Handle for advancing a tracked event through lifecycle stages.
/// Encapsulates receptor invocation and tag processing.
/// </summary>
/// <remarks>
/// <para>
/// Each call to <see cref="AdvanceToAsync"/> invokes receptors and processes tags at the target stage.
/// It does not fire <see cref="LifecycleStage.ImmediateDetached"/>, which runs once per message, after the
/// handler, not after each stage. For Inline stages, all hooks are awaited before returning.
/// For Detached stages, hooks are fire-and-forget with captured scope/context.
/// </para>
/// </remarks>
/// <docs>fundamentals/lifecycle/lifecycle-coordinator#tracking</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/LifecycleCoordinatorTests.cs:BeginTracking_CreatesTracking_AtEntryStageAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/LifecycleCoordinatorTests.cs:AdvanceTo_ThreadSafe_ConcurrentAccessAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/LifecycleCoordinatorTests.cs:AdvanceBatchAsync_AdvancesAllTrackingsAsync</tests>
public interface ILifecycleTracking {
  /// <summary>
  /// Gets the event ID being tracked.
  /// </summary>
  Guid EventId { get; }

  /// <summary>
  /// Gets the current lifecycle stage this tracking instance has reached.
  /// </summary>
  LifecycleStage CurrentStage { get; }

  /// <summary>
  /// Gets whether lifecycle processing has completed for this event.
  /// </summary>
  bool IsComplete { get; }

  /// <summary>
  /// Advances to the next stage. Invokes receptors and processes tags.
  /// For Detached stages: receptors fire-and-forget in their own scope, and run until the host stops.
  /// For Inline stages: awaits all receptors before returning.
  /// </summary>
  /// <param name="stage">The stage to advance to.</param>
  /// <param name="scopedProvider">Scoped service provider for receptor resolution.</param>
  /// <param name="ct">Cancels an Inline stage. A Detached stage outlives the caller and never runs on this token: only
  /// the host stopping ends it (#2661).</param>
  ValueTask AdvanceToAsync(
    LifecycleStage stage,
    IServiceProvider scopedProvider,
    CancellationToken ct);

  /// <summary>
  /// Waits for all in-flight detached tasks to complete.
  /// Used for graceful shutdown and testing — production callers should not normally need this.
  /// </summary>
  ValueTask DrainDetachedAsync();

  /// <summary>
  /// Advances to the next stage for multiple events (batch operation).
  /// Used by PerspectiveWorker for PrePerspective/PostPerspective stages.
  /// </summary>
  /// <param name="trackings">The tracking instances to advance.</param>
  /// <param name="stage">The stage to advance to.</param>
  /// <param name="scopedProvider">Scoped service provider for receptor resolution.</param>
  /// <param name="ct">Cancellation token.</param>
  static ValueTask AdvanceBatchAsync(
    IEnumerable<ILifecycleTracking> trackings,
    LifecycleStage stage,
    IServiceProvider scopedProvider,
    CancellationToken ct) {
    return _advanceBatchCoreAsync(trackings, stage, scopedProvider, ct);
  }

  /// <summary>
  /// Default implementation for batch advancement.
  /// </summary>
  private static async ValueTask _advanceBatchCoreAsync(
    IEnumerable<ILifecycleTracking> trackings,
    LifecycleStage stage,
    IServiceProvider scopedProvider,
    CancellationToken ct) {
    foreach (var tracking in trackings) {
      await tracking.AdvanceToAsync(stage, scopedProvider, ct).ConfigureAwait(false);
    }
  }
}
