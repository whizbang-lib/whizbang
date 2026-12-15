// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Testing;

/// <summary>
/// Centralized timeout scaling for integration tests.
/// CI environments (GitHub Actions, Azure DevOps) are slower than local Docker:
/// set WHIZBANG_TEST_TIMEOUT_MULTIPLIER to scale all completion-signal timeouts.
/// </summary>
/// <remarks>
/// <para>
/// This does NOT change the completion-signal pattern: tests still use TaskCompletionSource
/// and only wait for actual completion. The multiplier just extends the safety-net timeout
/// for environments where message delivery is slower (ASB emulator on shared CI runners).
/// </para>
/// <para>
/// Inside a test body every scaled wait is also bounded by that test's own timeout (#3113): it ends while
/// <see cref="Bound"/>'s reserve is still left, so a wait that is never satisfied throws its own exception, naming what
/// it waited for, instead of running past the test's timeout, whose message names nothing. A wait in a hook or with no
/// running test is scaled only.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs</tests>
public static class TestTimeouts {
  /// <summary>
  /// Multiplier applied to all test timeout values.
  /// Default: 1 (no scaling). Set WHIZBANG_TEST_TIMEOUT_MULTIPLIER env var to override.
  /// </summary>
  public static int Multiplier { get; } = int.TryParse(
    Environment.GetEnvironmentVariable("WHIZBANG_TEST_TIMEOUT_MULTIPLIER"), out var m) && m > 0 ? m : 1;

  /// <summary>The least time a bounded wait leaves before its test's timeout, for the wait to throw and the test to report it.</summary>
  internal static TimeSpan MinimumReserve { get; } = TimeSpan.FromSeconds(5);

  /// <summary>
  /// Scales a timeout value by the multiplier, bounded by the running test's own timeout.
  /// </summary>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Scale_InsideATestBody_EndsBeforeTheTestsTimeoutAsync</tests>
  public static int Scale(int timeoutMilliseconds) =>
    (int)Scale(TimeSpan.FromMilliseconds(timeoutMilliseconds)).TotalMilliseconds;

  /// <summary>
  /// Scales a timeout value by the multiplier, bounded by the running test's own timeout.
  /// </summary>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Scale_InsideATestBody_EndsBeforeTheTestsTimeoutAsync</tests>
  public static TimeSpan Scale(TimeSpan timeout) => Scale(timeout, TestContext.Current);

  /// <summary>Scales <paramref name="timeout"/>, bounded by <paramref name="context"/>'s test body when there is one.</summary>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Scale_WithNoRunningTest_IsScaledOnlyAsync</tests>
  internal static TimeSpan Scale(TimeSpan timeout, TestContext? context) {
    var scaled = timeout * Multiplier;
    return context is null
      ? scaled
      : Bound(scaled, context.Metadata.TestDetails.Timeout, context.Execution.TestStart, context.Execution.TestEnd,
        DateTimeOffset.UtcNow);
  }

  /// <summary>
  /// <paramref name="wait"/>, or less when it would outlast the test body it runs in: the time left before
  /// <paramref name="testTimeout"/> less a reserve of a tenth of the timeout, at least <see cref="MinimumReserve"/>,
  /// and never below zero. Outside a test body (not started, or ended) or with no timeout it is unchanged.
  /// </summary>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Bound_AWaitLongerThanTheTestsBudget_EndsAReserveBeforeTheTestTimesOutAsync</tests>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Bound_AShortTimeout_KeepsTheMinimumReserveAsync</tests>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Bound_AWaitWithinTheBudget_IsUnchangedAsync</tests>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Bound_TheBudgetAlreadySpent_EndsTheWaitAtOnceAsync</tests>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Bound_OutsideATestBody_IsUnchangedAsync</tests>
  /// <tests>tests/Whizbang.Testing.Tests/TestTimeoutsTests.cs:Bound_ATestWithNoTimeout_IsUnchangedAsync</tests>
  internal static TimeSpan Bound(
      TimeSpan wait, TimeSpan? testTimeout, DateTimeOffset? bodyStarted, DateTimeOffset? bodyEnded, DateTimeOffset now) {
    if (testTimeout is not { } timeout || bodyStarted is not { } started || bodyEnded is not null) {
      return wait;
    }
    var reserve = timeout / 10 > MinimumReserve ? timeout / 10 : MinimumReserve;
    var left = started + timeout - reserve - now;
    if (left <= TimeSpan.Zero) {
      return TimeSpan.Zero;
    }
    return wait < left ? wait : left;
  }
}
