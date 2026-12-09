// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The handover worker as hosted (#2557, #2925): it asks for partitions to hand over when the assigner publishes, at once,
/// and otherwise only on a slow backstop; while a handover is still in progress, or after a pass that failed, it asks
/// again on the short interval, never stopping the host. Driven on a fake clock, the coordinator's own calls and the
/// worker's public pass-completed event, never on real time.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <code-under-test>src/Whizbang.Core/Workers/PartitionHandoverWorker.cs</code-under-test>
public sealed class PartitionHandoverWorkerLoopTests {
  private static readonly int[][] _askedThenReAsked = [[3, 5], [5]];

  [Test]
  [Timeout(30000)]
  public async Task AFailedPass_IsRetriedOnTheNextInterval_AndThenHandsOverAsync(CancellationToken cancellationToken) {
    var coordinator = new ScriptedCoordinator();
    var time = new FakeTimeProvider();
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    using var worker = new PartitionHandoverWorker(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new Instance(), new PartitionTenures(), [],
      NullLogger<PartitionHandoverWorker>.Instance, new PartitionHandoverWorkerSettings { Time = time });

    await worker.StartAsync(cancellationToken);
    await coordinator.FirstAsked.WaitAsync(cancellationToken);
    time.Advance(PartitionHandoverWorker.Interval);
    var acknowledged = await coordinator.Acknowledged.WaitAsync(cancellationToken);
    await worker.StopAsync(cancellationToken);

    await Assert.That(acknowledged).IsEquivalentTo([new PartitionHandover(3, 5, Guid.Empty)])
      .Because("the pass after the failed one hands the partition over");
  }

  [Test]
  [Timeout(30000)]
  public async Task AnAcknowledgementThatFlipsPartOfWhatItNamed_IsReAskedOnTheNextInterval_UntilTheRestMoveAsync(
      CancellationToken cancellationToken) {
    // #2577: the database flips only the partitions no writer holds and leaves the rest handing over.
    var coordinator = new PartialCoordinator([3, 5]) { HeldOnFirstAsk = 5 };
    var time = new FakeTimeProvider();
    var worker = _worker(coordinator, time);

    await worker.StartAsync(cancellationToken);
    await coordinator.FirstAcknowledged.WaitAsync(cancellationToken);
    time.Advance(PartitionHandoverWorker.Interval);
    await coordinator.NothingLeft.WaitAsync(cancellationToken);
    await worker.StopAsync(cancellationToken);

    await Assert.That(coordinator.Asked).IsEquivalentTo(_askedThenReAsked)
      .Because("the pass after a partial acknowledgement asks again for exactly what did not move");
  }

  private static readonly TimeSpan _backstop = TimeSpan.FromSeconds(60);

  [Test]
  [Timeout(30000)]
  public async Task AnIdleInstance_AsksForItsHandoversAtMostOncePerBackstopInterval_AndThenOnTheBackstopAsync(
      CancellationToken cancellationToken) {
    // #2925: an instance with nothing handing over asked once a second, on every instance, for no work.
    var coordinator = new SwitchableCoordinator();
    var time = new FakeTimeProvider();
    var bus = new SignalBus([], []);
    var passes = new PassRecorder();
    var worker = _worker(coordinator, time, signals: bus, backstop: _backstop);
    var asks = new AsksAtEachPass(coordinator);
    worker.PassCompleted += asks.Record;
    worker.PassCompleted += passes.Record;

    await worker.StartAsync(cancellationToken);
    await passes.WaitForAsync(1, cancellationToken);
    // Just short of the backstop: no pass may come due. The publish rings a pass the test can wait on; a pass the
    // clock had already woken would have been reported before it, since the fake clock fires its timers inside Advance.
    time.Advance(_backstop - TimeSpan.FromMilliseconds(1));
    await bus.ReceiveAsync(new PartitionAssignmentPublishedSignal("1:1"), cancellationToken);
    await passes.WaitForAsync(2, cancellationToken);
    // The latest a jittered backstop comes due.
    time.Advance(_backstop * 1.25);
    await passes.WaitForAsync(3, cancellationToken);
    await worker.StopAsync(cancellationToken);

    // Each read at the pass it is about, not after the stop: the loop may wake again before the stop lands.
    var firstThree = passes.All.Take(3).ToList();
    await Assert.That(asks.Take(2)).IsEquivalentTo([1, 2])
      .Because("an idle instance asks once at start and once on the publish, never on its own inside the backstop");
    await Assert.That(firstThree.Select(p => p.Trigger)).IsEquivalentTo(
      [PartitionHandoverTrigger.Start, PartitionHandoverTrigger.Signal, PartitionHandoverTrigger.Backstop])
      .Because("the backstop is the only clock an idle instance runs on, for a publish it missed");
    await Assert.That(asks.Take(3)).IsEquivalentTo([1, 2, 3]).Because("one call per pass, and one pass per wake");
    await Assert.That(firstThree.All(p => p is { HandingOver: 0, Waiting: 0, Failure: null })).IsTrue();
  }

