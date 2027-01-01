// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.RunControl;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: the startup resolution. It retries a failed resolution on its delay (messaging stays held meanwhile), and a
/// fence that refuses the start takes the one exit path as a startup failure.
/// </summary>
[Category("OperatingMode")]
public class OperatingStateResolutionServiceTests {
  /// <summary>A state whose resolution plays a script: each entry an exception to throw, or null to resolve.</summary>
  private sealed class ScriptedState(params Exception?[] script) : IOperatingState {
    private readonly Queue<Exception?> _script = new(script);
    private readonly TaskCompletionSource _resolved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Attempts { get; private set; }
    public Action? BeforeEachAttempt { get; set; }
    public Task Resolved => _resolved.Task;
    public OperatingStateSnapshot Current => throw new NotSupportedException();
    public RunState RunState => RunState.Running;

    public event Action<OperatingStateSnapshot>? Changed {
      add { /* the script never transitions */ }
      remove { /* nothing was attached */ }
    }

    public Task<OperatingStateSnapshot> EnsureResolvedAsync(CancellationToken cancellationToken = default) {
      Attempts++;
      BeforeEachAttempt?.Invoke();
      if (_script.Dequeue() is { } failure) {
        throw failure;
      }
      _resolved.TrySetResult();
      return Task.FromResult<OperatingStateSnapshot>(null!);
    }

