// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// The shared Service Bus emulator setup bounds the image download and the emulator's startup separately.
/// </summary>
/// <remarks>
/// A merge-queue run lost the whole suite when a slow pull from mcr.microsoft.com spent the 240 s startup budget
/// and the setup failed with a bare "A task was canceled" (run 49617367717, #3127). The pull now has its own bound
/// and its own failure message, and the startup budget starts only once the images are local.
/// </remarks>
public class SharedFixtureSourceBudgetTests {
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
      time,
      CancellationToken.None);

    await pullStarted.Task;
    time.Advance(SharedFixtureSource.IMAGE_PULL_BUDGET);

    var failure = await Assert.ThrowsAsync<TimeoutException>(() => setup);
    await Assert.That(failure!.Message).Contains("image pull did not finish");
    await Assert.That(started).IsFalse();
  }

  [Test]
  public async Task PullSlowerThanTheStartupBudget_DoesNotSpendTheStartupBudgetAsync() {
    var time = new FakeTimeProvider();
    var pullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releasePull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = false;
    var startupCanceled = true;

    var setup = SharedFixtureSource.StartWithinBudgetsAsync(
      async ct => {
        pullStarted.SetResult();
        await releasePull.Task.WaitAsync(ct);
      },
      ct => {
        started = true;
        startupCanceled = ct.IsCancellationRequested;
        return Task.CompletedTask;
      },
      time,
      CancellationToken.None);

    await pullStarted.Task;
    time.Advance(SharedFixtureSource.STARTUP_BUDGET + TimeSpan.FromSeconds(1));
    releasePull.SetResult();
    await setup;

    await Assert.That(SharedFixtureSource.STARTUP_BUDGET).IsLessThan(SharedFixtureSource.IMAGE_PULL_BUDGET);
    await Assert.That(started).IsTrue();
    await Assert.That(startupCanceled).IsFalse();
  }

  [Test]
  public async Task StartupThatNeverFinishes_IsCanceledByTheStartupBudgetAsync() {
    var time = new FakeTimeProvider();
    var startupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var setup = SharedFixtureSource.StartWithinBudgetsAsync(
      _ => Task.CompletedTask,
      async ct => {
        startupStarted.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
      },
      time,
      CancellationToken.None);

    await startupStarted.Task;
    time.Advance(SharedFixtureSource.STARTUP_BUDGET);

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
      time,
      caller.Token);

    await pullStarted.Task;
    await caller.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(() => setup);
  }
}