  [Test]
  [Timeout(30000)]
  public async Task AHandoverPublishedForThisInstance_WakesTheWorker_AndIsAcknowledgedWithoutWaitingForTheBackstopAsync(
      CancellationToken cancellationToken) {
    var coordinator = new SwitchableCoordinator();
    var time = new FakeTimeProvider();
    var started = time.GetUtcNow();
    var bus = new SignalBus([], []);
    var passes = new PassRecorder();
    var worker = _worker(coordinator, time, signals: bus, backstop: _backstop);
    worker.PassCompleted += passes.Record;

    await worker.StartAsync(cancellationToken);
    await passes.WaitForAsync(1, cancellationToken);
    coordinator.HandOver(new PartitionHandover(3, 5, Guid.Empty));
    await bus.ReceiveAsync(new PartitionAssignmentPublishedSignal("2:1"), cancellationToken);
    var acknowledged = await coordinator.Acknowledged.WaitAsync(cancellationToken);
    await passes.WaitForAsync(2, cancellationToken);
    await worker.StopAsync(cancellationToken);

    await Assert.That(acknowledged).IsEquivalentTo([new PartitionHandover(3, 5, Guid.Empty)]);
    await Assert.That(time.GetUtcNow()).IsEqualTo(started).Because("no clock moved: the publish alone woke the worker");
    var woken = passes.All[1];
    await Assert.That(woken.Trigger).IsEqualTo(PartitionHandoverTrigger.Signal);
    await Assert.That(woken.HandingOver).IsEqualTo(1);
    await Assert.That(woken.Flipped).IsEquivalentTo([3]);
    await Assert.That(woken.Waiting).IsEqualTo(0);
  }

  [Test]
  [Timeout(30000)]
  public async Task WithNoSignalBus_AnIdleInstance_StillAsksOnTheShortIntervalAsync(CancellationToken cancellationToken) {
    // Nothing would ring it: a host with no signal bus keeps the prompt acknowledgement it had.
    var coordinator = new SwitchableCoordinator();
    var time = new FakeTimeProvider();
    var passes = new PassRecorder();
    var worker = _worker(coordinator, time, signals: NullSignalBus.Instance, backstop: _backstop);
    worker.PassCompleted += passes.Record;

    await worker.StartAsync(cancellationToken);
    await passes.WaitForAsync(1, cancellationToken);
    time.Advance(PartitionHandoverWorker.Interval);
    await passes.WaitForAsync(2, cancellationToken);
    await worker.StopAsync(cancellationToken);

    // The two passes the test drove, not every pass up to the stop: the loop may wake again before the stop lands.
    await Assert.That(passes.Triggers.Take(2)).IsEquivalentTo([PartitionHandoverTrigger.Start, PartitionHandoverTrigger.Interval]);
  }

