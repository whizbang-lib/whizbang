// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3314: a doorbell whose claim finds its stream in flight is answered when that stream's drain ends.
/// </summary>
/// <remarks>
/// <para>
/// A claim does not re-offer a stream whose drain is in flight on this instance (#3194). The drain in flight may have read
/// the stream before the work the doorbell announced became visible: the fence-clearing stamp of a fenced perspective event
/// is the case that fails, since the drain fetched the event's row while it was still unstamped, found nothing, and ends
/// with nothing to complete. The doorbell's claim passed the stream over, and nothing else wakes the claim loop: outside the
/// drain linger the event waited for the backstop poll, and with no backstop it waited for ever.
/// </para>
/// <para>
/// Every test here runs on a clock that never moves, with the safety-net poll off and no drain linger, so the only thing
/// that can start a claim is a wake: a claim that happens is one the code under test asked for.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorker.cs</code-under-test>
[Category("Workers")]
public class ClaimWorkerDoorbellInFlightTests {
  public enum Lane { Perspective, Outbox, Inbox }

  [Test]
  [Arguments(Lane.Perspective)]
  [Arguments(Lane.Outbox)]
  [Arguments(Lane.Inbox)]
  [Timeout(30000)]
  public async Task ADoorbellWhoseStreamIsInFlight_IsAnsweredWhenTheDrainEndsAsync(Lane lane, CancellationToken testToken) {
    var stream = TrackedGuid.New().Value;
    var channels = new Channels();
    var coord = new InFlightCoordinator(channels, lane, stream);

    using var worker = _createWorker(coord, channels);
    var firstClaimHandled = _firstClaimHandled(worker);
    await worker.StartAsync(testToken);
    await firstClaimHandled.WaitAsync(testToken);
    channels.MarkDraining(lane, stream);

    // The doorbell: its claim is told the stream is in flight and offers nothing, as claim_work does.
    worker.SignalNewWork();
    await coord.Claimed(2).WaitAsync(testToken);
    await Assert.That(coord.InFlightOn(2)).IsTrue()
      .Because("precondition: the doorbell's claim found the stream in flight and passed it over");

    // The drain ends having found nothing new. Nothing else wakes the loop.
    channels.MarkDrained(lane, stream);
    await coord.Claimed(3).WaitAsync(testToken);

    await worker.StopAsync(CancellationToken.None);
    await Assert.That(coord.OfferedOn(3)).IsTrue()
      .Because("the claim after the drain ends offers the stream the doorbell found in flight");
    await Assert.That(worker.DrainEndWakes).IsEqualTo(1)
      .Because("the drain's end is what woke the loop: nothing else can on a clock that never moves");
  }

  [Test]
  [Timeout(30000)]
  public async Task ADrainThatEndsBeforeTheDoorbellsClaimIsJudged_IsStillAnsweredAsync(CancellationToken testToken) {
    var stream = TrackedGuid.New().Value;
    var channels = new Channels();
    // The drain ends inside the doorbell's own claim, after the claim named the stream in flight: the end lands before the
    // loop can have recorded that it owes the stream a claim.
    var coord = new InFlightCoordinator(channels, Lane.Perspective, stream, drainEndsDuringClaim: 2);

    using var worker = _createWorker(coord, channels);
    var firstClaimHandled = _firstClaimHandled(worker);
    await worker.StartAsync(testToken);
    await firstClaimHandled.WaitAsync(testToken);
    channels.MarkDraining(Lane.Perspective, stream);

    worker.SignalNewWork();
    await coord.Claimed(2).WaitAsync(testToken);
    await coord.Claimed(3).WaitAsync(testToken);

    await worker.StopAsync(CancellationToken.None);
    await Assert.That(coord.InFlightOn(2)).IsTrue()
      .Because("precondition: the doorbell's claim was told the stream was in flight");
    await Assert.That(coord.OfferedOn(3)).IsTrue()
      .Because("a drain that ended before the claim was judged still owes the doorbell its claim");
    await Assert.That(worker.DrainEndWakes).IsEqualTo(1)
      .Because("the owed claim is asked for once, by whichever side saw the drain had ended");
  }

