// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Component.Tests.DataProtection;

/// <summary>
/// The retention sweep as a hosted worker (#3009): it sweeps at start and again each interval on its clock, keeps going
/// after a failed sweep, ends quietly when stopped mid-sweep, and with no policy never sweeps. Every wait is on the
/// worker's own sweep signals.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectRetentionWorker.cs</code-under-test>
public class SubjectRetentionWorkerTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);
  private static readonly SubjectRetentionPolicy _policy = new(DataClass.PersonalData, null, TimeSpan.FromDays(30));

  private static IOptions<SubjectRetentionOptions> _options(params SubjectRetentionPolicy[] policies) {
    var options = new SubjectRetentionOptions { SweepInterval = TimeSpan.FromMinutes(10) };
    foreach (var policy in policies) {
      options.Policies.Add(policy);
    }
    return Options.Create(options);
  }

  [Test]
  public async Task TheWorker_SweepsAtStart_AndAgainOnEachIntervalAsync() {
    var sweeper = new CountingSweeper();
    var clock = new FakeTimeProvider();
    using var worker = new SubjectRetentionWorker(sweeper, _options(_policy), clock, null);
    var sweeps = new SweepRecorder(worker);

    await worker.StartAsync(CancellationToken.None);
    var first = await sweeps.WaitForAsync(1);
    clock.Advance(TimeSpan.FromMinutes(10));
    var second = await sweeps.WaitForAsync(2);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(first.DryRun).IsFalse();
    await Assert.That(second.Policies).IsEmpty();
    await Assert.That(sweeper.Sweeps).IsEqualTo(2).Because("one at start, one when the interval passed, none in between");
  }

  [Test]
  public async Task AFailedSweep_IsReported_AndTheNextIntervalSweepsAgainAsync() {
    var sweeper = new CountingSweeper { Failure = new TimeoutException("the key store did not answer") };
    var clock = new FakeTimeProvider();
    using var worker = new SubjectRetentionWorker(sweeper, _options(_policy), clock, null);
    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.SweepFailed += ex => failed.TrySetResult(ex);
    var sweeps = new SweepRecorder(worker);

    await worker.StartAsync(CancellationToken.None);
    var failure = await failed.Task.WaitAsync(_deadline);
    sweeper.Failure = null;
    clock.Advance(TimeSpan.FromMinutes(10));
    await sweeps.WaitForAsync(1);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(failure).IsTypeOf<TimeoutException>();
    await Assert.That(sweeper.Sweeps).IsEqualTo(2);
  }

  [Test]
  public async Task StoppingDuringASweep_EndsTheWorker_AndAFailedSweepWithNoListenerIsOnlyLoggedAsync() {
    var sweeper = new CountingSweeper { Failure = new TimeoutException("the key store did not answer") };
    var clock = new FakeTimeProvider();
    using var worker = new SubjectRetentionWorker(sweeper, _options(_policy), clock, null);

    await worker.StartAsync(CancellationToken.None);
    // The first sweep fails with no listener; the next, on the interval, waits in the sweeper until the worker is stopped.
    await sweeper.FailedOnce.Task.WaitAsync(_deadline);
    sweeper.Failure = null;
    sweeper.Hold = true;
    clock.Advance(TimeSpan.FromMinutes(10));
    await sweeper.Holding.Task.WaitAsync(_deadline);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue().Because("a sweep canceled by the stop ends the worker quietly");
  }

  [Test]
  public async Task ASweepWithNoListener_Completes_AndTheNextIntervalSweepsAgainAsync() {
    // The first sweep completes with nothing subscribed to Swept; the second, on the interval, waits until the stop.
    var sweeper = new CountingSweeper { HoldFrom = 2 };
    var clock = new FakeTimeProvider();
    using var worker = new SubjectRetentionWorker(sweeper, _options(_policy), clock, null);

    await worker.StartAsync(CancellationToken.None);
    await sweeper.FirstStarted.Task.WaitAsync(_deadline);
    clock.Advance(TimeSpan.FromMinutes(10));
    await sweeper.Holding.Task.WaitAsync(_deadline);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(sweeper.Sweeps).IsEqualTo(2);
  }

  [Test]
  public async Task WithNoPolicy_TheWorkerEndsAtOnce_AndNeverSweepsAsync() {
    var sweeper = new CountingSweeper();
    using var worker = new SubjectRetentionWorker(sweeper, _options(), timeProvider: null,
      Microsoft.Extensions.Logging.Abstractions.NullLogger<SubjectRetentionWorker>.Instance);

    await worker.StartAsync(CancellationToken.None);
    await worker.ExecuteTask!.WaitAsync(_deadline);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(sweeper.Sweeps).IsEqualTo(0);
    await Assert.That(worker.RunPermit).IsNotNull();
  }

  /// <summary>Completes a wait as soon as the worker has completed the given number of sweeps.</summary>
  private sealed class SweepRecorder {
    private readonly Lock _gate = new();
    private readonly List<SubjectRetentionSweepResult> _sweeps = [];
    private readonly List<(int Count, TaskCompletionSource<SubjectRetentionSweepResult> Signal)> _waiters = [];

    public SweepRecorder(SubjectRetentionWorker worker) => worker.Swept += _add;

    private void _add(SubjectRetentionSweepResult result) {
      lock (_gate) {
        _sweeps.Add(result);
        foreach (var (_, signal) in _waiters.Where(w => w.Count == _sweeps.Count)) {
          signal.TrySetResult(result);
        }
      }
    }

    public Task<SubjectRetentionSweepResult> WaitForAsync(int count) {
      var signal = new TaskCompletionSource<SubjectRetentionSweepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
      lock (_gate) {
        if (_sweeps.Count >= count) {
          return Task.FromResult(_sweeps[count - 1]);
        }
        _waiters.Add((count, signal));
      }
      return signal.Task.WaitAsync(_deadline);
    }
  }

  /// <summary>A sweeper that counts its sweeps, and can fail or wait until canceled.</summary>
  private sealed class CountingSweeper : ISubjectRetentionSweeper {
    private int _sweeps;

    public int Sweeps => Volatile.Read(ref _sweeps);
    public Exception? Failure { get; set; }
    public bool Hold { get; set; }

    /// <summary>The sweep, counted from 1, from which every sweep waits until it is canceled; 0 for none.</summary>
    public int HoldFrom { get; set; }

    public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource FailedOnce { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask<SubjectRetentionSweepResult> SweepAsync(bool dryRun = false, CancellationToken cancellationToken = default) {
      var number = Interlocked.Increment(ref _sweeps);
      FirstStarted.TrySetResult();
      if (Failure is { } failure) {
        FailedOnce.TrySetResult();
        throw failure;
      }
      if (Hold || (HoldFrom > 0 && number >= HoldFrom)) {
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (cancellationToken.Register(() => canceled.TrySetCanceled(cancellationToken))) {
          Holding.TrySetResult();
          await canceled.Task;
        }
      }
      return new SubjectRetentionSweepResult(dryRun, []);
    }
  }
}