  [Test]
  [Timeout(30000)]
  public async Task AFailedPass_IsReportedAndRetriedOnTheShortInterval_EvenWithASignalBusAsync(CancellationToken cancellationToken) {
    var coordinator = new ScriptedCoordinator();
    var time = new FakeTimeProvider();
    var passes = new PassRecorder();
    var worker = _worker(coordinator, time, signals: new SignalBus([], []), backstop: _backstop);
    worker.PassCompleted += passes.Record;

    await worker.StartAsync(cancellationToken);
    await passes.WaitForAsync(1, cancellationToken);
    time.Advance(PartitionHandoverWorker.Interval);
    await passes.WaitForAsync(2, cancellationToken);
    await worker.StopAsync(cancellationToken);

    var failed = passes.All[0];
    await Assert.That(failed.Failure).IsTypeOf<InvalidOperationException>().Because("the pass-completed event carries the failure");
    await Assert.That(failed.Flipped).IsEmpty();
    var retried = passes.All[1];
    await Assert.That(retried.Trigger).IsEqualTo(PartitionHandoverTrigger.Interval)
      .Because("a failed pass may have left a handover unacknowledged, so it is retried on the short interval");
    await Assert.That(retried.Flipped).IsEquivalentTo([3]);
  }

  [Test]
  [Timeout(30000)]
  public async Task AHandlerOfThePassCompletedEventThatThrows_NeverStopsTheWorkerAsync(CancellationToken cancellationToken) {
    var coordinator = new SwitchableCoordinator();
    var time = new FakeTimeProvider();
    var passes = new PassRecorder();
    var worker = _worker(coordinator, time);
    worker.PassCompleted += _ => throw new InvalidOperationException("a monitoring handler failed");
    var asks = new AsksAtEachPass(coordinator);
    worker.PassCompleted += asks.Record;
    worker.PassCompleted += passes.Record;

    await worker.StartAsync(cancellationToken);
    await passes.WaitForAsync(1, cancellationToken);
    time.Advance(PartitionHandoverWorker.Interval);
    await passes.WaitForAsync(2, cancellationToken);
    await worker.StopAsync(cancellationToken);

    // Read at the second pass, not after the stop: the loop may wake again before the stop lands, and that is not what
    // this test is about.
    await Assert.That(asks.Take(2)).IsEquivalentTo([1, 2])
      .Because("the loop carried on past the handler that threw: the pass after it asked the database again");
    await Assert.That(passes.Triggers.Take(2)).IsEquivalentTo([PartitionHandoverTrigger.Start, PartitionHandoverTrigger.Interval]);
  }

  [Test]
  [Timeout(30000)]
  public async Task AHandlerRemovedFromThePassCompletedEvent_IsNoLongerToldAsync(CancellationToken cancellationToken) {
    var coordinator = new SwitchableCoordinator();
    var time = new FakeTimeProvider();
    var removed = new PassRecorder();
    var kept = new PassRecorder();
    var worker = _worker(coordinator, time);
    worker.PassCompleted += removed.Record;
    worker.PassCompleted += kept.Record;

    await worker.StartAsync(cancellationToken);
    await removed.WaitForAsync(1, cancellationToken);
    await kept.WaitForAsync(1, cancellationToken);
    worker.PassCompleted -= removed.Record;
    time.Advance(PartitionHandoverWorker.Interval);
    await kept.WaitForAsync(2, cancellationToken);
    await worker.StopAsync(cancellationToken);

    await Assert.That(removed.All).Count().IsEqualTo(1).Because("a handler taken off the event hears no later pass");
  }

