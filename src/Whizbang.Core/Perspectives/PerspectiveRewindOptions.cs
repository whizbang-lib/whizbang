// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Configuration options for perspective rewind detection, execution, and startup repair.
/// Controls whether rewinds are enabled, startup scan behavior, and concurrency limits.
/// </summary>
/// <docs>fundamentals/perspectives/rewind</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRewindOptionsTests.cs</tests>
public class PerspectiveRewindOptions {
  /// <summary>
  /// Master switch for rewind detection and execution.
  /// When disabled, out-of-order events are detected (Phase 4.6B) but not replayed.
  /// Default: true.
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// Whether to scan for and repair streams needing rewind on service startup.
  /// When enabled, queries wh_perspective_cursors for RewindRequired flag
  /// and processes them before or during normal polling.
  /// Default: true.
  /// </summary>
  public bool StartupScanEnabled { get; set; } = true;

  /// <summary>
  /// Controls whether startup rewinds block the worker from polling
  /// or run concurrently in the background.
  /// Default: Blocking (rewinds complete before serving reads).
  /// </summary>
  public RewindStartupMode StartupRewindMode { get; set; } = RewindStartupMode.Blocking;

  /// <summary>
  /// Maximum number of concurrent rewind operations.
  /// Limits parallel replay to prevent overwhelming the database during large catch-ups.
  /// Default: 3.
  /// </summary>
  public int MaxConcurrentRewinds { get; set; } = 3;

  /// <summary>
  /// Sliding window before executing a rewind. While new late events keep arriving
  /// within this window, the rewind is deferred and the stream's perspective events
  /// are held back from the work batch (preventing starvation of other streams).
  /// Once the window expires with no new late events, the rewind executes once
  /// with all accumulated events.
  /// Default: 5 seconds.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#debounce</docs>
  public TimeSpan DebounceWindow { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>
  /// How many times a rewind may be asked for again with the same trigger on an unchanged stream before the worker logs
  /// a warning naming the perspective and the stream (#2366). Each repeat is settled without running either way, and
  /// counted on <c>whizbang.perspective.rewind_repeats</c>; the warning is written once per stream and trigger.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-repeated-rewind-is-settled</docs>
  public int RepeatWarningThreshold { get; set; } = 10;

  /// <summary>
  /// Hard cap on debounce duration. Forces rewind after this time even if
  /// new late events keep arriving (sliding window still active).
  /// Set equal to DebounceWindow for fixed-window behavior.
  /// Default: 30 seconds.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#debounce</docs>
  public TimeSpan MaxDebounceWindow { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>The default <see cref="MaxConcurrentRepairRewinds"/>.</summary>
  public const int DEFAULT_MAX_CONCURRENT_REPAIR_REWINDS = 1;

  /// <summary>
  /// The most repair rewinds one instance runs at a time (#3256). A repair rewind is one a writer flagged on a stream that
  /// holds no new event for the perspective: the received-stream re-sequence's, a position fill's, a carried flag's. Its
  /// replay can be long, and it holds the consumer loop that runs it; while this many run, the next one is left pending
  /// for a later claim instead, so a sweep of many idle streams never holds every consumer loop and live work on other
  /// streams keeps its pace. A rewind that live work waits on (the flagged stream also holds an event past the cursor, or
  /// a live event found the inversion) is not a repair: it runs at once, at the priority of the work waiting on it. Zero
  /// or less puts no bound on repair rewinds. Default: <see cref="DEFAULT_MAX_CONCURRENT_REPAIR_REWINDS"/>.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#repair-rewinds-yield-to-live-work</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.RepairRewindBudget.cs:DrainMode_ASweepOfRepairRewinds_TakesOneConsumerAtATime_AndLiveWorkOnAnotherStreamStillCompletesAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.RepairRewindBudget.cs:DrainMode_AFlaggedStreamWithALiveEvent_RewindsAtOnce_EvenWhileARepairRewindHoldsTheBudgetAsync</tests>
  public int MaxConcurrentRepairRewinds { get; set; } = DEFAULT_MAX_CONCURRENT_REPAIR_REWINDS;

  /// <summary>The default <see cref="MaxFlaggedRewindsCarriedPerPass"/>.</summary>
  public const int DEFAULT_MAX_FLAGGED_REWINDS_CARRIED_PER_PASS = 1000;

  /// <summary>
  /// The most flagged cursors with no queued work one pass carries (#2811): the maintenance cycle's pass, and each
  /// statement of the startup scan's. A cursor flagged RewindRequired with nothing queued for its stream (an operator's or
  /// a maintenance declaration) has its trigger queued, so a drain pair forms and rewinds it. Zero or less carries none.
  /// Default: 1000.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
  public int MaxFlaggedRewindsCarriedPerPass { get; set; } = DEFAULT_MAX_FLAGGED_REWINDS_CARRIED_PER_PASS;

  /// <summary>
  /// How long a carried flag waits before it is carried again (#2811), should its queued row go without a rewind (a
  /// rewind that failed until its row was dead-lettered). A flag never carried, or carried longer ago, is carried at the
  /// next pass. Default: 1 hour.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
  public TimeSpan FlaggedRewindCarryRetryInterval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Controls startup rewind behavior.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#startup-modes</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRewindOptionsTests.cs:RewindStartupMode_HasExpectedValuesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRewindOptionsTests.cs:Properties_CanBeSetAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanBlockingMode_StartsConsumersAndHoldsOnlyTheBarrierAsync</tests>
public enum RewindStartupMode {
  /// <summary>
  /// Rewinds complete before the worker starts polling for new work.
  /// Guarantees projections are repaired before serving reads.
  /// </summary>
  Blocking = 0,

  /// <summary>
  /// Worker starts polling immediately. Rewinds run concurrently in the background.
  /// Faster startup but projections may be stale briefly.
  /// </summary>
  Background = 1
}
