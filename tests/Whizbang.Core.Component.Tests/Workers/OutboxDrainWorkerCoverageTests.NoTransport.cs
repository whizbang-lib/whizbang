// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A host with no transport still delivers its schedule occurrences (#3408). Such a host gets the publish strategy that
/// reports itself unconfigured, and the outbox drain used to wait out the life of the process on it. A schedule
/// occurrence with no destination needs no transport: the drain is its only delivery, to this service's receptors. So
/// the drain now runs without a transport for those rows alone. A row that needs a transport is left exactly as it
/// was: not handed to the strategy, not completed, not reported as failed, not dead-lettered, its lease not renewed;
/// and an occurrence behind such a row on its stream waits behind it. The transport is never asked whether it is
/// ready, and <see cref="OutboxDrainWorkerOptions.Enabled"/> still turns the worker off. Every wait here is on the
/// worker's own idle transition after the pass that read the stream.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxLifecycleReach.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#a-host-with-no-transport</docs>
public partial class OutboxDrainWorkerCoverageTests {
  private static readonly TimeSpan _passSignal = TimeSpan.FromSeconds(30);

  [Test]
  public async Task WithNoTransport_AnOccurrenceReachesItsReceptor_AndIsCompleted_OnTheSingleRowPathAsync() {
    var host = new TransportlessHost(NullMessagePublishStrategy.Instance);
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var occurrence = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId, _firedOccurrenceRow(occurrence, streamId));

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(receptor.Received).IsEquivalentTo([occurrence])
      .Because("the drain is the occurrence's only delivery, and it needs no transport");
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([occurrence]).Because("a delivered occurrence is done");
    await Assert.That(host.Failure.All).IsEmpty();
  }

  /// <summary>
  /// The bulk path is reached without a transport only by a strategy that reports both that it is unconfigured and that
  /// it publishes in bulk; the framework's own stand-in does not. It delivers the same way, and the strategy is asked
  /// nothing: not whether it is ready, and not to publish.
  /// </summary>
  [Test]
  public async Task WithNoTransport_AnOccurrenceReachesItsReceptor_AndIsCompleted_OnTheBulkPath_AndTheStrategyIsNeverAskedAsync() {
    var strategy = new RecordingStrategy(configured: false, bulk: true);
    var host = new TransportlessHost(strategy);
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var occurrence = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId, _firedOccurrenceRow(occurrence, streamId));

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(receptor.Received).IsEquivalentTo([occurrence]);
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([occurrence]);
    await Assert.That(host.Failure.All).IsEmpty();
    await Assert.That(strategy.ReadyAsked).IsEqualTo(0).Because("a pass that sends nothing does not wait on a transport's readiness");
    await Assert.That(strategy.Handed).IsEmpty().Because("there is no transport to hand the occurrence to");
  }

  [Test]
  public async Task WithNoTransport_AnUnconfiguredSingleRowStrategy_IsNeverAskedAsync() {
    var strategy = new RecordingStrategy(configured: false, bulk: false);
    var host = new TransportlessHost(strategy);
    var streamId = (Guid)TrackedGuid.New();
    var occurrence = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId, _firedOccurrenceRow(occurrence, streamId));

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(host.Completion.AllIds).IsEquivalentTo([occurrence]).Because("an occurrence with no receptor still completes");
    await Assert.That(strategy.ReadyAsked).IsEqualTo(0);
    await Assert.That(strategy.Handed).IsEmpty();
  }

  /// <summary>
  /// The rows a transportless host cannot deliver: one with a destination, an occurrence that is also sent, and a row
  /// stored for the event store only. Each is past its attempts and the host has a dead-letter store, so a drain that
  /// treated them as its own would move them there; and the stream is offered twice, as the claim re-offers what an
  /// instance holds. Nothing is done to any of them, and each offer costs one read.
  /// </summary>
  [Test]
  public async Task WithNoTransport_ARowThatNeedsATransport_IsLeftExactlyAsItWas_HoweverOftenItIsOfferedAsync() {
    var strategy = new RecordingStrategy(configured: false, bulk: false);
    var deadLetters = new RecordingDeadLetterStore();
    var host = new TransportlessHost(strategy, deadLetters, new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, MaxOutboxAttempts = 1 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var sent = (Guid)TrackedGuid.New();
    var sentOccurrence = (Guid)TrackedGuid.New();
    var storedOnly = (Guid)TrackedGuid.New();
    var controlPlane = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(sent, _row(sent, sent, attempts: 9));
    host.Coordinator.Hold(sentOccurrence, _firedOccurrenceRow(sentOccurrence, sentOccurrence) with { Destination = "coverage-test-topic", Attempts = 9 });
    host.Coordinator.Hold(storedOnly, _row(storedOnly, storedOnly, attempts: 9) with { Destination = null });
    host.Coordinator.Hold(controlPlane, _row(controlPlane, controlPlane, attempts: 9) with { MessageType = _droppedControlPlaneType() });
    Guid[] streams = [sent, sentOccurrence, storedOnly, controlPlane];

    await host.RunAsync(async () => {
      foreach (var streamId in streams) {
        await host.OfferAsync(streamId);
        await host.OfferAsync(streamId);
      }
    });

    await Assert.That(strategy.Handed).IsEmpty().Because("no transport is registered, so nothing is handed to one");
    await Assert.That(strategy.ReadyAsked).IsEqualTo(0);
    await Assert.That(host.Completion.AllIds).IsEmpty().Because("a row that was not sent is not completed, and a control-plane row is not dropped");
    await Assert.That(host.Failure.All).IsEmpty().Because("a failure's report releases the row, and its re-claim charges an attempt");
    await Assert.That(deadLetters.Moved).IsEmpty().Because("a row this host cannot send did not fail to send");
    await Assert.That(host.Coordinator.Renewals).IsEqualTo(0).Because("its lease is left to lapse or be renewed as it always was");
    await Assert.That(host.Coordinator.Continuations).IsEqualTo(0).Because("a stream that delivered nothing has no cursor to continue from");
    await Assert.That(receptor.Attempted).IsEmpty().Because("a row that is not a destinationless occurrence is not the drain's to deliver");
    await Assert.That(host.Coordinator.Fetches).IsEqualTo(streams.Length * 2)
      .Because("each offer of a stream reads it once and stops: no tail fetch, no retry loop");
    await Assert.That(host.Coordinator.Held.Select(r => (r.MessageId, r.Attempts, r.Status)))
      .IsEquivalentTo(streams.Select(id => (id, 9, 1)));
  }

  /// <summary>
  /// Order within a stream is kept: nothing goes out ahead of a row before it. An occurrence behind a row that needs a
  /// transport therefore waits behind it, on a host that will never send that row; an occurrence ahead of one is
  /// delivered, and the row behind it is left. Another stream is not held by either.
  /// </summary>
  [Test]
  public async Task WithNoTransport_AnOccurrenceWaitsBehindARowThatNeedsATransport_AndOneAheadOfItIsDeliveredAsync() {
    var deadLetters = new RecordingDeadLetterStore();
    // A page of one row, so the stream's second row is read by the drain's tail fetch.
    var host = new TransportlessHost(NullMessagePublishStrategy.Instance, deadLetters,
      new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 1, MaxOutboxAttempts = 1 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var blocked = (Guid)TrackedGuid.New();
    var sentFirst = (Guid)TrackedGuid.New();
    var occurrenceBehind = (Guid)TrackedGuid.New();
    var leading = (Guid)TrackedGuid.New();
    var occurrenceAhead = (Guid)TrackedGuid.New();
    var sentBehind = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();
    var otherOccurrence = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(blocked,
      _row(sentFirst, blocked, attempts: 9) with { StreamPosition = 1 },
      _firedOccurrenceRow(occurrenceBehind, blocked) with { StreamPosition = 2 });
    host.Coordinator.Hold(leading,
      _firedOccurrenceRow(occurrenceAhead, leading) with { StreamPosition = 1 },
      _row(sentBehind, leading, attempts: 9) with { StreamPosition = 2 });
    host.Coordinator.Hold(other, _firedOccurrenceRow(otherOccurrence, other));

    await host.RunAsync(async () => {
      await host.OfferAsync(blocked);
      await host.OfferAsync(leading);
      await host.OfferAsync(other);
    });

    await Assert.That(receptor.Attempted).IsEquivalentTo([occurrenceAhead, otherOccurrence])
      .Because("the occurrence behind a row that was not sent waits behind it; the others are delivered");
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([occurrenceAhead, otherOccurrence]);
    await Assert.That(host.Failure.All).IsEmpty();
    await Assert.That(deadLetters.Moved).IsEmpty();
    await Assert.That(host.Coordinator.Held.Select(r => r.MessageId)).IsEquivalentTo([sentFirst, occurrenceBehind, sentBehind]);
  }

  /// <summary>The rows a continuation brings are read by the same rule: the occurrences are delivered, the first row that needs a transport ends the stream's run.</summary>
  [Test]
  public async Task WithNoTransport_ARowAContinuationBrings_IsLeftToo_AndTheStreamIsNotContinuedPastItAsync() {
    var host = new TransportlessHost(NullMessagePublishStrategy.Instance, options:
      new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, ContinueStreamRuns = true, MaxContinuationRounds = 5 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    var sent = (Guid)TrackedGuid.New();
    var third = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId, _firedOccurrenceRow(first, streamId) with { StreamPosition = 1 });
    host.Coordinator.BroughtByContinuation.Enqueue([
      _firedOccurrenceRow(second, streamId) with { StreamPosition = 2 },
      _row(sent, streamId) with { StreamPosition = 3 },
      _firedOccurrenceRow(third, streamId) with { StreamPosition = 4 },
    ]);

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(receptor.Received).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([first, second]);
    await Assert.That(host.Failure.All).IsEmpty();
    await Assert.That(host.Coordinator.Continuations).IsEqualTo(1)
      .Because("the row that needs a transport stopped its stream, so no further round is asked for");
  }

  /// <summary>
  /// The delivery's failure handling is the one a host with a transport has (#3009, #3394, #3398): a receptor that
  /// throws leaves the occurrence uncompleted and reported, and the occurrence behind it on its stream waits.
  /// </summary>
  [Test]
  public async Task WithNoTransport_AReceptorThatThrows_LeavesTheOccurrenceToBeRetried_AndHoldsItsStreamAsync() {
    var host = new TransportlessHost(NullMessagePublishStrategy.Instance);
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var failing = (Guid)TrackedGuid.New();
    var behind = (Guid)TrackedGuid.New();
    var otherStream = (Guid)TrackedGuid.New();
    var otherOccurrence = (Guid)TrackedGuid.New();
    receptor.ThrowFor.Add(failing);
    host.Coordinator.Hold(streamId,
      _firedOccurrenceRow(failing, streamId) with { StreamPosition = 1 },
      _firedOccurrenceRow(behind, streamId) with { StreamPosition = 2 });
    host.Coordinator.Hold(otherStream, _firedOccurrenceRow(otherOccurrence, otherStream));

    await host.RunAsync(async () => {
      await host.OfferAsync(streamId);
      await host.OfferAsync(otherStream);
    });

    await Assert.That(receptor.Attempted).IsEquivalentTo([failing, otherOccurrence]).Because("the occurrence behind the failed one waits for its retry");
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([otherOccurrence]);
    await Assert.That(host.Failure.All.Select(f => f.MessageId)).IsEquivalentTo([failing])
      .Because("the failed delivery is reported, so the occurrence is released and tried again");
  }

  /// <summary>An occurrence past its attempts is dead-lettered as it is on any host: the attempt ladder is the row's, not the transport's.</summary>
  [Test]
  public async Task WithNoTransport_AnOccurrencePastItsAttempts_IsDeadLettered_NotDeliveredAsync() {
    var deadLetters = new RecordingDeadLetterStore();
    var host = new TransportlessHost(NullMessagePublishStrategy.Instance, deadLetters,
      new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, MaxOutboxAttempts = 1 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var spent = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId, _firedOccurrenceRow(spent, streamId) with { Attempts = 9 });

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(deadLetters.Moved).IsEquivalentTo([spent]);
    await Assert.That(receptor.Attempted).IsEmpty();
    await Assert.That(host.Completion.AllIds).IsEmpty();
  }

  /// <summary>
  /// The two publish paths refuse a row that needs a transport on their own, whatever handed it to them: the single-row
  /// path reports it unsent, so its stream stops, and the bulk path passes over it and over what follows it on its stream.
  /// </summary>
  [Test]
  public async Task WithNoTransport_EitherPublishPath_HandedARowThatNeedsATransport_LeavesItAndStopsItsStreamAsync() {
    var single = new RecordingStrategy(configured: false, bulk: false);
    var bulk = new RecordingStrategy(configured: false, bulk: true);
    var singleHost = new TransportlessHost(single);
    var bulkHost = new TransportlessHost(bulk);
    var singleReceptor = singleHost.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var bulkReceptor = bulkHost.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var sent = (Guid)TrackedGuid.New();
    var behind = (Guid)TrackedGuid.New();
    var otherOccurrence = (Guid)TrackedGuid.New();
    // Not an envelope: a row that needs a transport is left before anything of it is read.
    var unreadable = _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()) with { EventData = "not an envelope" };

    var published = await singleHost.Worker.PublishOneAsync(_row(sent, streamId), CancellationToken.None);
    var publishedUnreadable = await singleHost.Worker.PublishOneAsync(unreadable, CancellationToken.None);
    await singleHost.Worker.PublishBulkAsync([_firedOccurrenceRow(behind, streamId)], CancellationToken.None);
    await bulkHost.Worker.PublishBulkAsync([
      _row(sent, streamId),
      unreadable,
      _firedOccurrenceRow(behind, streamId),
      _firedOccurrenceRow(otherOccurrence, (Guid)TrackedGuid.New()),
    ], CancellationToken.None);
    await singleHost.Worker.DetachedWork.DrainAsync(CancellationToken.None);
    await bulkHost.Worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsFalse().Because("a row that was not sent stops its stream");
    await Assert.That(publishedUnreadable).IsFalse();
    await Assert.That(singleReceptor.Attempted).IsEmpty().Because("the stream stays stopped for the cycle on either path");
    await Assert.That(singleHost.Completion.AllIds).IsEmpty();
    await Assert.That(singleHost.Failure.All).IsEmpty();
    await Assert.That(bulkReceptor.Attempted).IsEquivalentTo([otherOccurrence]);
    await Assert.That(bulkHost.Completion.AllIds).IsEquivalentTo([otherOccurrence]);
    await Assert.That(bulkHost.Failure.All).IsEmpty();
    await Assert.That(single.Handed).IsEmpty();
    await Assert.That(bulk.Handed).IsEmpty();
  }

  /// <summary>
  /// With a transport nothing changes: it is asked whether it is ready, a row with a destination is handed to it, and a
  /// destinationless occurrence is handed to it after its receptor ran, as it always was (the strategy sends nothing
  /// for a row with no destination and reports it done).
  /// </summary>
  [Test]
  public async Task WithATransport_TheStrategyIsAskedAndHandedEveryRow_AsBeforeAsync() {
    var strategy = new RecordingStrategy(configured: true, bulk: false);
    var host = new TransportlessHost(strategy);
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var sent = (Guid)TrackedGuid.New();
    var occurrence = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId,
      _row(sent, streamId) with { StreamPosition = 1 },
      _firedOccurrenceRow(occurrence, streamId) with { StreamPosition = 2 });

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(strategy.ReadyAsked).IsEqualTo(1);
    await Assert.That(strategy.Handed).IsEquivalentTo([sent, occurrence], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(receptor.Received).IsEquivalentTo([occurrence]);
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([sent, occurrence]);
    await Assert.That(host.Failure.All).IsEmpty();
  }

  /// <summary>
  /// What an operator reads at startup. With no transport: one warning that says what is and is not delivered, and no
  /// line saying the worker is disabled, because it is not. Turned off: the disabled line, with or without a transport,
  /// and nothing is read however much is offered.
  /// </summary>
  [Test]
  public async Task WithNoTransport_StartupSaysWhatIsStillDelivered_AndOnlyEnabledFalseSaysDisabledAsync() {
    var running = new TransportlessHost(NullMessagePublishStrategy.Instance);
    var streamId = (Guid)TrackedGuid.New();
    var occurrence = (Guid)TrackedGuid.New();
    running.Coordinator.Hold(streamId, _firedOccurrenceRow(occurrence, streamId));
    var off = new TransportlessHost(NullMessagePublishStrategy.Instance, options: new OutboxDrainWorkerOptions { Enabled = false });
    var offStream = (Guid)TrackedGuid.New();
    off.Coordinator.Hold(offStream, _firedOccurrenceRow((Guid)TrackedGuid.New(), offStream));

    await running.RunAsync(async () => await running.OfferAsync(streamId));
    await off.RunAsync(async () => {
      await off.Drain.WriteAsync(offStream);
      await off.Logger.Logged(DISABLED_EVENT).WaitAsync(_passSignal);
    });

    var warning = running.Logger.Entries.Single(e => e.EventId == NO_TRANSPORT_EVENT);
    await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(warning.Message).Contains("no transport").And.Contains("schedule occurrence").And.DoesNotContain("disabled");
    await Assert.That(running.Logger.Entries.Any(e => e.EventId == DISABLED_EVENT)).IsFalse()
      .Because("a worker that is delivering occurrences is not disabled");
    await Assert.That(running.Completion.AllIds).IsEquivalentTo([occurrence]);
    await Assert.That(off.Logger.Entries.Any(e => e.EventId == NO_TRANSPORT_EVENT)).IsFalse()
      .Because("a worker that is turned off says so, and nothing about what it would have delivered");
    await Assert.That(off.Coordinator.Fetches).IsEqualTo(0).Because("Enabled = false turns the worker off entirely");
    await Assert.That(off.Completion.AllIds).IsEmpty();
  }

  private const int DISABLED_EVENT = 3;
  private const int NO_TRANSPORT_EVENT = 4;

  /// <summary>A control-plane message type: one the drain drops, rather than dead-letters, once it is past its attempts.</summary>
  private static string _droppedControlPlaneType() => TypeNameFormatter.Format(typeof(IntegrityCheckpoint));

  /// <summary>
  /// A worker over the real receptor invoker, a coordinator that returns what the instance holds, and the strategy under
  /// test, with the signals a test waits on.
  /// </summary>
  private sealed class TransportlessHost {
    private readonly ServiceProvider _services;

    public TransportlessHost(IMessagePublishStrategy strategy, IDeadLetterStore? deadLetters = null, OutboxDrainWorkerOptions? options = null) {
      options ??= new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 };
      Completion = new HeldRowsCompletionChannel(Coordinator);
      var services = new ServiceCollection();
      services.AddSingleton<IWorkCoordinator>(Coordinator);
      services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(Registry, sp));
      _services = services.BuildServiceProvider();
      Worker = new OutboxDrainWorker(
        scopeFactory: _services.GetRequiredService<IServiceScopeFactory>(),
        instanceProvider: new ServiceInstanceProvider(),
        drainChannel: Drain,
        completionChannel: Completion,
        failureChannel: Failure,
        options: Microsoft.Extensions.Options.Options.Create(options),
        jsonOptions: _jsonOpts,
        logger: Logger,
        publishStrategy: strategy,
        lifecycleMessageDeserializer: new PassthroughDeserializer(),
        receptorRegistry: new NothingCompiledQuery(),
        runtimeReceptorRegistry: Registry,
        deadLetterStore: deadLetters ?? NullDeadLetterStore.Instance,
        generationProvider: new DefaultGenerationProvider(),
        governor: OutboxDrainWorker.CreateDefaultGovernor(options),
        leaseRenewalOptions: Microsoft.Extensions.Options.Options.Create(new LeaseRenewalWorkerOptions()));
    }

    public OutboxDrainWorker Worker { get; }
    public StagedRegistry Registry { get; } = new();
    public HeldRowsCoordinator Coordinator { get; } = new();
    public DrainChannel Drain { get; } = new();
    public HeldRowsCompletionChannel Completion { get; }
    public FailureChannel Failure { get; } = new();
    public EventRecordingLogger Logger { get; } = new();

    /// <summary>Starts the worker, runs <paramref name="body"/>, and stops it, waiting for its detached stages.</summary>
    public async Task RunAsync(Func<Task> body) {
      using var cts = new CancellationTokenSource();
      try {
        await Worker.StartAsync(cts.Token);
        await body();
      } finally {
        await cts.CancelAsync();
        await Worker.StopAsync(CancellationToken.None);
        await _services.DisposeAsync();
      }
    }

    /// <summary>
    /// Offers one stream, as the claim does, and waits for the pass that read it to end: the worker goes idle only
    /// after the pass's fetches, deliveries and continuation rounds have all returned.
    /// </summary>
    public async Task OfferAsync(Guid streamId) {
      var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      void onIdle() => idle.TrySetResult();
      Worker.OnWorkProcessingIdle += onIdle;
      try {
        await Drain.WriteAsync(streamId);
        await idle.Task.WaitAsync(_passSignal);
      } finally {
        Worker.OnWorkProcessingIdle -= onIdle;
      }
    }
  }

  /// <summary>
  /// What this instance holds, by stream, as the drain's fetch returns it: a stream's rows in order, capped by the
  /// page asked for, until they are completed. It counts every read and every write the drain makes through it.
  /// </summary>
  private sealed class HeldRowsCoordinator : CoordinatorBase, IWorkCoordinator {
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, List<OutboxBatchRow>> _byStream = [];
    private int _fetches;
    private int _renewals;
    private int _continuations;

    public int Fetches => Volatile.Read(ref _fetches);
    public int Renewals => Volatile.Read(ref _renewals);
    public int Continuations => Volatile.Read(ref _continuations);

    /// <summary>The rows each continuation round returns, in turn; none once they run out.</summary>
    public ConcurrentQueue<OutboxBatchRow[]> BroughtByContinuation { get; } = new();

    public IReadOnlyList<OutboxBatchRow> Held {
      get { lock (_gate) { return [.. _byStream.Values.SelectMany(rows => rows)]; } }
    }

    public void Hold(Guid streamId, params OutboxBatchRow[] rows) {
      lock (_gate) { _byStream[streamId] = [.. rows]; }
    }

    public void Complete(Guid messageId) {
      lock (_gate) {
        foreach (var rows in _byStream.Values) {
          rows.RemoveAll(r => r.MessageId == messageId);
        }
      }
    }

    public override Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
        IReadOnlyList<Guid> streamIds, Guid instanceId, int maxPerStream, long? maxBytes, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _fetches);
      var result = new List<OutboxBatchRow>();
      lock (_gate) {
        foreach (var streamId in streamIds) {
          if (_byStream.TryGetValue(streamId, out var rows)) {
            result.AddRange(rows.Take(maxPerStream));
          }
        }
      }
      return Task.FromResult<IReadOnlyList<OutboxBatchRow>>(result);
    }

    public Task<IReadOnlyList<OutboxBatchRow>> ContinueOutboxStreamsAsync(
        IReadOnlyList<OutboxStreamCursor> streams, Guid instanceId, int runLength, long? maxBytes, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _continuations);
      return Task.FromResult<IReadOnlyList<OutboxBatchRow>>(BroughtByContinuation.TryDequeue(out var rows) ? rows : []);
    }

    public Task<IReadOnlyList<Guid>> RenewHeldLeasesAsync(WorkCategory category, Guid instanceId, IReadOnlyList<Guid> ids,
        int leaseSeconds = 300, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _renewals);
      return Task.FromResult<IReadOnlyList<Guid>>([]);
    }
  }

  /// <summary>Records each completion and takes the row out of what the instance holds, as the completion flush does.</summary>
  private sealed class HeldRowsCompletionChannel(HeldRowsCoordinator coordinator) : IOutboxCompletionChannel {
    public ConcurrentQueue<Guid> AllIds { get; } = new();

    public ValueTask EnqueueAsync(Guid outboxMessageId, CancellationToken cancellationToken = default) {
      AllIds.Enqueue(outboxMessageId);
      coordinator.Complete(outboxMessageId);
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>
  /// A strategy that reports whether a transport is configured and whether it publishes in bulk, and records everything
  /// it is asked. Unconfigured, it answers as the framework's stand-in does: not ready, and every publish fails.
  /// </summary>
  private sealed class RecordingStrategy(bool configured, bool bulk) : IMessagePublishStrategy {
    private int _readyAsked;

    public int ReadyAsked => Volatile.Read(ref _readyAsked);
    public ConcurrentQueue<Guid> Handed { get; } = new();
    public bool IsConfigured => configured;
    public bool SupportsBulkPublish => bulk;

    public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _readyAsked);
      return Task.FromResult(configured);
    }

    public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) =>
      Task.FromResult(_result(work));

    public Task<IReadOnlyList<MessagePublishResult>> PublishBatchAsync(IReadOnlyList<OutboxWork> workItems, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<MessagePublishResult>>([.. workItems.Select(_result)]);

    private MessagePublishResult _result(OutboxWork work) {
      Handed.Enqueue(work.MessageId);
      return new MessagePublishResult {
        MessageId = work.MessageId,
        Success = configured,
        CompletedStatus = configured ? MessageProcessingStatus.Published : MessageProcessingStatus.Failed,
        Error = configured ? null : "No transport is registered, so outbox messages cannot be published.",
      };
    }
  }

  /// <summary>A configured dead-letter store that records what it is asked to move.</summary>
  private sealed class RecordingDeadLetterStore : IDeadLetterStore {
    public ConcurrentQueue<Guid> Moved { get; } = new();

    public Task<Guid?> MoveAsync(Guid deadLetterId, string sourceTable, Guid sourceId, MessageFailureReason failureReason, string? errorText,
        Guid instanceId, string generation, CancellationToken ct = default) {
      Moved.Enqueue(sourceId);
      return Task.FromResult<Guid?>(deadLetterId);
    }
  }

  /// <summary>Records every entry with its event id, and completes a signal the first time each id is logged.</summary>
  private sealed class EventRecordingLogger : ILogger<OutboxDrainWorker> {
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _logged = new();

    public ConcurrentQueue<(int EventId, LogLevel Level, string Message)> Entries { get; } = new();

    public Task Logged(int eventId) => _signal(eventId).Task;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      Entries.Enqueue((eventId.Id, logLevel, formatter(state, exception)));
      _signal(eventId.Id).TrySetResult();
    }

    private TaskCompletionSource _signal(int eventId) =>
      _logged.GetOrAdd(eventId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
  }
}
