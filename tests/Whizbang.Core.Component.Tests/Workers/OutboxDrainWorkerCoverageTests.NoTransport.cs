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
/// reports itself unconfigured, and the outbox drain used to wait out the life of the process on it. A row with no
/// destination needs no transport, so the drain now runs without one for those rows: a schedule occurrence is
/// delivered to this service's receptors, here, its only delivery; every other row with no destination (an event stored
/// for the event store only, a locally routed message) is completed with nothing sent and no receptor run, exactly as a
/// transport's strategy completes it, so the outbox does not grow without bound. A row that has a destination needs a
/// transport and is left exactly as it was: not handed to the strategy, not completed, not reported as failed, not
/// dead-lettered, its lease not renewed. Such a row is never sent on this host, so it holds nothing back: the rows
/// behind it on its stream are delivered past it. The transport is never asked whether it is ready, and
/// <see cref="OutboxDrainWorkerOptions.Enabled"/> still turns the worker off. Every wait here is on the worker's own
/// idle transition after the pass that read the stream.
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
  /// The rows a transportless host cannot deliver, each with a destination: a message that is sent, an occurrence that
  /// is also sent, and a control-plane message. Each is past its attempts and the host has a dead-letter store, so a
  /// drain that treated them as its own would move or drop them; and the stream is offered twice, as a claim re-offers
  /// what an instance holds. Nothing is done to any of them, and each offer costs one read.
  /// </summary>
  [Test]
  public async Task WithNoTransport_ARowThatNeedsATransport_IsLeftExactlyAsItWas_HoweverOftenItIsOfferedAsync() {
    var strategy = new RecordingStrategy(configured: false, bulk: false);
    var deadLetters = new RecordingDeadLetterStore();
    var host = new TransportlessHost(strategy, deadLetters, new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, MaxOutboxAttempts = 1 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var sent = (Guid)TrackedGuid.New();
    var sentOccurrence = (Guid)TrackedGuid.New();
    var controlPlane = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(sent, _row(sent, sent, attempts: 9));
    host.Coordinator.Hold(sentOccurrence, _firedOccurrenceRow(sentOccurrence, sentOccurrence) with { Destination = "coverage-test-topic", Attempts = 9 });
    host.Coordinator.Hold(controlPlane, _row(controlPlane, controlPlane, attempts: 9) with { MessageType = _droppedControlPlaneType() });
    Guid[] streams = [sent, sentOccurrence, controlPlane];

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
    await Assert.That(receptor.Attempted).IsEmpty().Because("a row with a destination is not the drain's to deliver here");
    await Assert.That(host.Published).IsEmpty();
    await Assert.That(host.Coordinator.Fetches).IsEqualTo(streams.Length * 2)
      .Because("each offer of a stream reads it once and stops: no tail fetch, no retry loop");
    await Assert.That(host.Coordinator.Held.Select(r => (r.MessageId, r.Attempts, r.Status)))
      .IsEquivalentTo(streams.Select(id => (id, 9, 1)));
  }

  /// <summary>
  /// Every row with no destination is local on a host with no transport, and completes (#3408): a transport's strategy
  /// completes such a row with nothing sent, so a host without one does the same and its outbox does not grow without
  /// bound. The same rows go through a host with a transport and one without, on either publish path, and everything
  /// the drain does to them is the same: no receptor runs at any stage (a row that is not an occurrence had its
  /// receptors run when it was dispatched), the published signal fires with no destination, the row is completed, and
  /// nothing is reported failed. Only the strategy differs: the configured one is handed the rows and sends nothing,
  /// the unconfigured one is never asked.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task WithNoTransport_ARowWithNoDestination_IsCompletedWithNothingSentAndNoReceptorRun_ExactlyAsOnAHostWithATransportAsync(bool bulk) {
    var without = new RecordingStrategy(configured: false, bulk);
    var with = new RecordingStrategy(configured: true, bulk);
    var transportless = new TransportlessHost(without);
    var transported = new TransportlessHost(with);
    LifecycleStage[] everyStage = [
      LifecycleStage.PreOutboxDetached, LifecycleStage.PreOutboxInline, LifecycleStage.PostOutboxDetached, LifecycleStage.PostOutboxInline,
      .. _defaultStages,
    ];
    var transportlessReceptor = transportless.Registry.AddGenerated("AtEveryStage", everyStage);
    var transportedReceptor = transported.Registry.AddGenerated("AtEveryStage", everyStage);
    var streamId = (Guid)TrackedGuid.New();
    var storedEvent = (Guid)TrackedGuid.New();
    var localCommand = (Guid)TrackedGuid.New();
    var emptyDestination = (Guid)TrackedGuid.New();
    var singleton = (Guid)TrackedGuid.New();
    OutboxBatchRow[] onTheStream = [
      _row(storedEvent, streamId) with { Destination = null, IsEvent = true, StreamPosition = 1 },
      _row(localCommand, streamId) with { Destination = null, StreamPosition = 2 },
      _row(emptyDestination, streamId) with { Destination = "", StreamPosition = 3 },
    ];
    foreach (var host in new[] { transportless, transported }) {
      host.Coordinator.Hold(streamId, onTheStream);
      host.Coordinator.Hold(singleton, _row(singleton, singleton) with { Destination = null });
    }
    Guid[] all = [storedEvent, localCommand, emptyDestination, singleton];

    await transportless.RunAsync(async () => {
      await transportless.OfferAsync(streamId);
      await transportless.OfferAsync(singleton);
    });
    await transported.RunAsync(async () => {
      await transported.OfferAsync(streamId);
      await transported.OfferAsync(singleton);
    });

    await Assert.That(transportless.Completion.AllIds).IsEquivalentTo(all)
      .Because("a row with no destination is done once it is stored, on a host with a transport or without");
    await Assert.That(transported.Completion.AllIds).IsEquivalentTo(all);
    await Assert.That(transportless.Completion.AllIds.Take(3)).IsEquivalentTo(transported.Completion.AllIds.Take(3), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stream's rows complete in the stream's order on both");
    await Assert.That(transportlessReceptor.Attempted).IsEmpty()
      .Because("a row that is not an occurrence had its receptors run when it was dispatched; the drain runs none of them again");
    await Assert.That(transportedReceptor.Attempted).IsEmpty();
    (Guid, string?)[] signaled = [(storedEvent, null), (localCommand, null), (emptyDestination, ""), (singleton, null)];
    await Assert.That(transportless.Published).IsEquivalentTo(signaled);
    await Assert.That(transported.Published).IsEquivalentTo(transportless.Published);
    await Assert.That(transportless.Failure.All).IsEmpty();
    await Assert.That(transported.Failure.All).IsEmpty();
    await Assert.That(transportless.Coordinator.Held).IsEmpty();
    await Assert.That(with.Handed).IsEquivalentTo(all).Because("a transport's strategy is handed the row and sends nothing for it");
    await Assert.That(without.Handed).IsEmpty().Because("there is no transport to hand it to");
    await Assert.That(without.ReadyAsked).IsEqualTo(0);
  }

  /// <summary>
  /// The attempt ladder is the row's, not the transport's: a row with no destination that is past its attempts is
  /// dead-lettered on a host with no transport as it is on one with a transport, and a control-plane one is dropped.
  /// </summary>
  [Test]
  public async Task WithNoTransport_ARowWithNoDestinationPastItsAttempts_IsDeadLetteredOrDropped_AsOnAHostWithATransportAsync() {
    var deadLetters = new RecordingDeadLetterStore();
    var transportedDeadLetters = new RecordingDeadLetterStore();
    var options = new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, MaxOutboxAttempts = 1 };
    var transportless = new TransportlessHost(NullMessagePublishStrategy.Instance, deadLetters, options);
    var transported = new TransportlessHost(new RecordingStrategy(configured: true, bulk: false), transportedDeadLetters, options);
    var spent = (Guid)TrackedGuid.New();
    var controlPlane = (Guid)TrackedGuid.New();
    foreach (var host in new[] { transportless, transported }) {
      host.Coordinator.Hold(spent, _row(spent, spent, attempts: 9) with { Destination = null });
      host.Coordinator.Hold(controlPlane, _row(controlPlane, controlPlane, attempts: 9) with { Destination = null, MessageType = _droppedControlPlaneType() });
    }

    foreach (var host in new[] { transportless, transported }) {
      await host.RunAsync(async () => {
        await host.OfferAsync(spent);
        await host.OfferAsync(controlPlane);
      });
    }

    await Assert.That(deadLetters.Moved).IsEquivalentTo([spent]);
    await Assert.That(transportedDeadLetters.Moved).IsEquivalentTo([spent]);
    await Assert.That(transportless.Completion.AllIds).IsEquivalentTo([controlPlane]).Because("a dropped control-plane row completes, so it is removed");
    await Assert.That(transported.Completion.AllIds).IsEquivalentTo([controlPlane]);
    await Assert.That(transportless.Published).IsEmpty();
  }

  /// <summary>
  /// A row that needs a transport is never sent on a host with none, so it holds nothing back (#3408): the rows behind
  /// it on its stream are delivered past it, an occurrence to its receptor and a row with no destination to its
  /// completion, in the stream's order, and the row itself is left as it was. Before, the occurrence waited behind it
  /// for the life of the host.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task WithNoTransport_AnOccurrencePassesTheRowsOnItsStreamThatNeedATransport_AndTheyAreLeftAsync(bool bulk) {
    var strategy = new RecordingStrategy(configured: false, bulk);
    var deadLetters = new RecordingDeadLetterStore();
    var host = new TransportlessHost(strategy, deadLetters,
      new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, MaxOutboxAttempts = 100 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var sentFirst = (Guid)TrackedGuid.New();
    var occurrenceBehind = (Guid)TrackedGuid.New();
    var sentBetween = (Guid)TrackedGuid.New();
    var storedOnly = (Guid)TrackedGuid.New();
    var sentLast = (Guid)TrackedGuid.New();
    var secondOccurrence = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId,
      _row(sentFirst, streamId, attempts: 9) with { StreamPosition = 1 },
      _firedOccurrenceRow(occurrenceBehind, streamId) with { StreamPosition = 2 },
      _row(sentBetween, streamId, attempts: 9) with { StreamPosition = 3 },
      _row(storedOnly, streamId) with { Destination = null, StreamPosition = 4 },
      _row(sentLast, streamId, attempts: 9) with { StreamPosition = 5 },
      _firedOccurrenceRow(secondOccurrence, streamId) with { StreamPosition = 6 });

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(receptor.Received).IsEquivalentTo([occurrenceBehind, secondOccurrence], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a row this host will never send does not hold the occurrences behind it");
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([occurrenceBehind, storedOnly, secondOccurrence], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("what is delivered here keeps the stream's order");
    await Assert.That(host.Failure.All).IsEmpty();
    await Assert.That(deadLetters.Moved).IsEmpty();
    await Assert.That(strategy.Handed).IsEmpty();
    await Assert.That(host.Coordinator.Held.Select(r => (r.MessageId, r.Attempts)))
      .IsEquivalentTo([(sentFirst, 9), (sentBetween, 9), (sentLast, 9)]);
  }

  /// <summary>
  /// A page that holds only rows that need a transport delivers nothing and ends the stream's pass: the drain does not
  /// read on for what may follow them. This is the safety net's bound, reached only for rows leased to the instance
  /// before it lost its transport or by a store whose claim does not leave them (the PostgreSQL claim does, #3426).
  /// </summary>
  [Test]
  public async Task WithNoTransport_APageOfOnlyRowsThatNeedATransport_EndsTheStreamsPassAfterOneReadAsync() {
    var host = new TransportlessHost(NullMessagePublishStrategy.Instance, options:
      new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 1 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var sentFirst = (Guid)TrackedGuid.New();
    var occurrenceBehind = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId,
      _row(sentFirst, streamId) with { StreamPosition = 1 },
      _firedOccurrenceRow(occurrenceBehind, streamId) with { StreamPosition = 2 });

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(host.Coordinator.Fetches).IsEqualTo(1);
    await Assert.That(receptor.Attempted).IsEmpty();
    await Assert.That(host.Completion.AllIds).IsEmpty();
    await Assert.That(host.Failure.All).IsEmpty();
  }

  /// <summary>
  /// The rows a continuation brings are read by the same rule: the occurrences are delivered, a row that needs a
  /// transport is passed, and the stream is continued from the last row delivered, past the row that was left.
  /// </summary>
  [Test]
  public async Task WithNoTransport_ARowAContinuationBrings_IsLeftToo_AndTheStreamIsContinuedPastItAsync() {
    var host = new TransportlessHost(NullMessagePublishStrategy.Instance, options:
      new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, ContinueStreamRuns = true, MaxContinuationRounds = 5 });
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    var sent = (Guid)TrackedGuid.New();
    var third = (Guid)TrackedGuid.New();
    var fourth = (Guid)TrackedGuid.New();
    host.Coordinator.Hold(streamId, _firedOccurrenceRow(first, streamId) with { StreamPosition = 1 });
    host.Coordinator.BroughtByContinuation.Enqueue([
      _firedOccurrenceRow(second, streamId) with { StreamPosition = 2 },
      _row(sent, streamId) with { StreamPosition = 3 },
      _firedOccurrenceRow(third, streamId) with { StreamPosition = 4 },
    ]);
    host.Coordinator.BroughtByContinuation.Enqueue([_firedOccurrenceRow(fourth, streamId) with { StreamPosition = 5 }]);

    await host.RunAsync(async () => await host.OfferAsync(streamId));

    await Assert.That(receptor.Received).IsEquivalentTo([first, second, third, fourth], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([first, second, third, fourth], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(host.Failure.All).IsEmpty();
    await Assert.That(host.Coordinator.ContinuedFrom).IsEquivalentTo([(streamId, 1L), (streamId, 4L), (streamId, 5L)], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the cursor is the last row delivered, which is past the row that was left; the third round finds nothing");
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

  /// <summary>
  /// The no-transport drain, the failed-delivery memory and the stage claim's release act on one occurrence (#3408,
  /// #3364, #3421). On a host with no transport, an occurrence whose receptor throws is reported once; fetched again on
  /// the attempt that failed, before its failure has landed, it is not run again and still holds its stream; claimed
  /// again on its next attempt it runs its receptor, which the real stage tracker lets it do because the stage that
  /// threw gave its claim back, and the occurrence behind it follows. The row ahead of it that needs a transport is
  /// passed every time and left exactly as it was.
  /// </summary>
  [Test]
  public async Task WithNoTransport_AFailedOccurrence_IsNotRunAgainOnTheAttemptThatFailed_HoldsItsStream_AndItsRetryRunsItAsync() {
    var strategy = new RecordingStrategy(configured: false, bulk: false);
    var deadLetters = new RecordingDeadLetterStore();
    var host = new TransportlessHost(strategy, deadLetters,
      new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100, MaxOutboxAttempts = 100 }, new LifecycleStageTracker());
    var receptor = host.Registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var streamId = (Guid)TrackedGuid.New();
    var needsATransport = (Guid)TrackedGuid.New();
    var failing = (Guid)TrackedGuid.New();
    var behind = (Guid)TrackedGuid.New();
    OutboxBatchRow[] held(int attempt) => [
      _row(needsATransport, streamId, attempts: 9) with { StreamPosition = 1 },
      _firedOccurrenceRow(failing, streamId) with { StreamPosition = 2, Attempts = attempt },
      _firedOccurrenceRow(behind, streamId) with { StreamPosition = 3, Attempts = 1 },
    ];
    receptor.ThrowFor.Add(failing);
    host.Coordinator.Hold(streamId, held(attempt: 1));

    await host.RunAsync(async () => {
      await host.OfferAsync(streamId);
      // The failure channel only records, so the failure has not landed: the same row comes back on the same attempt.
      await host.OfferAsync(streamId);
      await host.OfferAsync(streamId);

      await Assert.That(receptor.Attempted).IsEquivalentTo([failing])
        .Because("the attempt that failed is not run again, and the occurrence behind it waits for its retry");
      await Assert.That(host.Failure.All.Select(f => f.MessageId)).IsEquivalentTo([failing])
        .Because("one failed attempt is reported once, however often its row is fetched before the report lands");
      await Assert.That(host.Completion.AllIds).IsEmpty();

      // The failure landed and its backoff ran out: the claim takes the row again, which is what counts an attempt.
      receptor.ThrowFor.Clear();
      host.Coordinator.Hold(streamId, held(attempt: 2));
      await host.OfferAsync(streamId);
    });

    await Assert.That(receptor.Attempted).IsEquivalentTo([failing, failing, behind], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the retry runs the receptor that threw: the failed stage gave its claim back, and only the failed attempt was held");
    await Assert.That(host.Completion.AllIds).IsEquivalentTo([failing, behind], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the retried occurrence completes, and the one that waited behind it is delivered after it");
    await Assert.That(host.Failure.All.Count).IsEqualTo(1);
    await Assert.That(deadLetters.Moved).IsEmpty();
    await Assert.That(strategy.Handed).IsEmpty().Because("nothing is handed to the transport the host does not have");
    await Assert.That(host.Coordinator.Held.Select(r => (r.MessageId, r.Attempts))).IsEquivalentTo([(needsATransport, 9)])
      .Because("the row that needs a transport is passed on every pass and left as it was");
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
  /// The two publish paths refuse a row that needs a transport on their own, whatever handed it to them, before
  /// anything of it is read: the single-row path reports it unsent and the bulk path passes over it. Neither stops the
  /// row's stream, so what follows it on the stream is delivered on either path.
  /// </summary>
  [Test]
  public async Task WithNoTransport_EitherPublishPath_HandedARowThatNeedsATransport_LeavesIt_AndDeliversWhatFollowsItOnItsStreamAsync() {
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
    var publishedBehind = await singleHost.Worker.PublishOneAsync(_firedOccurrenceRow(behind, streamId), CancellationToken.None);
    await bulkHost.Worker.PublishBulkAsync([
      _row(sent, streamId),
      unreadable,
      _firedOccurrenceRow(behind, streamId),
      _firedOccurrenceRow(otherOccurrence, (Guid)TrackedGuid.New()),
    ], CancellationToken.None);
    await singleHost.Worker.DetachedWork.DrainAsync(CancellationToken.None);
    await bulkHost.Worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsFalse().Because("a row that needs a transport was not sent");
    await Assert.That(publishedUnreadable).IsFalse();
    await Assert.That(publishedBehind).IsTrue();
    await Assert.That(singleReceptor.Attempted).IsEquivalentTo([behind]).Because("the row that was left does not stop its stream");
    await Assert.That(singleHost.Completion.AllIds).IsEquivalentTo([behind]);
    await Assert.That(singleHost.Failure.All).IsEmpty();
    await Assert.That(bulkReceptor.Attempted).IsEquivalentTo([behind, otherOccurrence]);
    await Assert.That(bulkHost.Completion.AllIds).IsEquivalentTo([behind, otherOccurrence]);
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
    await Assert.That(warning.Message).Contains("no transport").And.Contains("schedule occurrence").And.Contains("no destination")
      .And.Contains("has a destination").And.DoesNotContain("disabled");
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

    public TransportlessHost(
        IMessagePublishStrategy strategy, IDeadLetterStore? deadLetters = null, OutboxDrainWorkerOptions? options = null,
        LifecycleStageTracker? stageTracker = null) {
      options ??= new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 };
      Completion = new HeldRowsCompletionChannel(Coordinator);
      var services = new ServiceCollection();
      services.AddSingleton<IWorkCoordinator>(Coordinator);
      if (stageTracker is not null) {
        // The process's own stage dedup, as a built host has it: a stage that fired for a message is not run again.
        services.AddSingleton(stageTracker);
      }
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
      Worker.OnOutboxMessagePublished += published => Published.Enqueue((published.MessageId, published.Destination));
    }

    /// <summary>Each published signal the worker raised: the row and the destination it carried.</summary>
    public ConcurrentQueue<(Guid MessageId, string? Destination)> Published { get; } = new();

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

    /// <summary>Each cursor a continuation round was asked to continue from: the stream and the last position published.</summary>
    public ConcurrentQueue<(Guid StreamId, long Position)> ContinuedFrom { get; } = new();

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
      foreach (var cursor in streams) {
        ContinuedFrom.Enqueue((cursor.StreamId, cursor.LastPublishedPosition));
      }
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