  [Test]
  public async Task ABackstopThatIsNotPositive_IsRefusedAsync() {
    await Assert.That(() => _worker(new SwitchableCoordinator(), new FakeTimeProvider(), backstop: TimeSpan.Zero))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  [Timeout(30000)]
  public async Task Leaving_HandsOverUntilNothingIsOwned_ThenReturnsAsync(CancellationToken cancellationToken) {
    var coordinator = new ScriptedCoordinator { FailFirstAsk = false };
    coordinator.Statuses.Enqueue(new PartitionLeaveStatus(1, 1));
    coordinator.Statuses.Enqueue(new PartitionLeaveStatus(0, 1));
    var time = new FakeTimeProvider();
    var worker = _worker(coordinator, time);
    var passes = new PassRecorder();
    worker.PassCompleted += passes.Record;

    var leaving = worker.ReleaseHeldWorkAsync(cancellationToken);
    var acknowledged = await coordinator.Acknowledged.WaitAsync(cancellationToken);
    time.Advance(PartitionHandoverWorker.Interval);
    await leaving.WaitAsync(cancellationToken);

    await Assert.That(acknowledged).Count().IsEqualTo(1).Because("a stopping instance hands its partitions over before it deregisters");
    await Assert.That(coordinator.StatusReads).IsEqualTo(2);
    await Assert.That(passes.Triggers).IsEquivalentTo([PartitionHandoverTrigger.Leave])
      .Because("a leave's passes are reported too, so a monitor sees the partitions it moved on the way out");
  }

  [Test]
  public async Task Leaving_BeforeTheHeartbeatsStartPoint_AsksTheDatabaseNothingAsync() {
    var coordinator = new ScriptedCoordinator { FailFirstAsk = false };
    var stages = new Stages(reached: false);
    var worker = _worker(coordinator, new FakeTimeProvider(), stages: stages);

    await worker.ReleaseHeldWorkAsync(CancellationToken.None);

    await Assert.That(coordinator.StatusReads).IsEqualTo(0)
      .Because("an instance stopped before it was ever live was never given a partition, and its database may not be ready");
    await Assert.That(stages.Asked).IsEqualTo(HeartbeatWorker.StartsAt);
  }

  [Test]
  public async Task Leaving_PastTheHeartbeatsStartPoint_ReadsWhatItOwnsAsync() {
    var coordinator = new ScriptedCoordinator { FailFirstAsk = false };
    coordinator.Statuses.Enqueue(new PartitionLeaveStatus(0, 1));
    var worker = _worker(coordinator, new FakeTimeProvider(), stages: new Stages(reached: true));

    await worker.ReleaseHeldWorkAsync(CancellationToken.None);

    await Assert.That(coordinator.StatusReads).IsEqualTo(1);
  }

  [Test]
  public async Task Leaving_WithNoOtherLiveInstance_ReturnsAtOnceAsync() {
    var coordinator = new ScriptedCoordinator { FailFirstAsk = false };
    coordinator.Statuses.Enqueue(new PartitionLeaveStatus(10_000, 0));
    var worker = _worker(coordinator, new FakeTimeProvider());

    await worker.ReleaseHeldWorkAsync(CancellationToken.None);

    await Assert.That(coordinator.Asks).IsEqualTo(0).Because("nobody could take the partitions, so there is nothing to wait for");
  }

  [Test]
  [Timeout(30000)]
  public async Task Leaving_GivesUpAfterTheHandoverDeadline_AndAStopEndsTheWaitAsync(CancellationToken cancellationToken) {
    var coordinator = new ScriptedCoordinator { FailFirstAsk = false, HandOverNothing = true };
    coordinator.Statuses.Enqueue(new PartitionLeaveStatus(3, 1));
    var time = new FakeTimeProvider();
    var worker = _worker(coordinator, time, leaveBudget: PartitionHandoverWorker.Interval);

    var leaving = worker.ReleaseHeldWorkAsync(cancellationToken);
    await coordinator.FirstAsked.WaitAsync(cancellationToken);
    time.Advance(PartitionHandoverWorker.Interval);
    await leaving.WaitAsync(cancellationToken);
    using var stopped = new CancellationTokenSource();
    var second = worker.ReleaseHeldWorkAsync(stopped.Token);
    await coordinator.SecondAsked.WaitAsync(cancellationToken);
    await stopped.CancelAsync();
    await second.WaitAsync(cancellationToken);

    await Assert.That(coordinator.Asks).IsEqualTo(3).Because("the first leave gave up after its budget; the second ended at the stop");
  }

  [Test]
  public async Task TheWorker_RefusesMissingCollaboratorsAsync() {
    var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    await Assert.That(() => new PartitionHandoverWorker(null!, new Instance(), new PartitionTenures(), [], NullLogger<PartitionHandoverWorker>.Instance))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new PartitionHandoverWorker(scopes, null!, new PartitionTenures(), [], NullLogger<PartitionHandoverWorker>.Instance))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new PartitionHandoverWorker(scopes, new Instance(), null!, [], NullLogger<PartitionHandoverWorker>.Instance))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new PartitionHandoverWorker(scopes, new Instance(), new PartitionTenures(), null!, NullLogger<PartitionHandoverWorker>.Instance))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new PartitionHandoverWorker(scopes, new Instance(), new PartitionTenures(), [], null!))
      .Throws<ArgumentNullException>();
  }

  private static PartitionHandoverWorker _worker(
      IWorkCoordinator coordinator, FakeTimeProvider time, TimeSpan? leaveBudget = null, IStartupStageGate? stages = null,
      ISignalBus? signals = null, TimeSpan? backstop = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    return new PartitionHandoverWorker(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new Instance(), new PartitionTenures(), [],
      NullLogger<PartitionHandoverWorker>.Instance,
      new PartitionHandoverWorkerSettings {
        Time = time,
        LeaveBudget = leaveBudget,
        Stages = stages,
        Signals = signals,
        Backstop = backstop,
      });
  }

  /// <summary>Records every pass the worker reports, and lets a test wait for the n-th.</summary>
  private sealed class PassRecorder {
    private readonly Lock _gate = new();
    private readonly List<PartitionHandoverPass> _passes = [];
    private readonly List<(int Count, TaskCompletionSource Reached)> _waits = [];

    public IReadOnlyList<PartitionHandoverPass> All {
      get {
        lock (_gate) {
          return [.. _passes];
        }
      }
    }

    public IReadOnlyList<PartitionHandoverTrigger> Triggers => [.. All.Select(p => p.Trigger)];

    public void Record(PartitionHandoverPass pass) {
      lock (_gate) {
        _passes.Add(pass);
        foreach (var (_, reached) in _waits.Where(w => w.Count <= _passes.Count)) {
          reached.TrySetResult();
        }
      }
    }

    public Task WaitForAsync(int count, CancellationToken cancellationToken) {
      lock (_gate) {
        if (_passes.Count >= count) {
          return Task.CompletedTask;
        }
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waits.Add((count, reached));
        return reached.Task.WaitAsync(cancellationToken);
      }
    }
  }

  /// <summary>
  /// The database calls made by the end of each pass, read as the pass is reported: the pass-completed event is raised
  /// after the pass's one call and before the loop waits again, so the n-th entry is the calls up to the n-th pass
  /// exactly, whatever the loop does after it.
  /// </summary>
  private sealed class AsksAtEachPass(SwitchableCoordinator coordinator) {
    private readonly Lock _gate = new();
    private readonly List<int> _asks = [];

    public void Record(PartitionHandoverPass pass) {
      lock (_gate) {
        _asks.Add(coordinator.Asks);
      }
    }

    public IReadOnlyList<int> Take(int count) {
      lock (_gate) {
        return [.. _asks.Take(count)];
      }
    }
  }

  /// <summary>A database with nothing handing over until the test hands a partition over.</summary>
  private sealed class SwitchableCoordinator : IWorkCoordinator {
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<IReadOnlyList<PartitionHandover>> _acknowledged =
      new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlyList<PartitionHandover> _handingOver = [];
    private int _asks;
    public int Asks => Volatile.Read(ref _asks);
    public Task<IReadOnlyList<PartitionHandover>> Acknowledged => _acknowledged.Task;

    public void HandOver(PartitionHandover handover) {
      lock (_gate) {
        _handingOver = [handover];
      }
    }

    public Task<IReadOnlyList<PartitionHandover>> GetPartitionsHandingOverAsync(Guid instanceId, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _asks);
      lock (_gate) {
        return Task.FromResult(_handingOver);
      }
    }

    public Task<IReadOnlyList<int>> AcknowledgeHandoverAsync(
        Guid instanceId, IReadOnlyList<PartitionHandover> handovers, CancellationToken cancellationToken = default) {
      lock (_gate) {
        _handingOver = [];
      }
      _acknowledged.TrySetResult(handovers);
      return Task.FromResult<IReadOnlyList<int>>([.. handovers.Select(h => h.Partition)]);
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class Stages(bool reached) : IStartupStageGate {
    public StartupStage? Asked { get; private set; }
    public bool HasReached(StartupStage stage) {
      Asked = stage;
      return reached;
    }
    public Task WaitForAsync(StartupStage stage, CancellationToken cancellationToken) => Task.CompletedTask;
  }

  private sealed class Instance : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.Empty;
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = "test", HostName = "test-host", ProcessId = 1 };
  }

  /// <summary>A database whose first acknowledgement leaves one partition handing over, as a writer holding it would.</summary>
  private sealed class PartialCoordinator(IEnumerable<int> handingOver) : IWorkCoordinator {
    private readonly HashSet<int> _handingOver = [.. handingOver];
    private readonly TaskCompletionSource _firstAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _nothingLeft = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int? HeldOnFirstAsk { get; init; }
    public List<int[]> Asked { get; } = [];
    public Task FirstAcknowledged => _firstAcknowledged.Task;
    public Task NothingLeft => _nothingLeft.Task;

    public Task<IReadOnlyList<PartitionHandover>> GetPartitionsHandingOverAsync(Guid instanceId, CancellationToken cancellationToken = default) {
      lock (_handingOver) {
        return Task.FromResult<IReadOnlyList<PartitionHandover>>(
          [.. _handingOver.Order().Select(p => new PartitionHandover(p, 1, Guid.Empty))]);
      }
    }

    public Task<IReadOnlyList<int>> AcknowledgeHandoverAsync(
        Guid instanceId, IReadOnlyList<PartitionHandover> handovers, CancellationToken cancellationToken = default) {
      lock (_handingOver) {
        var first = Asked.Count == 0;
        Asked.Add([.. handovers.Select(h => h.Partition)]);
        var flipped = handovers.Select(h => h.Partition).Where(p => !(first && p == HeldOnFirstAsk)).ToList();
        _handingOver.ExceptWith(flipped);
        if (first) {
          _firstAcknowledged.TrySetResult();
        }
        if (_handingOver.Count == 0) {
          _nothingLeft.TrySetResult();
        }
        return Task.FromResult<IReadOnlyList<int>>(flipped);
      }
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class ScriptedCoordinator : IWorkCoordinator {
    private int _asks;
    private int _statusReads;
    private PartitionLeaveStatus _last;
    private readonly TaskCompletionSource _firstAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _secondAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool FailFirstAsk { get; init; } = true;
    public bool HandOverNothing { get; init; }
    public Queue<PartitionLeaveStatus> Statuses { get; } = new();
    public int Asks => Volatile.Read(ref _asks);
    public int StatusReads => Volatile.Read(ref _statusReads);
    public Task SecondAsked => _secondAsked.Task;

    public Task<PartitionLeaveStatus> GetLeaveStatusAsync(Guid instanceId, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _statusReads);
      _last = Statuses.Count > 0 ? Statuses.Dequeue() : _last;
      return Task.FromResult(_last);
    }
    private readonly TaskCompletionSource<IReadOnlyList<PartitionHandover>> _acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task FirstAsked => _firstAsked.Task;
    public Task<IReadOnlyList<PartitionHandover>> Acknowledged => _acknowledged.Task;

    public Task<IReadOnlyList<PartitionHandover>> GetPartitionsHandingOverAsync(Guid instanceId, CancellationToken cancellationToken = default) {
      var ask = Interlocked.Increment(ref _asks);
      if (ask == 1) {
        _firstAsked.TrySetResult();
        if (FailFirstAsk) {
          throw new InvalidOperationException("the database is unavailable");
        }
      }
      if (ask == 3) {
        _secondAsked.TrySetResult();
      }
      return Task.FromResult<IReadOnlyList<PartitionHandover>>(HandOverNothing ? [] : [new PartitionHandover(3, 5, Guid.Empty)]);
    }

    public Task<IReadOnlyList<int>> AcknowledgeHandoverAsync(
        Guid instanceId, IReadOnlyList<PartitionHandover> handovers, CancellationToken cancellationToken = default) {
      _acknowledged.TrySetResult(handovers);
      return Task.FromResult<IReadOnlyList<int>>([.. handovers.Select(h => h.Partition)]);
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }
}
