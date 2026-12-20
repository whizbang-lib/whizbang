// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3194: ClaimWorker passes currently in-flight drain streams (and in-flight inbox channel streams) to
/// <see cref="ClaimWorkRequest"/> so <c>claim_work</c> skips re-offering work whose drain/rewind/dispatch is
/// already actively in flight on this instance. Stale markers age out via <see cref="TimeProvider"/> so a hung
/// task never permanently hides a stream, and sustained repeats still emit a detailed diagnostic warning.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorker.cs</code-under-test>
[NotInParallel(Order = 109)]
[Category("Workers")]
public class ClaimWorkerInFlightReofferTests {
  [Test]
  [Timeout(30000)]
  public async Task LongRunningPerspectiveDrain_PassesInFlightPerspectiveStream_AndPreventsRepeatCyclesAsync(CancellationToken testToken) {
    var streamA = TrackedGuid.New().Value;
    var logger = new CapturingClaimLogger();
    var perspectiveDrain = new PerspectiveDrainChannel();
    var coord = new InFlightFilteringCoordinator(streamA);

    using var worker = _createWorker(coord, logger, perspectiveDrain: perspectiveDrain);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    await worker.StartAsync(cts.Token);

    // Wait for first claim (returns streamA) and then simulate PerspectiveWorker holding streamA in flight
    await coord.FirstClaimCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), testToken);
    perspectiveDrain.MarkDraining(streamA);
    perspectiveDrain.SetActivePerspective(streamA, "OrderSummaryPerspective");

    var waitCalls = coord.WaitForCalls(3);
    await waitCalls.WaitAsync(TimeSpan.FromSeconds(5), testToken);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var postMarkRequests = coord.Requests.Where(r => r.InFlightPerspectiveStreams?.Contains(streamA) ?? false).ToList();
    await Assert.That(postMarkRequests.Count).IsGreaterThanOrEqualTo(3)
      .Because("ClaimWorker must tell claim_work which perspective streams are actively draining in flight");
    await Assert.That(logger.Warnings.Where(w => w.EventId is 92 or 94)).IsEmpty()
      .Because("when claim_work skips the in-flight stream, the claim loop has no repeat streak");
  }

  [Test]
  [Timeout(30000)]
  public async Task InboxAndOutboxInFlightStreams_ArePassedToCoordinatorAsync(CancellationToken testToken) {
    var inboxDrainStream = TrackedGuid.New().Value;
    var inboxQueuedStream = TrackedGuid.New().Value;
    var outboxDrainStream = TrackedGuid.New().Value;

    var inboxChannel = new InboxChannelWriter();
    await inboxChannel.WriteAsync(new InboxWork {
      MessageId = TrackedGuid.New().Value,
      HandlerName = "TestHandler",
      MessageType = "Contracts.OrderPlaced, Contracts",
      Envelope = new MessageEnvelope<System.Text.Json.JsonElement> {
        MessageId = MessageId.New(),
        Payload = System.Text.Json.JsonElement.Parse("{}"),
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            ServiceInstance = new ServiceInstanceInfo {
              ServiceName = "test",
              InstanceId = Guid.Empty,
              HostName = "test-host",
              ProcessId = 1,
            },
            Timestamp = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
          },
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      },
      StreamId = inboxQueuedStream,
    }, testToken);

    var inboxDrain = new InboxDrainChannel();
    inboxDrain.MarkDraining(inboxDrainStream);
    var outboxDrain = new OutboxDrainChannel();
    outboxDrain.MarkDraining(outboxDrainStream);

    var coord = new InFlightFilteringCoordinator(Guid.Empty);
    using var worker = _createWorker(
      coord,
      NullLogger<ClaimWorker>.Instance,
      inboxChannel: inboxChannel,
      perspectiveDrain: null,
      outboxDrain: outboxDrain,
      inboxDrain: inboxDrain);

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    await worker.StartAsync(cts.Token);
    await coord.FirstClaimCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), testToken);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var req = coord.Requests[0];
    await Assert.That(req.InFlightInboxStreams ?? []).Contains(inboxDrainStream)
      .And.Contains(inboxQueuedStream);
    await Assert.That(req.InFlightOutboxStreams ?? []).Contains(outboxDrainStream);
  }

  [Test]
  public async Task ExpiredInFlightMarker_AgesOut_SoHungWorkCanBeReofferedAsync() {
    var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    var maxAge = TimeSpan.FromSeconds(600);
    var streamP = TrackedGuid.New().Value;
    var streamI = TrackedGuid.New().Value;
    var streamO = TrackedGuid.New().Value;

    var pDrain = new PerspectiveDrainChannel(clock, maxAge);
    var iDrain = new InboxDrainChannel(clock, maxAge);
    var oDrain = new OutboxDrainChannel(clock, maxAge);
    pDrain.MarkDraining(streamP);
    iDrain.MarkDraining(streamI);
    oDrain.MarkDraining(streamO);

    await Assert.That(pDrain.IsInFlight(streamP)).IsTrue();
    await Assert.That(iDrain.IsInFlight(streamI)).IsTrue();
    await Assert.That(oDrain.IsInFlight(streamO)).IsTrue();

    clock.Advance(maxAge + TimeSpan.FromSeconds(1));

    await Assert.That(pDrain.IsInFlight(streamP)).IsFalse();
    await Assert.That(pDrain.InFlightStreams).IsEmpty();
    await Assert.That(iDrain.IsInFlight(streamI)).IsFalse();
    await Assert.That(iDrain.InFlightStreams).IsEmpty();
    await Assert.That(oDrain.IsInFlight(streamO)).IsFalse();
    await Assert.That(oDrain.InFlightStreams).IsEmpty();
  }

  [Test]
  [Timeout(30000)]
  public async Task RepeatedNonInFlightPerspectiveStream_LogsDetailedClaimStalledWarningAsync(CancellationToken testToken) {
    var stalledStream = TrackedGuid.New().Value;
    var clock = new ArmedTimerClock();
    var logger = new CapturingClaimLogger();
    var pDrain = new PerspectiveDrainChannel(clock);
    // Perspective is recorded as active for stalledStream while stalledStream itself keeps returning from coordinator
    // without being marked draining (e.g. Coordinator ignores in-flight or stream stalls before drain).
    pDrain.SetActivePerspective(stalledStream, "InventoryViewPerspective");
    var coord = new AlwaysRepeatingPerspectiveCoordinator(stalledStream);

    using var worker = _createWorker(coord, logger, perspectiveDrain: pDrain, timeProvider: clock);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    await worker.StartAsync(cts.Token);

    // #3218: every wait of the loop is on the clock, which runs each one out as it is armed, until the warning is
    // logged: the test waits on the warning itself, never on time.
    await clock.AdvancePastEachTimerUntilAsync(logger.TargetWarningLogged.Task, testToken);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    var warning = logger.Warnings.First(w => w.EventId is 92 or 94).Message;
    await Assert.That(warning).Contains(stalledStream.ToString())
      .And.Contains("perspective=1")
      .And.Contains("InventoryViewPerspective");
  }

  /// <summary>
  /// #3218: a claim that comes back empty only because every stream the instance holds is in flight is not an idle
  /// service. The next claim, which offers the stream again once its drain ends, finds no new work, so it is no
  /// discovery a doorbell should have announced, and is not recorded as a missed doorbell.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task AHeldStreamOfferedAgainAfterItsDrain_IsNotAMissedDoorbellAsync(CancellationToken testToken) {
    var stream = TrackedGuid.New().Value;
    var clock = new ArmedTimerClock();
    var pDrain = new PerspectiveDrainChannel(clock);
    var liveness = new SignalBusLivenessState();
    var coord = new DrainCycleCoordinator(pDrain, stream, freshAfterDrain: null);

    using var worker = _createWorker(
      coord, NullLogger<ClaimWorker>.Instance, perspectiveDrain: pDrain, timeProvider: clock, busLiveness: liveness);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    await worker.StartAsync(cts.Token);
    // The claim after the re-offer begins only once the loop has judged the re-offer.
    await clock.AdvancePastEachTimerUntilAsync(coord.FourthClaim.Task, testToken);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(coord.InFlightOnSecondClaim).IsTrue()
      .Because("precondition: the empty claim was empty because the held stream was in flight");
    await Assert.That(liveness.ConsecutiveMissedDoorbells).IsEqualTo(0)
      .Because("the stream offered after the empty claim was in flight on it, so its return is a re-offer, not work a doorbell missed");
  }

  /// <summary>
  /// #3218: the re-offer of a stream that was in flight is set aside only when it is all the claim found. A stream that
  /// was not in flight on the empty claim is new work found without a doorbell, and is recorded as a miss, as before.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task AStreamNotInFlightOnTheEmptyClaim_FoundWithoutADoorbell_IsStillAMissedDoorbellAsync(CancellationToken testToken) {
    var stream = TrackedGuid.New().Value;
    var fresh = TrackedGuid.New().Value;
    var clock = new ArmedTimerClock();
    var pDrain = new PerspectiveDrainChannel(clock);
    var liveness = new SignalBusLivenessState();
    var coord = new DrainCycleCoordinator(pDrain, stream, freshAfterDrain: fresh);

    using var worker = _createWorker(
      coord, NullLogger<ClaimWorker>.Instance, perspectiveDrain: pDrain, timeProvider: clock, busLiveness: liveness);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    await worker.StartAsync(cts.Token);
    await clock.AdvancePastEachTimerUntilAsync(coord.FourthClaim.Task, testToken);
    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(liveness.ConsecutiveMissedDoorbells).IsEqualTo(1)
      .Because("a stream that was not in flight on the empty claim is work the claim found without a doorbell");
  }

  private static ClaimWorker _createWorker(
      IWorkCoordinator coordinator,
      ILogger<ClaimWorker> logger,
      IInboxChannelWriter? inboxChannel = null,
      IPerspectiveDrainChannel? perspectiveDrain = null,
      IOutboxDrainChannel? outboxDrain = null,
      IInboxDrainChannel? inboxDrain = null,
      TimeProvider? timeProvider = null,
      SignalBusLivenessState? busLiveness = null) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton(coordinator);
    if (timeProvider is not null) {
      services.AddSingleton(timeProvider);
    }
    var sp = services.BuildServiceProvider();

    return new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 15,
        PollingMaxIntervalMilliseconds = 30,
        // No drain linger: inside it a poll-discovered edge is never judged, which would hide what the doorbell tests read.
        NotifyDrainLingerSeconds = 0,
      }),
      logger: logger,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: inboxChannel ?? new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: perspectiveDrain ?? new PerspectiveDrainChannel(),
      outboxDrainChannel: outboxDrain ?? new OutboxDrainChannel(),
      inboxDrainChannel: inboxDrain ?? new InboxDrainChannel(),
      signalingGate: busLiveness is null ? NullNotifySignalingGate.Instance : new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      busLiveness: busLiveness,
      timeProvider: timeProvider);
  }

  /// <summary>A signaling gate that reports NOTIFY healthy, the only state in which a missed doorbell is judged.</summary>
  private sealed class AvailableGate : INotifySignalingGate {
    public bool IsAvailable => true;
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged { add { /* the fake never raises this event */ } remove { /* the fake never raises this event */ } }
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
  }

  /// <summary>
  /// A held stream through one drain: the first claim offers it and its drain starts; the second, told it is in flight,
  /// offers nothing (as <c>claim_work</c> does), and its drain ends during that claim with rows still held; the third
  /// offers it again, with <c>freshAfterDrain</c> beside it when one is given. Later claims offer nothing.
  /// </summary>
  private sealed class DrainCycleCoordinator(IPerspectiveDrainChannel drain, Guid stream, Guid? freshAfterDrain)
      : NoOpWorkCoordinator, IWorkCoordinator {
    private int _calls;
    public bool InFlightOnSecondClaim { get; private set; }
    public TaskCompletionSource FourthClaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public new Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      var call = Interlocked.Increment(ref _calls);
      List<Guid> offered = [];
      if (call == 1) {
        offered.Add(stream);
        drain.MarkDraining(stream);
      } else if (call == 2) {
        InFlightOnSecondClaim = request.InFlightPerspectiveStreams?.Contains(stream) ?? false;
        drain.MarkDrained(stream);
      } else if (call == 3) {
        offered.Add(stream);
        if (freshAfterDrain is { } fresh) {
          offered.Add(fresh);
        }
      } else {
        FourthClaim.TrySetResult();
      }
      return Task.FromResult(new WorkBatch {
        OutboxWork = [],
        InboxWork = [],
        PerspectiveWork = [],
        PerspectiveStreamIds = offered,
      });
    }
  }

  private sealed class StubInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New();
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }

  private sealed class CapturingClaimLogger : ILogger<ClaimWorker> {
    private readonly Lock _lock = new();
    public List<(int EventId, string Message)> Warnings { get; } = [];
    public TaskCompletionSource TargetWarningLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        lock (_lock) {
          Warnings.Add((eventId.Id, formatter(state, exception)));
        }
        if (eventId.Id is 92 or 94) {
          TargetWarningLogged.TrySetResult();
        }
      }
    }
  }

  private sealed class InFlightFilteringCoordinator(Guid perspectiveStream) : NoOpWorkCoordinator, IWorkCoordinator {
    private int _targetCount;
    private TaskCompletionSource? _targetReached;
    public List<ClaimWorkRequest> Requests { get; } = [];
    public TaskCompletionSource FirstClaimCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WaitForCalls(int additionalCalls) {
      lock (Requests) {
        _targetCount = Requests.Count + additionalCalls;
        _targetReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _targetReached.Task;
      }
    }

    public new Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      lock (Requests) {
        Requests.Add(request);
        if (_targetReached is not null && Requests.Count >= _targetCount) {
          _targetReached.TrySetResult();
        }
      }
      var excluded = request.InFlightPerspectiveStreams?.Contains(perspectiveStream) ?? false;
      var perspectiveWork = perspectiveStream == Guid.Empty || excluded
        ? new List<PerspectiveWork>()
        : [
          new PerspectiveWork {
            WorkId = TrackedGuid.New().Value,
            StreamId = perspectiveStream,
            PerspectiveName = "OrderSummaryPerspective",
            LastProcessedEventId = null,
          },
        ];
      FirstClaimCompleted.TrySetResult();
      return Task.FromResult(new WorkBatch {
        OutboxWork = [],
        InboxWork = [],
        PerspectiveWork = perspectiveWork,
        PerspectiveStreamIds = excluded || perspectiveStream == Guid.Empty ? [] : [perspectiveStream],
      });
    }
  }

  private sealed class AlwaysRepeatingPerspectiveCoordinator(Guid stalledStream) : NoOpWorkCoordinator, IWorkCoordinator {
    public new Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch {
        OutboxWork = [],
        InboxWork = [],
        PerspectiveWork = [],
        PerspectiveStreamIds = [stalledStream],
      });
  }
}
