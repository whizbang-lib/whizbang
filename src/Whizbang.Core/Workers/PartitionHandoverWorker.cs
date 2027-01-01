// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Async;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Workers;

/// <summary>
/// Something that works or holds streams, and so takes part in handing a partition over (#2557): it says which streams
/// it is working now, and saves what it holds for the streams of a partition about to move.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PartitionHandoverWorkerTests.cs</tests>
public interface IPartitionHandoverParticipant {
  /// <summary>The streams being worked now; a partition is handed over only once none of its streams is.</summary>
  IEnumerable<Guid> StreamsInFlight { get; }

  /// <summary>
  /// Saves what is held for the streams about to move, before the old owner acknowledges: a clean handover saves what
  /// the owner would have saved anyway, so nothing is replayed (design 3.4, step 4).
  /// </summary>
  /// <param name="handsOver">Whether a stream's partition is being handed over now.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes once everything held for those streams is saved.</returns>
  Task SaveForHandoverAsync(Func<Guid, bool> handsOver, CancellationToken cancellationToken);
}

/// <summary>The drain channels as a handover participant: the streams their drains are working; nothing held to save.</summary>
/// <param name="outbox">The outbox drain channel.</param>
/// <param name="inbox">The inbox drain channel.</param>
/// <param name="perspective">The perspective drain channel.</param>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PartitionHandoverWorkerTests.cs:DrainChannels_ReportTheStreamsTheirDrainsAreWorkingAsync</tests>
public sealed class DrainChannelsHandoverParticipant(
    IOutboxDrainChannel outbox, IInboxDrainChannel inbox, IPerspectiveDrainChannel perspective) : IPartitionHandoverParticipant {
  /// <inheritdoc />
  public IEnumerable<Guid> StreamsInFlight => outbox.InFlightStreams.Concat(inbox.InFlightStreams).Concat(perspective.InFlightStreams);

  /// <inheritdoc />
  public Task SaveForHandoverAsync(Func<Guid, bool> handsOver, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The handover worker's optional collaborators (#2557).</summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs</tests>
public sealed record PartitionHandoverWorkerSettings {
  /// <summary>The queued-writes signal, when the worker pipeline registers one; the acknowledgement waits on it.</summary>
  public IQueuedWritesLandedSignal? Landed { get; init; }

  /// <summary>
  /// The startup stages, when registered: an instance that never reached the heartbeat's start point cannot have been
  /// given a partition, so its graceful leave has nothing to hand over and asks the database nothing.
  /// </summary>
  public Whizbang.Core.Startup.IStartupStageGate? Stages { get; init; }

  /// <summary>The clock the interval is waited on; the system clock when null.</summary>
  public TimeProvider? Time { get; init; }

  /// <summary>How long a graceful leave waits for its partitions to move; the handover deadline when null.</summary>
  public TimeSpan? LeaveBudget { get; init; }

  /// <summary>
  /// The signal bus, when the host has one (#2925): the worker asks at once when the assigner publishes
  /// (<see cref="PartitionAssignmentPublishedSignal"/>), the only thing that marks a partition as handing over, and an
  /// idle instance otherwise asks only on <see cref="Backstop"/>. Without one, or with the null default, nothing would
  /// wake it, so it asks every <see cref="PartitionHandoverWorker.Interval"/> as before.
  /// </summary>
  public ISignalBus? Signals { get; init; }

  /// <summary>
  /// How long an idle instance goes between asks when nothing wakes it (#2925), jittered up to a quarter longer; the
  /// assigner's <see cref="PartitionAssignerOptions.HandoverBackstop"/> when null. Must be positive.
  /// </summary>
  public TimeSpan? Backstop { get; init; }
}

/// <summary>What started a pass of the <see cref="PartitionHandoverWorker"/> (#2925).</summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs</tests>
public enum PartitionHandoverTrigger {
  /// <summary>The worker's first pass, as it starts.</summary>
  Start = 0,

  /// <summary>The assigner published an assignment, which may have moved one of this instance's partitions.</summary>
  Signal = 1,

  /// <summary>
  /// The short <see cref="PartitionHandoverWorker.Interval"/>: a handover was still in progress after the last pass, the
  /// last pass failed, or the host has no signal bus to wake the worker.
  /// </summary>
  Interval = 2,

  /// <summary>The slow backstop of an idle instance, for a publish it missed.</summary>
  Backstop = 3,

  /// <summary>A pass of the graceful leave (<see cref="PartitionHandoverWorker.ReleaseHeldWorkAsync"/>).</summary>
  Leave = 4,
}

/// <summary>
/// One completed pass of the <see cref="PartitionHandoverWorker"/> (#2925), as its
/// <see cref="PartitionHandoverWorker.PassCompleted"/> event reports it: what woke it, how many of this instance's
/// partitions were handing over, and which it flipped to their next owners.
/// </summary>
/// <param name="Trigger">What started the pass.</param>
/// <param name="HandingOver">How many of this instance's partitions the database said were handing over; zero when the pass failed.</param>
/// <param name="Flipped">The partitions this pass handed over to their next owners.</param>
/// <param name="Failure">Why the pass failed, or <see langword="null"/>; a failed pass is retried on the short interval.</param>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs:AHandoverPublishedForThisInstance_WakesTheWorker_AndIsAcknowledgedWithoutWaitingForTheBackstopAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs:AFailedPass_IsReportedAndRetriedOnTheShortInterval_EvenWithASignalBusAsync</tests>
public sealed record PartitionHandoverPass(PartitionHandoverTrigger Trigger, int HandingOver, IReadOnlyList<int> Flipped, Exception? Failure) {
  /// <summary>
  /// The partitions still handing over after the pass (work in flight, or a write holding them); asked for again on the
  /// short interval.
  /// </summary>
  public int Waiting => HandingOver - Flipped.Count;
}

/// <summary>
/// The old owner's side of a handover (#2557, design 3.4). It asks which partitions it is handing over when the
/// assigner publishes an assignment, at once, and otherwise only on a slow, jittered backstop (#2925): an idle instance
/// no longer asks the database once a second. While a handover is still in progress, or after a pass that failed, it
/// asks again every <see cref="Interval"/>. For each partition none of whose streams is still being worked, it has every participant save what it holds there, waits
/// for its queued writes to land under the old epoch, and acknowledges, which releases what it has not started and flips
/// the partition to its next owner at a raised epoch. A partition whose batch is still in flight, or that a write holds
/// when the acknowledgement runs (it flips only what is free, #2577), waits for a later pass;
/// one that never finishes is completed by the assigner at its deadline. Nothing hands over unless the service owns
/// partitions by map. Every pass is reported through <see cref="PassCompleted"/>.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PartitionHandoverWorkerTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs</tests>
/// <param name="scopeFactory">Scopes for the work coordinator.</param>
/// <param name="instance">This instance.</param>
/// <param name="tenures">The tenure ledger, which says each claimed stream's partition.</param>
/// <param name="participants">
/// Everything that works or holds streams, enumerated afresh on each pass, so a participant is resolved only once a
/// handover needs it.
/// </param>
/// <param name="logger">The logger.</param>
/// <param name="settings">The optional collaborators.</param>
public sealed partial class PartitionHandoverWorker(
    IServiceScopeFactory scopeFactory,
    IServiceInstanceProvider instance,
    PartitionTenures tenures,
    IEnumerable<IPartitionHandoverParticipant> participants,
    ILogger<PartitionHandoverWorker> logger,
    PartitionHandoverWorkerSettings? settings = null) : BackgroundService, Whizbang.Core.RunControl.IReleasesHeldWork {
  /// <summary>
  /// How soon the worker asks again while a handover is still in progress, after a pass that failed, and after every
  /// pass when the host has no signal bus; also the graceful leave's cadence.
  /// </summary>
  public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

  /// <summary>The most an idle wait adds to the backstop, as a share of it, so the fleet's backstops do not line up.</summary>
  public const double BACKSTOP_JITTER = 0.25;

  private readonly IServiceScopeFactory _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
  private readonly IServiceInstanceProvider _instance = instance ?? throw new ArgumentNullException(nameof(instance));
  private readonly PartitionTenures _tenures = tenures ?? throw new ArgumentNullException(nameof(tenures));
  private readonly IEnumerable<IPartitionHandoverParticipant> _participants =
    participants ?? throw new ArgumentNullException(nameof(participants));
  private readonly IQueuedWritesLandedSignal? _landed = settings?.Landed;
  private readonly Whizbang.Core.Startup.IStartupStageGate? _stages = settings?.Stages;
  private readonly ILogger<PartitionHandoverWorker> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  private readonly TimeProvider _time = settings?.Time ?? TimeProvider.System;
  private readonly TimeSpan _leaveBudget = settings?.LeaveBudget ?? new PartitionAssignerOptions().HandoverDeadline;
  // Null when nothing could ring it: the null default publishes nothing and its subscriptions never fire.
  private readonly ISignalBus? _signals = settings?.Signals is { IsConfigured: true } bus ? bus : null;
  private readonly TimeSpan _backstop = _positive(settings?.Backstop ?? new PartitionAssignerOptions().HandoverBackstop);
  private readonly WakeSignal _published = new();

  /// <summary>
  /// Raised after every pass, the hosted loop's and the graceful leave's, with what woke it and what it handed over (#2925).
  /// For monitoring: a handler runs on the worker's loop, so it must be quick, and one that throws is logged and never
  /// stops the worker or the handlers after it. In the hosted loop it is raised once the next wait's clock is set, so a
  /// test driving a fake clock can advance it as soon as the pass is reported.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs:AnIdleInstance_AsksForItsHandoversAtMostOncePerBackstopInterval_AndThenOnTheBackstopAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs:AHandlerOfThePassCompletedEventThatThrows_NeverStopsTheWorkerAsync</tests>
  public event Action<PartitionHandoverPass>? PassCompleted {
    add {
      lock (_handlersGate) {
        _passCompleted += value;
      }
    }
    remove {
      lock (_handlersGate) {
        _passCompleted -= value;
      }
    }
  }

  private readonly Lock _handlersGate = new();
  private Action<PartitionHandoverPass>? _passCompleted;

  /// <summary>
  /// Graceful leave (#2557, design 3.3): a stopping instance hands over every partition it owns before it deregisters.
  /// The run control calls this once the instance is draining (so the assigner gives it no partition) and has finished
  /// the work in hand. Each interval it hands over what the assigner has moved, until it owns nothing; it returns at
  /// once when no other live instance could take its partitions, and gives up after the handover deadline, past which
  /// the assigner completes the moves itself.
  /// </summary>
  /// <param name="cancellationToken">The host's stop budget.</param>
  /// <returns>A task that completes once nothing is owned, or the wait is over; at once before the heartbeat's start point.</returns>
  /// <docs>fundamentals/work-coordinator/partition-assignment#graceful-leave</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs</tests>
  public async Task ReleaseHeldWorkAsync(CancellationToken cancellationToken) {
    if (_stages?.HasReached(HeartbeatWorker.StartsAt) == false) {
      // Never live to the assigner, so never given a partition: a stop before then has nothing to hand over.
      return;
    }
    using var timer = new PeriodicTimer(Interval, _time);
    var started = _time.GetTimestamp();
    while (true) {
      PartitionLeaveStatus status;
      await using (var scope = _scopeFactory.CreateAsyncScope()) {
        var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
        status = await coordinator.GetLeaveStatusAsync(_instance.InstanceId, cancellationToken).ConfigureAwait(false);
      }
      if (status.Owned == 0 || status.OtherLiveCandidates == 0) {
        LogLeft(_logger, status.Owned);
        return;
      }
      var (handingOver, flipped) = await _handOverAsync(cancellationToken).ConfigureAwait(false);
      _report(new PartitionHandoverPass(PartitionHandoverTrigger.Leave, handingOver, flipped, Failure: null));
      if (_time.GetElapsedTime(started) >= _leaveBudget) {
        LogLeaveGaveUp(_logger, status.Owned, _leaveBudget);
        return;
      }
      if (!await _nextTickAsync(timer, cancellationToken).ConfigureAwait(false)) {
        return;
      }
    }
  }

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    // #2925: subscribed before the first pass, so a publish that lands while it runs wakes the next one.
    using var subscription = _signals?.Subscribe<PartitionAssignmentPublishedSignal>(_onPublished);
    using var wakes = new WakeSet(_time, stoppingToken);
    _ = wakes.Add(_published);
    var trigger = PartitionHandoverTrigger.Start;
    while (true) {
      // The short interval starts before the pass, so a tick that comes due while the pass runs is never missed.
      wakes.StartTimeout(Interval);
      var pass = await _passAsync(trigger, stoppingToken).ConfigureAwait(false);
      // Nothing left handing over: only a publish can move one of this instance's partitions, and it rings the bus, so
      // the instance waits for it, with the backstop for one it missed. Anything else asks again on the short interval.
      var idle = pass is { Failure: null, Waiting: 0 } && _signals is not null;
      if (idle) {
        wakes.StartTimeout(_jittered(_backstop));
      }
      _report(pass);
      var wake = await wakes.WaitAsync().ConfigureAwait(false);
      if (wake.IsStopped) {
        return;
      }
      if (!wake.IsTimeout) {
        trigger = PartitionHandoverTrigger.Signal;
      } else if (idle) {
        trigger = PartitionHandoverTrigger.Backstop;
      } else {
        trigger = PartitionHandoverTrigger.Interval;
      }
    }
  }

  private ValueTask _onPublished(PartitionAssignmentPublishedSignal published) {
    _published.Set();
    return ValueTask.CompletedTask;
  }

  // One pass of the hosted loop: a failure is reported and retried on the short interval, never stopping the host; past
  // its deadline the assigner completes the handover.
  private async Task<PartitionHandoverPass> _passAsync(PartitionHandoverTrigger trigger, CancellationToken stoppingToken) {
    try {
      var (handingOver, flipped) = await _handOverAsync(stoppingToken).ConfigureAwait(false);
      return new PartitionHandoverPass(trigger, handingOver, flipped, Failure: null);
    } catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested) {
      LogPassFailed(_logger, ex);
      return new PartitionHandoverPass(trigger, HandingOver: 0, Flipped: [], ex);
    }
  }

  // Each handler on its own, so one that throws neither stops the loop nor keeps the pass from the handlers after it.
  private void _report(PartitionHandoverPass pass) {
    Action<PartitionHandoverPass>? handlers;
    lock (_handlersGate) {
      handlers = _passCompleted;
    }
    if (handlers is null) {
      return;
    }
    foreach (var handler in handlers.GetInvocationList().Cast<Action<PartitionHandoverPass>>()) {
      try {
        handler(pass);
      } catch (Exception ex) {
        LogPassHandlerFailed(_logger, ex);
      }
    }
  }

  // Up to a quarter longer, so instances started together do not ask together; never shorter than the backstop.
  private static TimeSpan _jittered(TimeSpan backstop) =>
    backstop + TimeSpan.FromTicks((long)(backstop.Ticks * BACKSTOP_JITTER * Random.Shared.NextDouble()));

  private static TimeSpan _positive(TimeSpan backstop) => backstop > TimeSpan.Zero
    ? backstop
    : throw new ArgumentOutOfRangeException(nameof(backstop), backstop, "The handover backstop must be positive.");

  // False once the host stops.
  private static async Task<bool> _nextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken) {
    try {
      return await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      return false;
    }
  }

  /// <summary>One pass: hands over every partition whose work is done, and returns the partitions flipped.</summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PartitionHandoverWorkerLoopTests.cs:AnAcknowledgementThatFlipsPartOfWhatItNamed_IsReAskedOnTheNextInterval_UntilTheRestMoveAsync</tests>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The partitions this pass flipped to their next owners.</returns>
  public async Task<IReadOnlyList<int>> HandOverAsync(CancellationToken cancellationToken) =>
    (await _handOverAsync(cancellationToken).ConfigureAwait(false)).Flipped;

  // The pass itself: how many partitions were handing over, and which it flipped.
  private async Task<(int HandingOver, IReadOnlyList<int> Flipped)> _handOverAsync(CancellationToken cancellationToken) {
    await using var scope = _scopeFactory.CreateAsyncScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var handingOver = await coordinator.GetPartitionsHandingOverAsync(_instance.InstanceId, cancellationToken).ConfigureAwait(false);
    if (handingOver.Count == 0) {
      return (0, []);
    }
    var present = _participants.ToList();
    var busy = present.SelectMany(p => p.StreamsInFlight).Select(_partitionOf).OfType<int>().ToHashSet();
    var ready = handingOver.Where(h => !busy.Contains(h.Partition)).ToList();
    if (ready.Count == 0) {
      return (handingOver.Count, []);
    }
    var readyPartitions = ready.Select(h => h.Partition).ToHashSet();
    bool handsOver(Guid stream) => _partitionOf(stream) is { } partition && readyPartitions.Contains(partition);
    foreach (var participant in present) {
      await participant.SaveForHandoverAsync(handsOver, cancellationToken).ConfigureAwait(false);
    }
    // The finished batch's completions, and what the participants just saved, land under the old epoch before the
    // flip; written after it, they would be fenced and replayed by the new owner.
    if (_landed is not null) {
      await _landed.WaitForAllLandedAsync(cancellationToken).ConfigureAwait(false);
    }
    // #2577: the acknowledgement flips only what no writer holds at this moment, so it may flip part of what it names;
    // what it did not flip is still handing over and is asked for again on the next pass, until it moves.
    var flipped = await coordinator.AcknowledgeHandoverAsync(_instance.InstanceId, ready, cancellationToken).ConfigureAwait(false);
    // What this instance held there is no longer its to fence by.
    _tenures.ForgetPartitions(flipped);
    LogHandedOver(_logger, flipped.Count, handingOver.Count - flipped.Count);
    return (handingOver.Count, flipped);
  }

  // The ownership table's partition: a row's partition past the table is owned through its remainder.
  private int? _partitionOf(Guid stream) => _tenures.OfStream(stream)?.Partition % 10000;

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Handed over {Flipped} partition(s) to their next owners; {Waiting} still to move (work in flight or a write holding them), asked again next pass")]
  private static partial void LogHandedOver(ILogger logger, int flipped, int waiting);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Leaving: {Owned} partition(s) still owned and nothing more to hand over; deregistering")]
  private static partial void LogLeft(ILogger logger, int owned);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Leaving: {Owned} partition(s) still owned after {Budget}; deregistering, and the assigner completes their moves")]
  private static partial void LogLeaveGaveUp(ILogger logger, int owned, TimeSpan budget);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "A partition handover pass failed; the next pass retries, and past its deadline the assigner completes the handover")]
  private static partial void LogPassFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "A handler of the partition handover worker's PassCompleted event threw; the worker carries on")]
  private static partial void LogPassHandlerFailed(ILogger logger, Exception exception);
}
