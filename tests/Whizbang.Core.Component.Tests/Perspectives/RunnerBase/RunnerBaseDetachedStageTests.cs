// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// The PrePerspectiveDetached stage an apply starts belongs to the host as well as to the apply (#3336): an apply that
/// fails or is canceled leaves it running, recorded for the host's stop to wait for, and what the stage then does is
/// logged, since the apply that would have thrown it is gone. The apply's own exception is thrown unchanged. The stage
/// runs on the host's detached-stage token, never the apply's (#2661), whose lease ends with the apply.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
/// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-at-host-stop</docs>
public class RunnerBaseDetachedStageTests {
  [Test]
  public async Task AnApplyThatFails_LeavesItsOpenStageRecorded_AndThrowsItsOwnExceptionAsync() {
    var stage = new OpenStage();
    var (harness, work) = _harness(stage);
    var failure = new InvalidOperationException("the apply failed");
    harness.Rows.WriteFails = failure;

    var thrown = await Assert.That(async () => await _applyAsync(harness)).Throws<InvalidOperationException>();

    await Assert.That(thrown).IsSameReferenceAs(failure);
    await Assert.That(work.InFlightCount).IsEqualTo(1)
      .Because("the host waits for the stage the failed apply started before it disposes the services the stage uses");
    stage.Release.SetResult();
    await work.DrainAsync(CancellationToken.None);
    await Assert.That(harness.Log.Lines.Where(l => l.Message.Contains("PrePerspectiveDetached"))).IsEmpty()
      .Because("a stage that finishes has nothing to report");
  }

  [Test]
  public async Task AStageThatFails_AfterItsApplyFailed_IsLogged_AndTheApplysExceptionStandsAsync() {
    var stage = new OpenStage();
    var (harness, work) = _harness(stage);
    var failure = new InvalidOperationException("the apply failed");
    var stageFailure = new InvalidOperationException("the stage failed");
    harness.Rows.WriteFails = failure;

    var thrown = await Assert.That(async () => await _applyAsync(harness)).Throws<InvalidOperationException>();
    stage.Release.SetException(stageFailure);
    await work.DrainAsync(CancellationToken.None);

    await Assert.That(thrown).IsSameReferenceAs(failure);
    var (level, message) = harness.Log.Lines.Single(l => l.Message.Contains("PrePerspectiveDetached"));
    await Assert.That(level).IsEqualTo(LogLevel.Error)
      .Because("no apply is left to throw it, so this line is the only trace of the stage's failure");
    await Assert.That(message).Contains(RbHarness.NAME).And.Contains(harness.StreamId.ToString());
    await Assert.That(harness.Log.Exceptions).Contains(stageFailure);
  }

  [Test]
  public async Task AStage_NeverRunsOnItsApplysTokenAsync() {
    var stage = new OpenStage();
    var (harness, work) = _harness(stage);
    using var lease = new CancellationTokenSource();
    harness.Rows.WriteFails = new InvalidOperationException("the apply failed");

    await Assert.That(async () => await _applyAsync(harness, lease.Token)).Throws<InvalidOperationException>();
    var handed = await stage.Started.Task;
    await lease.CancelAsync();   // as the worker's lease is once the apply it covered has ended

    await Assert.That(handed.IsCancellationRequested).IsFalse()
      .Because("a detached stage outlives what started it, so an ended lease must not cut it short");
    stage.Release.SetResult();
    await work.DrainAsync(CancellationToken.None);
  }

  [Test]
  public async Task AStageTheHostsStopEnds_IsLoggedAsNotFinished_NotAsAFailureAsync() {
    var stage = new OpenStage();
    var (harness, work) = _harness(stage);
    using var host = new StoppingHost();
    harness.Services.AddSingleton(new DetachedStageShutdown(
      Options.Create(new DetachedStageOptions { ShutdownGracePeriod = TimeSpan.Zero }), host, new FakeTimeProvider()));
    harness.Rows.WriteFails = new InvalidOperationException("the apply failed");

    await Assert.That(async () => await _applyAsync(harness)).Throws<InvalidOperationException>();
    var handed = await stage.Started.Task;
    host.StopApplication();
    await Assert.That(handed.IsCancellationRequested).IsTrue().Because("the end of the host's grace period ends the stage");
    stage.Release.SetCanceled(handed);
    await work.DrainAsync(CancellationToken.None);

    var (level, message) = harness.Log.Lines.Single(l => l.Message.Contains("PrePerspectiveDetached"));
    await Assert.That(level).IsEqualTo(LogLevel.Information)
      .Because("a stage the stop ends did not fail, and it is said that it did not finish");
    await Assert.That(message).Contains("the host is stopping");
  }

  [Test]
  public async Task AStageItsReceptorCancels_IsLoggedAtWarning_WithItsExceptionAsync() {
    var stage = new OpenStage();
    var (harness, work) = _harness(stage);
    harness.Rows.WriteFails = new InvalidOperationException("the apply failed");

    await Assert.That(async () => await _applyAsync(harness)).Throws<InvalidOperationException>();
    stage.Release.SetCanceled();
    await work.DrainAsync(CancellationToken.None);

    var (level, _) = harness.Log.Lines.Single(l => l.Message.Contains("PrePerspectiveDetached"));
    await Assert.That(level).IsEqualTo(LogLevel.Warning)
      .Because("the host is not stopping, so the cancellation is the receptor's own and its work was not done");
    await Assert.That(harness.Log.Exceptions.OfType<OperationCanceledException>()).HasSingleItem();
  }

