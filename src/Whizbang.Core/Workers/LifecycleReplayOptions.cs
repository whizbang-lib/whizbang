// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// #3335: the replay, at a start, of the terminal lifecycle stages (<c>PostAllPerspectives</c> and <c>PostLifecycle</c>)
/// an event never finished because the instance running them stopped first. Bound from
/// <c>Whizbang:Workers:Perspective:LifecycleReplay</c>.
/// </summary>
/// <docs>operations/workers/perspective-worker#startup-sequence</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.LifecycleReplay.cs</tests>
public sealed class LifecycleReplayOptions {
  /// <summary>
  /// How far back from the start an unfinished event is still replayed. Default 24 hours: a service down for longer
  /// loses the stages of what it left unfinished, and says how many events that is. Zero or less turns the replay off.
  /// </summary>
  /// <remarks>
  /// Never further back than the completion markers are kept
  /// (<see cref="MaintenanceWorkerOptions.LifecycleCompletionRetentionDays"/>, 7 days by default): past that, an event that
  /// finished cannot be told from one that did not, and would run its stages again.
  /// </remarks>
  public TimeSpan Lookback { get; set; } = TimeSpan.FromHours(24);

  /// <summary>
  /// How long an instance waits before asking again for the duty that keeps the replay on one instance at a time. Default
  /// 30 seconds. Normal work does not wait for it.
  /// </summary>
  public TimeSpan DutyRetryInterval { get; set; } = TimeSpan.FromSeconds(30);
}