    public Task<OperatingStateSnapshot> WhenAllowedAsync(string capability, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public IAsyncEnumerable<OperatingStateSnapshot> WatchAsync(CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }

  private sealed class RecordingExit : IWhizbangInstanceExit {
    private readonly TaskCompletionSource<InstanceExitRequest> _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<InstanceExitRequest> Requested => _requested.Task;
    public ExitCause? Cause => null;
    public InstanceExitReport? Report => null;
    public Task Completion => Task.CompletedTask;
    public void RequestExit(InstanceExitRequest request) => _requested.TrySetResult(request);
    public Task ExitAsync(InstanceExitRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
    public void OnHostStarting() { }
    public Task OnHostStoppingAsync(CancellationToken stopToken) => Task.CompletedTask;
  }

  [Test]
  public async Task AFailedResolution_IsRetriedOnTheDelay_UntilItResolvesAsync() {
    var state = new ScriptedState(new InvalidOperationException("relation does not exist"), null);
    var time = new FakeTimeProvider();
    using var service = new OperatingStateResolutionService(state, null, time, TimeSpan.FromSeconds(5), null);
    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    service.AttemptFailed += ex => failed.TrySetResult(ex);

    await service.StartAsync(CancellationToken.None);
    await Assert.That((await failed.Task).Message).Contains("relation");
    // The retry waits on the clock: advancing it is the only thing that lets the second attempt run.
    time.Advance(TimeSpan.FromSeconds(5));
    await state.Resolved;
    await service.StopAsync(CancellationToken.None);

    await Assert.That(state.Attempts).IsEqualTo(2);
  }

  [Test]
  public async Task AFailedResolution_IsRetried_WithNobodyListeningForTheFailureAsync() {
    // AttemptFailed is a test seam; a host never subscribes, and the retry must not depend on it. A zero delay retries
    // at once, so the second attempt completing is the signal.
    var state = new ScriptedState(new InvalidOperationException("relation does not exist"), null);
    using var service = new OperatingStateResolutionService(state, null, null, TimeSpan.Zero, null);

    await service.StartAsync(CancellationToken.None);
    await state.Resolved;
    await service.ExecuteTask!;
    await service.StopAsync(CancellationToken.None);

    await Assert.That(state.Attempts).IsEqualTo(2);
  }

  [Test]
  public async Task Fence_OnRestoreDetected_RefuseStart_TakesTheExitPathAsAStartupFailureAsync() {
    var refused = new EnvironmentFenceException("WHIZ704: restored copy");
    var exit = new RecordingExit();
    using var service = new OperatingStateResolutionService(new ScriptedState(refused), exit, null, TimeSpan.FromSeconds(5), null);

    await service.StartAsync(CancellationToken.None);
    var request = await exit.Requested;
    await service.StopAsync(CancellationToken.None);

    await Assert.That(request.Cause).IsEqualTo(ExitCause.StartupFailure);
    await Assert.That(request.Exception).IsSameReferenceAs(refused);
  }

  [Test]
  public async Task Fence_RefuseStart_WithoutAnExitPath_FailsTheServiceAsync() {
    using var service = new OperatingStateResolutionService(
      new ScriptedState(new EnvironmentFenceException("WHIZ704")), null, null, TimeSpan.FromSeconds(5), null);

    await service.StartAsync(CancellationToken.None);

    await Assert.That(async () => await service.ExecuteTask!).Throws<EnvironmentFenceException>();
  }

  [Test]
  public async Task Stopping_EndsTheRetryAsync() {
    var state = new ScriptedState(new InvalidOperationException("down"));
    var time = new FakeTimeProvider();
    using var service = new OperatingStateResolutionService(state, null, time, TimeSpan.FromSeconds(5), null);
    var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    service.AttemptFailed += _ => failed.TrySetResult();

    await service.StartAsync(CancellationToken.None);
    await failed.Task;
    await service.StopAsync(CancellationToken.None);
    await service.ExecuteTask!;

    await Assert.That(state.Attempts).IsEqualTo(1);
    await Assert.That(() => new OperatingStateResolutionService(null!, null, null, TimeSpan.Zero, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Stopping_OnceTheRetryDelayHasPassed_MakesNoFurtherAttemptAsync() {
    // A zero delay has already passed when the failure is reported, so the stop below lands between the delay and the
    // next attempt: the service must see it there, not start another attempt on a host that is stopping.
    var state = new ScriptedState(new InvalidOperationException("down"), null);
    using var service = new OperatingStateResolutionService(state, null, null, TimeSpan.Zero, null);
    using var hostStopping = new CancellationTokenSource();
    service.AttemptFailed += _ => hostStopping.Cancel();

    await service.StartAsync(hostStopping.Token);
    await service.ExecuteTask!;

    await Assert.That(state.Attempts).IsEqualTo(1);
    await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task Stopping_WhileResolving_EndsQuietlyAsync() {
    var state = new ScriptedState(new OperationCanceledException());
    using var service = new OperatingStateResolutionService(state, null, null, TimeSpan.FromSeconds(5), null);
    using var hostStopping = new CancellationTokenSource();
    // The host stops while the attempt is in flight: the service's stop token (linked to the start token) is canceled
    // before the attempt's cancellation lands.
    state.BeforeEachAttempt = hostStopping.Cancel;

    await service.StartAsync(hostStopping.Token);
    await service.ExecuteTask!;

    await Assert.That(state.Attempts).IsEqualTo(1);
    await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  private sealed class SignalingSink : Whizbang.Core.OperatingMode.Fleet.IOperatingModeEventSink {
    public TaskCompletionSource<Whizbang.Core.OperatingMode.Fleet.IOperatingModeEvent> First { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask OnEventAsync(Whizbang.Core.OperatingMode.Fleet.IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
      First.TrySetResult(operatingModeEvent);
      return ValueTask.CompletedTask;
    }
  }

  [Test]
  public async Task OnceResolved_TheStateIsReportedOnce_SoAFreshFleetReportsWithoutBeingAskedAsync() {
    var sink = new SignalingSink();
    using var engine = new OperatingStateEngine(
      new Microsoft.Extensions.Options.OptionsMonitor<OperatingModeOptions>(
        new Microsoft.Extensions.Options.OptionsFactory<OperatingModeOptions>([], []), [], new Microsoft.Extensions.Options.OptionsCache<OperatingModeOptions>()),
      [], null, null, [], null, null, null, null, null, null) {
      EventSinks = () => [sink],
      Identity = () => new Whizbang.Core.OperatingMode.Fleet.OperatingModeIdentity("billing", Guid.Empty),
    };
    using var service = new OperatingStateResolutionService(engine, null, new FakeTimeProvider(), TimeSpan.FromSeconds(5), null);

    await service.StartAsync(CancellationToken.None);
    var reported = (Whizbang.Core.OperatingMode.Fleet.OperatingModeChanged)await sink.First.Task;
    await service.StopAsync(CancellationToken.None);

    await Assert.That(reported.From).IsNull();
    await Assert.That(reported.To).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(reported.Service).IsEqualTo("billing");
  }
}