  [Test]
  [Timeout(30000)]
  public async Task ADrainEnd_NoDoorbellPassedOver_StartsNoClaimAsync(CancellationToken testToken) {
    var stream = TrackedGuid.New().Value;
    var channels = new Channels();
    var coord = new InFlightCoordinator(channels, Lane.Perspective, stream);

    using var worker = _createWorker(coord, channels);
    var firstClaimHandled = _firstClaimHandled(worker);
    await worker.StartAsync(testToken);
    await firstClaimHandled.WaitAsync(testToken);
    channels.MarkDraining(Lane.Perspective, stream);
    // A drain that ends with no doorbell's claim having passed its stream over owes nothing: no permit is left behind.
    channels.MarkDrained(Lane.Perspective, stream);

    await Assert.That(worker.DrainEndWakes).IsEqualTo(0)
      .Because("a drain end wakes the claim loop only for a doorbell whose claim passed the stream over");
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task ADoorbellOwedTwice_IsAnsweredOnceAsync(CancellationToken testToken) {
    var stream = TrackedGuid.New().Value;
    var channels = new Channels();
    var coord = new InFlightCoordinator(channels, Lane.Perspective, stream);

    using var worker = _createWorker(coord, channels);
    var firstClaimHandled = _firstClaimHandled(worker);
    await worker.StartAsync(testToken);
    await firstClaimHandled.WaitAsync(testToken);
    channels.MarkDraining(Lane.Perspective, stream);

    worker.SignalNewWork();
    await coord.Claimed(2).WaitAsync(testToken);
    channels.MarkDrained(Lane.Perspective, stream);
    await coord.Claimed(3).WaitAsync(testToken);

    // The owed claim has been paid: a later drain of the same stream ends owing nothing.
    channels.MarkDraining(Lane.Perspective, stream);
    channels.MarkDrained(Lane.Perspective, stream);
    await Assert.That(worker.DrainEndWakes).IsEqualTo(1)
      .Because("the owed claim was answered once; the stream's next drain owes none");
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task ADrainWhoseMarkerLapses_AnswersTheDoorbellAsync(CancellationToken testToken) {
    var stream = TrackedGuid.New().Value;
    // The drain lane's own clock, apart from the worker's: a hung drain's marker lapses on it, and the worker's waits
    // never run out.
    var laneClock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));
    var channels = new Channels(new PerspectiveDrainChannel(laneClock, TimeSpan.FromSeconds(10)));
    var coord = new InFlightCoordinator(channels, Lane.Perspective, stream);

    using var worker = _createWorker(coord, channels);
    var firstClaimHandled = _firstClaimHandled(worker);
    await worker.StartAsync(testToken);
    await firstClaimHandled.WaitAsync(testToken);
    channels.MarkDraining(Lane.Perspective, stream);

    worker.SignalNewWork();
    await coord.Claimed(2).WaitAsync(testToken);

    // The drain never ends; its marker lapses, and the next reader of the lane evicts it.
    laneClock.Advance(TimeSpan.FromSeconds(11));
    _ = channels.Perspective.IsInFlight(stream);
    await coord.Claimed(3).WaitAsync(testToken);

    await worker.StopAsync(CancellationToken.None);
    await Assert.That(coord.InFlightOn(2)).IsTrue()
      .Because("precondition: the doorbell's claim found the stream in flight");
    await Assert.That(coord.OfferedOn(3)).IsTrue()
      .Because("a lapsed marker ends the drain as far as the claim is concerned, so the owed claim is asked for");
  }

  [Test]
  public async Task ADrainEnd_OfAStreamThatWasNotInFlight_IsNotReportedAsync() {
    var reported = new List<Guid>();
    var channel = new PerspectiveDrainChannel();
    channel.StreamDrained += reported.Add;
    var drained = TrackedGuid.New().Value;
    var neverMarked = TrackedGuid.New().Value;

    channel.MarkDraining(drained);
    channel.MarkDrained(drained);
    channel.MarkDrained(drained);
    channel.MarkDrained(neverMarked);

    await Assert.That(reported).IsEquivalentTo([drained])
      .Because("only a marker the drain actually cleared is a drain end; clearing nothing reports nothing");
  }

  [Test]
  public async Task AChannelThatKeepsNoMarkers_ReportsNoDrainEndAsync() {
    var reported = new List<Guid>();
    void onDrained(Guid streamId) => reported.Add(streamId);
    var stream = TrackedGuid.New().Value;
    IPerspectiveDrainChannel perspective = new MarkerlessChannel();
    IOutboxDrainChannel outbox = new MarkerlessChannel();
    IInboxDrainChannel inbox = new MarkerlessChannel();

    perspective.StreamDrained += onDrained;
    outbox.StreamDrained += onDrained;
    inbox.StreamDrained += onDrained;
    perspective.MarkDraining(stream);
    perspective.MarkDrained(stream);
    outbox.MarkDraining(stream);
    outbox.MarkDrained(stream);
    inbox.MarkDraining(stream);
    inbox.MarkDrained(stream);
    perspective.StreamDrained -= onDrained;
    outbox.StreamDrained -= onDrained;
    inbox.StreamDrained -= onDrained;

    await Assert.That(reported).IsEmpty()
      .Because("a channel with no in-flight markers has no drain end to report; a doorbell it held waits for the next claim");
  }

  /// <summary>
  /// Completes once the loop has handled its first claim, the one that offers the stream: a doorbell rung before then is
  /// taken by that claim, not by the next one.
  /// </summary>
  private static Task _firstClaimHandled(ClaimWorker worker) {
    var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchClaimed += _ => handled.TrySetResult();
    return handled.Task;
  }

