// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Whizbang.Testing.Containers;
using Whizbang.Tests.Shared;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// The shared Service Bus emulator setup bounds the image download and the emulator's startup separately, each by the
/// start deadline every container start has.
/// </summary>
/// <remarks>
/// A merge-queue run lost the whole suite when a slow pull from mcr.microsoft.com spent the 240 s startup budget
/// and the setup failed with a bare "A task was canceled" (run 49617367717, #3127). The pull now has its own bound
/// and its own failure message, and the startup budget starts only once the images are local.
/// </remarks>
public class SharedFixtureSourceBudgetTests {
  private const string STEP = "running docker compose up";

  [Test]
  public async Task PullThatNeverCompletes_FailsWithThePullMessage_AndNeverStartsAsync() {
    var time = new FakeTimeProvider();
    var pullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = false;

    var setup = SharedFixtureSource.StartWithinBudgetsAsync(
      async ct => {
        pullStarted.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
      },
      _ => {
        started = true;
        return Task.CompletedTask;
      },
      () => STEP,
      time,
      CancellationToken.None);

    await pullStarted.Task;
    time.Advance(SharedFixtureSource.IMAGE_PULL_BUDGET);

    var failure = await Assert.ThrowsAsync<TimeoutException>(() => setup);
    await Assert.That(failure!.Message).Contains("image pull did not finish");
    await Assert.That(started).IsFalse();
  }

  [Test]
  public async Task APullThatTakesMostOfItsBudget_DoesNotSpendTheStartupBudgetAsync() {
    var time = new FakeTimeProvider();
    var pullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releasePull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var startupRunning = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var setup = SharedFixtureSource.StartWithinBudgetsAsync(
      async ct => {
        pullStarted.SetResult();
        await releasePull.Task.WaitAsync(ct);
      },
      async ct => {
        startupRunning.SetResult(ct);
        await releaseStartup.Task.WaitAsync(ct);
      },
      () => STEP,
      time,
      CancellationToken.None);

    await pullStarted.Task;
    time.Advance(SharedFixtureSource.IMAGE_PULL_BUDGET - TimeSpan.FromSeconds(1));
    releasePull.SetResult();
    var startup = await startupRunning.Task;
    time.Advance(TimeSpan.FromMinutes(1));

    await Assert.That(startup.IsCancellationRequested).IsFalse()
      .Because("the startup budget starts once the images are local, so a slow pull leaves it whole");
    releaseStartup.SetResult();
    await setup;
  }

  /// <summary>
  /// #3306: a startup that misses its budget fails naming what it was waiting for, not with a bare "A task was canceled"
  /// (a loaded build server lost 76 of the suite's 99 tests that way, while <c>docker compose down</c> was still running).
  /// </summary>
  [Test]
  public async Task StartupThatNeverFinishes_FailsWithATimeout_NamingTheStepItWaitedOnAsync() {
    var time = new FakeTimeProvider();
    var startupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var setup = SharedFixtureSource.StartWithinBudgetsAsync(
      _ => Task.CompletedTask,
      async ct => {
        startupStarted.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
      },
      () => STEP,
      time,
      CancellationToken.None);

    await startupStarted.Task;
    time.Advance(SharedFixtureSource.STARTUP_BUDGET);

    var failure = await Assert.ThrowsAsync<TimeoutException>(() => setup);
    await Assert.That(failure!.Message).Contains("did not start").And.Contains(STEP);
    await Assert.That(failure.InnerException).IsAssignableTo<OperationCanceledException>();
  }

  /// <summary>
  /// #3306: one bound per start. The emulator gets the start deadline every container start has, not 240 seconds of its
  /// own, and the hook that waits on the pull and then the start never gives up before either can fail by itself.
  /// </summary>
  [Test]
  public async Task TheBudgets_AreTheStandardStartDeadline_AndTheHookOutlastsBothAsync() {
    await Assert.That(SharedFixtureSource.STARTUP_BUDGET).IsEqualTo(ReaperFreeContainers.DefaultStartDeadline);
    await Assert.That(SharedFixtureSource.IMAGE_PULL_BUDGET).IsEqualTo(ReaperFreeContainers.DefaultStartDeadline);
    await Assert.That(SharedFixtureSource.IMAGE_PULL_BUDGET + SharedFixtureSource.STARTUP_BUDGET).IsLessThan(DefaultHookTimeout.Floor);
  }

  [Test]
  public async Task CallerCanceledDuringStartup_IsACancellationNotAStartupTimeoutAsync() {
    var time = new FakeTimeProvider();
    var startupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var caller = new CancellationTokenSource();

    var setup = SharedFixtureSource.StartWithinBudgetsAsync(
      _ => Task.CompletedTask,
      async ct => {
        startupStarted.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
      },
      () => STEP,
      time,
      caller.Token);

    await startupStarted.Task;
    await caller.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(() => setup);
  }

  [Test]
  public async Task CallerCanceledDuringPull_IsACancellationNotAPullTimeoutAsync() {
    var time = new FakeTimeProvider();
    var pullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var caller = new CancellationTokenSource();

    var setup = SharedFixtureSource.StartWithinBudgetsAsync(
      async ct => {
        pullStarted.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
      },
      _ => Task.CompletedTask,
      () => STEP,
      time,
      caller.Token);

    await pullStarted.Task;
    await caller.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(() => setup);
  }
}
