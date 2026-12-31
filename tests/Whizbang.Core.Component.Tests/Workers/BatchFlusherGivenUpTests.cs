// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3421: the flusher says which items it will never flush: a batch dropped after its last attempt, one a stop gave up on,
/// and what a stop finds still queued. Whoever holds something until its write lands lets go of it then.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/BatchFlusher.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/batched-flushers</docs>
public class BatchFlusherGivenUpTests {
  private static BatchFlusherOptions _options(int drainTimeoutMs = 5000) => new() {
    CoalesceWindowMs = 0,
    MaxBatchSize = 1,
    ImmediateFlushThreshold = 1,
    MaxFlushAttempts = 1,
    DrainTimeoutMs = drainTimeoutMs,
  };

  [Test]
  public async Task ABatchDroppedAfterItsLastAttempt_IsGivenUp_AndOneThatLandedIsNotAsync() {
    var givenUp = new List<int>();
    var flusher = new BatchFlusher<int>(static (items, _) => items[0] == 1 ? throw new TimeoutException("no answer") : Task.CompletedTask,
      _options(), NullLogger.Instance, timeProvider: null, started: false) { OnGivenUp = givenUp.AddRange };
    flusher.Start();

    await flusher.EnqueueAsync(1);
    await flusher.EnqueueAsync(2);
    await flusher.DisposeAsync();

    await Assert.That(givenUp).IsEquivalentTo([1]);
  }

  [Test]
  public async Task WhatAStopFindsQueued_IsGivenUpAsync() {
    var givenUp = new List<int>();
    var flusher = new BatchFlusher<int>(static (_, _) => Task.CompletedTask, _options(), NullLogger.Instance, timeProvider: null, started: false) {
      OnGivenUp = givenUp.AddRange,
    };
    await flusher.EnqueueAsync(1);
    await flusher.EnqueueAsync(2);

    await flusher.DisposeAsync();

    await Assert.That(givenUp).IsEquivalentTo([1, 2]);
  }

  [Test]
  public async Task ABatchAStopGivesUpOn_AndWhatWaitsBehindIt_AreGivenUpAsync() {
    var givenUp = new List<int>();
    var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    // The flush answers only to the stop's cancellation, which follows the drain bound.
    var flusher = new BatchFlusher<int>(async (_, ct) => {
      flushing.TrySetResult();
      await Task.Delay(Timeout.Infinite, ct); // review-checks:allow waits on cancellation only, never on time; the flusher's stop is the signal
    }, _options(drainTimeoutMs: 1), NullLogger.Instance, timeProvider: null, started: false) { OnGivenUp = givenUp.AddRange };
    flusher.Start();
    await flusher.EnqueueAsync(1);
    await flushing.Task.WaitAsync(TimeSpan.FromSeconds(30));
    await flusher.EnqueueAsync(2);

    await flusher.DisposeAsync();

    await Assert.That(givenUp).IsEquivalentTo([1, 2]);
  }
}