  private static ClaimWorker _createWorker(IWorkCoordinator coordinator, Channels channels) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton(coordinator);
    // A clock that never moves: no timed wait ever runs out, so every claim after the first is one a wake started.
    services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero)));
    var sp = services.BuildServiceProvider();

    return new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        EnableSafetyNetPoll = false,
        NotifyDrainLingerSeconds = 0,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: channels.Perspective,
      outboxDrainChannel: channels.Outbox,
      inboxDrainChannel: channels.Inbox,
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      timeProvider: sp.GetRequiredService<TimeProvider>());
  }

  private sealed class Channels(PerspectiveDrainChannel? perspective = null) {
    public PerspectiveDrainChannel Perspective { get; } = perspective ?? new();
    public OutboxDrainChannel Outbox { get; } = new();
    public InboxDrainChannel Inbox { get; } = new();

    public void MarkDraining(Lane lane, Guid stream) {
      switch (lane) {
        case Lane.Perspective: Perspective.MarkDraining(stream); break;
        case Lane.Outbox: Outbox.MarkDraining(stream); break;
        default: Inbox.MarkDraining(stream); break;
      }
    }

    public void MarkDrained(Lane lane, Guid stream) {
      switch (lane) {
        case Lane.Perspective: Perspective.MarkDrained(stream); break;
        case Lane.Outbox: Outbox.MarkDrained(stream); break;
        default: Inbox.MarkDrained(stream); break;
      }
    }

    public static bool InFlightIn(Lane lane, ClaimWorkRequest request, Guid stream) => lane switch {
      Lane.Perspective => request.InFlightPerspectiveStreams?.Contains(stream) ?? false,
      Lane.Outbox => request.InFlightOutboxStreams?.Contains(stream) ?? false,
      _ => request.InFlightInboxStreams?.Contains(stream) ?? false,
    };
  }

  /// <summary>
  /// Offers the stream on every claim that is not told it is in flight, as <c>claim_work</c> does for a stream this
  /// instance holds, and records, per claim, whether it was in flight.
  /// </summary>
  private sealed class InFlightCoordinator(Channels channels, Lane lane, Guid stream, int? drainEndsDuringClaim = null)
      : NoOpWorkCoordinator, IWorkCoordinator {
    private readonly Lock _lock = new();
    private readonly Dictionary<int, bool> _inFlight = [];
    private readonly Dictionary<int, TaskCompletionSource> _claimed = [];
    private int _calls;

    public Task Claimed(int call) {
      lock (_lock) {
        return _signal(call).Task;
      }
    }

    public bool InFlightOn(int call) {
      lock (_lock) {
        return _inFlight[call];
      }
    }

    public bool OfferedOn(int call) => !InFlightOn(call);

    public new Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      var call = Interlocked.Increment(ref _calls);
      var inFlight = Channels.InFlightIn(lane, request, stream);
      if (drainEndsDuringClaim == call) {
        channels.MarkDrained(lane, stream);
      }
      lock (_lock) {
        _inFlight[call] = inFlight;
      }
      var batch = inFlight ? _empty() : _offering();
      lock (_lock) {
        _signal(call).TrySetResult();
      }
      return Task.FromResult(batch);
    }

    private TaskCompletionSource _signal(int call) {
      if (!_claimed.TryGetValue(call, out var tcs)) {
        tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _claimed[call] = tcs;
      }
      return tcs;
    }

    private static WorkBatch _empty() => new() { OutboxWork = [], InboxWork = [], PerspectiveWork = [] };

    private WorkBatch _offering() => lane switch {
      Lane.Perspective => new() { OutboxWork = [], InboxWork = [], PerspectiveWork = [], PerspectiveStreamIds = [stream] },
      Lane.Outbox => new() { OutboxWork = [], InboxWork = [], PerspectiveWork = [], OutboxStreamIds = [stream] },
      _ => new() { OutboxWork = [], InboxWork = [], PerspectiveWork = [], InboxStreamIds = [stream] },
    };
  }

  /// <summary>A drain channel of every lane that implements only what the interfaces require.</summary>
  private sealed class MarkerlessChannel : IPerspectiveDrainChannel, IOutboxDrainChannel, IInboxDrainChannel {
    private readonly System.Threading.Channels.Channel<Guid> _channel = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
    public System.Threading.Channels.ChannelReader<Guid> Reader => _channel.Reader;
    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      _channel.Writer.WriteAsync(streamId, cancellationToken);
    public bool TryWrite(Guid streamId) => _channel.Writer.TryWrite(streamId);
  }

  private sealed class AvailableGate : INotifySignalingGate {
    public bool IsAvailable => true;
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged { add { /* the fake never raises this event */ } remove { /* the fake never raises this event */ } }
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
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
}
