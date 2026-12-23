// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Core.Component.Tests.DataProtection;

/// <summary>
/// #3186: the worker that reconciles the stored forms of protected perspective members on an interval. Each pass runs
/// under the run permit (#2045), a failed pass is logged and the next one runs, a stop during a pass ends the loop
/// without reporting it, and a stopped permit ends the loop before anything is written. Waits are on the worker's own
/// pass signal, with the interval advanced on a fake clock only once the worker has armed its wait.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedFormsWorker.cs</code-under-test>
[Category("Component")]
public class PerspectiveProtectedFormsWorkerTests {
  private static readonly TimeSpan _interval = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);

  [Test]
  public async Task TheWorker_ReconcilesEachInterval_UnderThePermit_LogsAFailedPass_AndStopsWithTheHostAsync() {
    var time = new ArmSignalingTimeProvider();
    var calls = 0;
    var heldDuringPass = new List<int>();
    var permit = new WhizbangRunPermit();
    var logger = new FakeLogger<PerspectiveProtectedFormsWorker>();
    var worker = new PerspectiveProtectedFormsWorker(_ => {
      heldDuringPass.Add(permit.Held);
      return ++calls == 2 ? throw new InvalidOperationException("down") : Task.CompletedTask;
    }, _interval, time, logger, permit);
    var passes = Channel.CreateUnbounded<bool>();
    worker.OnPassCompleted += ok => passes.Writer.TryWrite(ok);

    await worker.StartAsync(CancellationToken.None);
    var results = new List<bool>();
    for (var i = 0; i < 3; i++) {
      results.Add(await _nextPassAsync(time, passes.Reader));
    }
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(results).IsEquivalentTo([true, false, true], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(heldDuringPass.All(held => held == 1)).IsTrue().Because("every pass writes, so it holds the run permit");
    await Assert.That(permit.Held).IsEqualTo(0);
    await Assert.That(logger.Collector.GetSnapshot().Single(r => r.Level == LogLevel.Warning).Exception!.Message).IsEqualTo("down");
    await Assert.That(worker.RunPermit).IsSameReferenceAs(permit);
    await Assert.That(worker.DbMechanism).IsSameReferenceAs(DbMechanism.Rebuild);
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task TheWorker_StoppedDuringAPass_EndsWithoutReportingItAsync() {
    var time = new ArmSignalingTimeProvider();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var worker = new PerspectiveProtectedFormsWorker(async ct => {
      entered.TrySetResult();
      // A pass that never finishes on its own: only the stop ends it.
      await new TaskCompletionSource().Task.WaitAsync(ct);
    }, _interval, time, NullLogger<PerspectiveProtectedFormsWorker>.Instance);
    var reported = false;
    worker.OnPassCompleted += _ => reported = true;

    await worker.StartAsync(CancellationToken.None);
    using (var deadline = new CancellationTokenSource(_deadline)) {
      await time.AdvanceOnceArmedAsync(_interval, deadline.Token);
      await entered.Task.WaitAsync(deadline.Token);
    }
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(reported).IsFalse();
    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task AStoppedRunPermit_EndsTheLoop_WithoutReconcilingAsync() {
    // #2045: a stop is final. The loop ends on the stopped permit, with the host's stopping token still uncanceled.
    var time = new ArmSignalingTimeProvider();
    var permit = new WhizbangRunPermit();
    await permit.ChangeAsync(RunState.Stopped, CancellationToken.None);
    var reconciled = 0;
    var worker = new PerspectiveProtectedFormsWorker(_ => {
      reconciled++;
      return Task.CompletedTask;
    }, _interval, time, NullLogger<PerspectiveProtectedFormsWorker>.Instance, permit);

    await worker.StartAsync(CancellationToken.None);
    // One interval passes; the loop then ends on the stopped permit. The deadline only bounds a loop that never would.
    bool ended;
    using (var deadline = new CancellationTokenSource(_deadline)) {
      await time.AdvanceOnceArmedAsync(_interval, deadline.Token);
      await worker.ExecuteTask!.WaitAsync(deadline.Token);
      ended = worker.ExecuteTask.IsCompleted;
    }
    var reconciledBeforeStop = reconciled;
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(ended).IsTrue().Because("a stopped permit ends the loop with the host still running");
    await Assert.That(worker.ExecuteTask!.Status).IsEqualTo(TaskStatus.RanToCompletion);
    await Assert.That(reconciledBeforeStop).IsEqualTo(0);
  }

  // Advances the clock one interval once the worker has armed its wait, and returns the pass that interval runs.
  private static async Task<bool> _nextPassAsync(ArmSignalingTimeProvider time, ChannelReader<bool> passes) {
    using var deadline = new CancellationTokenSource(_deadline);
    await time.AdvanceOnceArmedAsync(_interval, deadline.Token);
    return await passes.ReadAsync(deadline.Token);
  }

  // A fake clock that signals each timer the worker creates, so the test advances time only after the worker's wait is
  // armed: advancing before it would be lost, and the pass would never come.
  private sealed class ArmSignalingTimeProvider : FakeTimeProvider {
    private readonly Channel<bool> _armed = Channel.CreateUnbounded<bool>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _armed.Writer.TryWrite(true);
      return timer;
    }

    public async Task AdvanceOnceArmedAsync(TimeSpan by, CancellationToken cancellationToken) {
      await _armed.Reader.ReadAsync(cancellationToken);
      Advance(by);
    }
  }
}