  [Test]
  [Timeout(30000)]
  public async Task AnApplyCanceled_WhileItWaitsForItsStage_EndsCanceled_AndLeavesTheStageRecordedAsync(CancellationToken cancellationToken) {
    var stage = new OpenStage();
    var (harness, work) = _harness(stage);
    using var lease = new CancellationTokenSource();
    harness.Rows.OnFlush = lease.Cancel;   // the row is written; only the wait for the stage is left

    await Assert.That(async () => await _applyAsync(harness, lease.Token).WaitAsync(cancellationToken)).Throws<OperationCanceledException>()
      .Because("a stage that never ends must not hold the stream's apply past its lease");

    await Assert.That(harness.Rows.Has(harness.StreamId)).IsTrue();
    await Assert.That(work.InFlightCount).IsEqualTo(1);
    stage.Release.SetResult();
    await work.DrainAsync(CancellationToken.None);
  }

  [Test]
  public async Task APreparedApplyThatIsNeverCompleted_LeavesItsStageRecordedAsync() {
    var stage = new OpenStage();
    var (harness, work) = _harness(stage);
    harness.Rows.Prepares = true;
    var marked = harness.Add(harness.Marked("a"));

    await harness.Runner.PrepareAsync(harness.StreamId, RbHarness.NAME, null, [marked], null);

    await Assert.That(work.InFlightCount).IsEqualTo(1)
      .Because("a batch canceled between its prepare and its completion never reaches the wait at the apply's end");
    stage.Release.SetResult();
    await work.DrainAsync(CancellationToken.None);
  }

  [Test]
  public async Task AStageThatFails_WhileItsApplyWaitsForIt_StillFailsTheApplyAsync() {
    var stage = new OpenStage();
    var (harness, _) = _harness(stage);
    var stageFailure = new InvalidOperationException("the stage failed");
    stage.Release.SetException(stageFailure);

    var thrown = await Assert.That(async () => await _applyAsync(harness)).Throws<InvalidOperationException>();

    await Assert.That(thrown).IsSameReferenceAs(stageFailure)
      .Because("an apply that reaches its end throws its stage's failure, as before");
  }

  [Test]
  [Timeout(30000)]
  public async Task AFailedApply_InAContainerWithoutTheHostsRecord_StillLogsItsStagesFailureAsync(CancellationToken cancellationToken) {
    var stage = new OpenStage();
    var (harness, _) = _harness(stage, recorded: false);
    var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    harness.Log.OnLine = line => {
      if (line.Message.Contains("PrePerspectiveDetached")) {
        logged.TrySetResult();
      }
    };
    harness.Rows.WriteFails = new InvalidOperationException("the apply failed");

    await Assert.That(async () => await _applyAsync(harness)).Throws<InvalidOperationException>();
    stage.Release.SetException(new InvalidOperationException("the stage failed"));

    await Assert.That(async () => await logged.Task.WaitAsync(cancellationToken)).ThrowsNothing();
  }

  [Test]
  public async Task AStage_InAContainerWithNoReceptorInvoker_HasNothingToRun_AndTheApplyCompletesAsync() {
    var harness = new RbHarness();
    harness.Services.AddSingleton<IReceptorRegistry>(new PreDetachedRegistry());

    await _applyAsync(harness);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
    await Assert.That(harness.Log.Lines.Where(l => l.Message.Contains("PrePerspectiveDetached"))).IsEmpty();
  }

  // ─────────────────────────────────────────────────────────────────────────

  private static Task<PerspectiveCursorCompletion> _applyAsync(RbHarness harness, CancellationToken cancellationToken = default) {
    var marked = harness.Add(harness.Marked("a"));
    return harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked], cancellationToken);
  }

  private static (RbHarness Harness, DetachedLifecycleWork Work) _harness(OpenStage stage, bool recorded = true) {
    var harness = new RbHarness();
    var work = new DetachedLifecycleWork();
    if (recorded) {
      harness.Services.AddSingleton(work);
    }
    harness.Services.AddSingleton<IReceptorInvoker>(stage);
    harness.Services.AddSingleton<IReceptorRegistry>(new PreDetachedRegistry());
    return (harness, work);
  }

  /// <summary>A PrePerspectiveDetached stage that stays open until <see cref="Release"/> ends it, whatever its token says.</summary>
  private sealed class OpenStage : IReceptorInvoker {
    /// <summary>Completes with the token the stage was handed.</summary>
    public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
        CancellationToken cancellationToken = default) {
      Started.TrySetResult(cancellationToken);
      await Release.Task;
    }
  }

  /// <summary>A host that begins to stop when told to.</summary>
  private sealed class StoppingHost : IHostApplicationLifetime, IDisposable {
    private readonly CancellationTokenSource _stopping = new();
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => _stopping.Token;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() => _stopping.Cancel();
    public void Dispose() => _stopping.Dispose();
  }

  /// <summary>Lists a receptor at PrePerspectiveDetached only, so it is the one stage the runner starts.</summary>
  private sealed class PreDetachedRegistry : IReceptorRegistry {
    private static readonly ReceptorInfo[] _one =
      [new ReceptorInfo(typeof(RbMarked), "detached-stage", (_, _, _, _, _) => ValueTask.FromResult<object?>(null))];

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      stage == LifecycleStage.PrePerspectiveDetached ? _one : [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }
}
