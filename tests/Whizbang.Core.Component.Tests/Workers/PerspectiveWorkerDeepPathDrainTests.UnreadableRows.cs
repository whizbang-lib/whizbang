// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A stored event the drain cannot read fails its work rows (#1983), so each row is retried with backoff and
/// dead-lettered once its failures pass <see cref="PerspectiveWorkerOptions.MaxPerspectiveEventAttempts"/>; the
/// readable events fetched with it are applied.
/// </summary>
/// <remarks>
/// Before, a read that threw dropped the whole fetch with an Error line, and a row the store skipped as unreadable
/// simply had no event. Neither recorded anything against the rows: their leases lapsed, they were claimed again, and
/// the same read failed again, forever, holding every other stream fetched with them back each time it threw.
/// </remarks>
public partial class PerspectiveWorkerDeepPathDrainTests {
  private const int UNREADABLE_ROWS_EVENT_ID = 78;
  private const int UNHANDLED_COLLECTIVE_ROWS_EVENT_ID = 80;
  private const int DRAIN_SKIPPED_NO_EVENT_STORE_EVENT_ID = 81;

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ReadThrowsForOneRow_AppliesTheRestAndFailsThatRowAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var goodEvent = Guid.CreateVersion7();
    var badEvent = Guid.CreateVersion7();
    var goodWork = Guid.CreateVersion7();
    var badWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, goodEvent, goodWork), _raw(streamId, badEvent, badWork)]);
    var eventStore = new DrainEventStore { ThrowForEventIds = [badEvent] };
    // The read of the good row alone, once the failing read has been split row by row.
    eventStore.EnqueueDeserialized([_envelope(goodEvent, new DrainDeepEvent("good"))]);
    var runner = new DrainRunner();
    var logger = new FakeLogger<PerspectiveWorker>();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), logger: logger);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await harness.FailureCapture.WaitForCountAsync(1, cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(runner.ReceivedBatches.SelectMany(b => b)).IsEquivalentTo([goodEvent])
      .Because("one unreadable row no longer holds back the events fetched with it");
    var (category, failure) = harness.FailureCapture.Items.Single();
    await Assert.That(category).IsEqualTo(WorkCategory.PerspectiveEvent);
    await Assert.That(failure.MessageId).IsEqualTo(badWork)
      .Because("the failure is recorded against the unreadable row, which backs it off and dead-letters it at the bound");
    await Assert.That(failure.Reason).IsEqualTo(MessageFailureReason.SerializationError);
    await Assert.That(failure.Error).Contains("simulated deserialization failure", StringComparison.Ordinal);
    var records = logger.Collector.GetSnapshot();
    var attempt = records.Single(r => r.Id.Id == UNREADABLE_ROWS_EVENT_ID);
    await Assert.That(attempt.Level).IsEqualTo(LogLevel.Warning)
      .Because("the row is retried and dead-lettered at the bound, where the dead-letter record is the Error");
    await Assert.That(attempt.Exception?.Message).IsEqualTo("simulated deserialization failure");
    await Assert.That(records.Where(r => r.Level >= LogLevel.Error)).IsEmpty();
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ReadThrowsForEveryRow_FailsEveryRowAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var firstWork = Guid.CreateVersion7();
    var secondWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, Guid.CreateVersion7(), firstWork), _raw(streamId, Guid.CreateVersion7(), secondWork)]);
    var eventStore = new DrainEventStore { ThrowOnDeserialize = true };
    var runner = new DrainRunner();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.FailureCapture.WaitForCountAsync(2, cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.FailureCapture.Items.Select(i => i.failure.MessageId)).IsEquivalentTo([firstWork, secondWork]);
    await Assert.That(eventStore.DeserializeCallCount).IsEqualTo(3)
      .Because("the failing read is tried once for the fetch and then once per row, to find which rows cannot be read");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_StoreSkipsARowItCannotRead_FailsThatRowAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var goodEvent = Guid.CreateVersion7();
    var badWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, goodEvent, Guid.CreateVersion7()), _raw(streamId, Guid.CreateVersion7(), badWork)]);
    var eventStore = new DrainEventStore();
    // A store that skips a row it cannot read, logging it, and returns the rest.
    eventStore.EnqueueDeserialized([_envelope(goodEvent, new DrainDeepEvent("good"))]);
    var runner = new DrainRunner();
    var logger = new FakeLogger<PerspectiveWorker>();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), logger: logger);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await harness.FailureCapture.WaitForCountAsync(1, cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var (_, failure) = harness.FailureCapture.Items.Single();
    await Assert.That(failure.MessageId).IsEqualTo(badWork);
    await Assert.That(failure.Reason).IsEqualTo(MessageFailureReason.SerializationError);
    var attempt = logger.Collector.GetSnapshot().Single(r => r.Id.Id == UNREADABLE_ROWS_EVENT_ID);
    await Assert.That(attempt.Level).IsEqualTo(LogLevel.Warning);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RowOfATypeThisServiceDoesNotKnow_IsNotFailedAsync(CancellationToken cancellationToken) {
    // A rolling deploy can lease an event of a type only the newer version knows to an older instance. Failing it
    // would count it toward the dead-letter bound on an instance that can never read it; it is left for one that can.
    var streamId = Guid.CreateVersion7();
    var goodEvent = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, goodEvent, Guid.CreateVersion7()),
      _raw(streamId, Guid.CreateVersion7(), Guid.CreateVersion7()) with { EventType = "Contracts.EventFromANewerVersion, Contracts" }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(goodEvent, new DrainDeepEvent("good"))]);
    var runner = new DrainRunner();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    // Rows are failed before any event is applied, so a completion means the decision has been made.
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.FailureCapture.Items).IsEmpty();
  }

  /// <summary>
  /// #3374: no local type can hold the message. It is this build's gap, not a broken event, so its failure says so and a
  /// build that can read it gets it back.
  /// </summary>
  [Test]
  [Timeout(30000)]
  [Arguments(PERSPECTIVE)]
  [Arguments(CollectiveRouting.SINK_PERSPECTIVE_NAME)]
  public async Task DrainMode_RowNoRepresentingTypeCanHold_IsFailedAsThisBuildsGapAsync(string queuedFor, CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var goodEvent = Guid.CreateVersion7();
    var refusedEvent = Guid.CreateVersion7();
    var refusedWork = Guid.CreateVersion7();
    const string sent = "Elsewhere.Drain.Refused, Elsewhere.Contracts";
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, goodEvent, Guid.CreateVersion7()), _raw(streamId, refusedEvent, refusedWork, perspectiveName: queuedFor) with { EventType = sent }]);
    var eventStore = new DrainEventStore {
      ThrowForEventIds = [refusedEvent],
      Failure = static () => new MessageRepresentationRefusedException(sent, ["CartForShipping (any version) is missing Customer"]),
    };
    eventStore.EnqueueDeserialized([_envelope(goodEvent, new DrainDeepEvent("good"))]);
    var runner = new DrainRunner();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(runner.ReceivedBatches.SelectMany(b => b)).IsEquivalentTo([goodEvent]);
    // Rows are failed before any event is applied, so the completion above means this decision has been made.
    await Assert.That(harness.FailureCapture.Items.Count).IsEqualTo(1);
    var failure = harness.FailureCapture.Items.Single().failure;
    await Assert.That(failure.MessageId).IsEqualTo(refusedWork);
    await Assert.That(failure.Reason).IsEqualTo(MessageFailureReason.SerializerRegistrationMissing);
    await Assert.That(failure.Error).Contains("is missing Customer", StringComparison.Ordinal);
  }

  /// <summary>
  /// #3374: the database queues a message for every perspective that applies a type standing for it. When another local type
  /// is the one that reads it, this row has nothing to apply; left alone, it was leased again forever.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RowAnotherLocalTypeReads_IsCompletedWithoutApplyingAsync(CancellationToken cancellationToken) {
    MessageRepresentations.Registered.Register(new("Elsewhere.Drain.ReadAsAnother, Elsewhere.Contracts", 1, typeof(DrainDeepEvent), [], []));
    var streamId = Guid.CreateVersion7();
    var anothersWork = Guid.CreateVersion7();
    var unknownWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, Guid.CreateVersion7(), anothersWork) with { EventType = "Elsewhere.Drain.ReadAsAnother, Elsewhere.Contracts" },
      _raw(streamId, Guid.CreateVersion7(), unknownWork) with { EventType = "Contracts.EventFromANewerVersion, Contracts" }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([]);
    var runner = new DrainRunner();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(TimeSpan.FromSeconds(25), anothersWork);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([anothersWork])
      .Because("a type nothing here stands for may be one a newer instance knows, and is left for it");
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0);
  }

  /// <summary>
  /// #2837: the database queues an event for every perspective that applies what a converter may make of it. The converter
  /// can decline one, and that row has nothing to apply. One whose event could not be read is this service's to fail, and a
  /// store that skips such an event only logs it, so both come back the same way: as no event.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RowAConverterDeclined_IsCompleted_AndOneItsTypeCouldNotReadIsFailedAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (declinedWork, skippedWork, brokenWork) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (declined, broken) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var replaced = TypeNameFormatter.Format(typeof(ReplacedByDeepEvent));
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, declined, declinedWork) with { EventType = replaced },
      _raw(streamId, Guid.CreateVersion7(), skippedWork) with { EventType = replaced },
      _raw(streamId, broken, brokenWork) with { EventType = replaced }]);
    var eventStore = new DrainEventStore { ThrowForEventIds = [broken] };
    // The read of each row that does not throw, without the type the converter declined, and then the one that asks for it.
    eventStore.EnqueueDeserialized([]);
    eventStore.EnqueueDeserialized([]);
    eventStore.EnqueueDeserialized([_envelope(declined, new ReplacedByDeepEvent())]);
    var runner = new DrainRunner();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), upcasters: new MessageUpcasterPipeline([new DecliningConverter()]));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.FailureCapture.WaitForCountAsync(2, cancellationToken);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(TimeSpan.FromSeconds(10), declinedWork);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([declinedWork]).Because("left alone, it was leased again forever");
    await Assert.That(harness.FailureCapture.Items.Select(i => i.failure.MessageId)).IsEquivalentTo([skippedWork, brokenWork]).Because("completed, they would be lost");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0);
  }

  /// <summary>#3375: the same for an event a perspective can't read: it waits for the build that knows its version.</summary>
  [Test]
  [Timeout(30000)]
  [Arguments("""{"cv":{"v":2}}""", MessageFailureReason.WrittenByALaterVersion)]
  [Arguments("""{"cv":{"v":1}}""", MessageFailureReason.SerializationError)]
  [Arguments(null, MessageFailureReason.SerializationError)]
  public async Task DrainMode_RowOfALaterVersionThatCanNotBeRead_WaitsForTheNextDeployAsync(
      string? metadata, MessageFailureReason expected, CancellationToken cancellationToken) {
    var (streamId, work) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, Guid.CreateVersion7(), work) with { Metadata = metadata }]);
    var (worker, harness, _) = _createWorker(coordinator, new DrainEventStore { ThrowOnDeserialize = true }, _registry(new DrainRunner()));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.FailureCapture.WaitForCountAsync(1, cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var (_, failure) = harness.FailureCapture.Items.Single();
    await Assert.That(failure.MessageId).IsEqualTo(work);
    await Assert.That(failure.Reason).IsEqualTo(expected);
  }

  /// <summary>
  /// #3375: what waits for a later build is held at its first failure, and the events after it go on. Retried until its
  /// attempts ran out it was filed as one of too many attempts, which no build's start releases.
  /// </summary>
  [Test]
  [Timeout(30000)]
  [Arguments(true, MessageFailureReason.WrittenByALaterVersion)]
  [Arguments(false, MessageFailureReason.SerializerRegistrationMissing)]
  public async Task DrainMode_RowThatWaitsForALaterBuild_IsHeldAtItsFirstFailure_AndTheNextEventIsAppliedAsync(
      bool isLater, MessageFailureReason expected, CancellationToken cancellationToken) {
    var (streamId, waitingEvent, waitingWork, nextEvent) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    const string unheld = "Elsewhere.Drain.Unheld, Elsewhere.Contracts";
    var waiting = _raw(streamId, waitingEvent, waitingWork);
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      isLater ? waiting with { Metadata = """{"cv":{"v":2}}""" } : waiting with { EventType = unheld },
      _raw(streamId, nextEvent, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore {
      ThrowForEventIds = [waitingEvent],
      Failure = () => isLater ? new System.Text.Json.JsonException("Total is no number") : new MessageRepresentationRefusedException(unheld, ["it is missing Customer"]),
    };
    eventStore.EnqueueDeserialized([_envelope(nextEvent, new DrainDeepEvent("next"))]);
    var (runner, store) = (new DrainRunner(), new HeldRows());
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), deadLetterStore: store);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(runner.ReceivedBatches.SelectMany(b => b)).IsEquivalentTo([nextEvent]);
    await Assert.That(store.Moves).IsEquivalentTo([(DeadLetterSourceTable.PERSPECTIVE_EVENTS, waitingWork, expected)]);
    await Assert.That(harness.FailureCapture.Items).IsEmpty().Because("a row that is held has no attempt to count");
  }

  /// <summary>A row that can't be held now is failed instead, so it is tried again rather than lost.</summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RowThatWaitsForALaterBuild_IsFailed_WhenItCanNotBeHeldAsync(CancellationToken cancellationToken) {
    var (streamId, work) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, Guid.CreateVersion7(), work) with { Metadata = """{"cv":{"v":2}}""" }]);
    var (worker, harness, _) = _createWorker(coordinator, new DrainEventStore { ThrowOnDeserialize = true }, _registry(new DrainRunner()),
      deadLetterStore: new HeldRows { IsDown = true });

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.FailureCapture.WaitForCountAsync(1, cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    var (_, failure) = harness.FailureCapture.Items.Single();
    await Assert.That((failure.MessageId, failure.Reason)).IsEqualTo((work, MessageFailureReason.WrittenByALaterVersion));
  }

  private sealed class HeldRows : IDeadLetterStore {
    public List<(string Table, Guid Row, MessageFailureReason Reason)> Moves { get; } = [];
    public bool IsDown { get; init; }

    public Task<Guid?> MoveAsync(Guid deadLetterId, string sourceTable, Guid sourceId, MessageFailureReason failureReason, string? errorText,
        Guid instanceId, string generation, CancellationToken ct = default) {
      if (IsDown) {
        throw new InvalidOperationException("the database is down");
      }
      Moves.Add((sourceTable, sourceId, failureReason));
      return Task.FromResult<Guid?>(deadLetterId);
    }
  }

  private sealed record ReplacedByDeepEvent : IEvent;

  private sealed class DecliningConverter : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(ReplacedByDeepEvent)];
    public IReadOnlyList<Type> TargetTypes => [typeof(DrainDeepEvent)];
    public bool CanUpcast(IEvent storedEvent) => false;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_CollectiveRowsNoHandlerHereApplies_AreCompletedWithoutApplying_WarnedOncePerTypeAndCountedAsync(
      CancellationToken cancellationToken) {
    // #2142: a service stores a collective event it has no [CollectiveApplyFor] handler for (it consumes other events
    // of the same namespace), and the store still routes it to the __collective__ sink. Its type is not among this
    // service's event types, so it is never read; left alone, it was claimed and re-offered on every poll, for days,
    // and the oldest such rows crowded every other perspective row out of the claim. Nothing here applies it, so it
    // is completed like an event no perspective consumes, and said so once per type per batch.
    const string architectureType = "Contracts.ArchitectureAppliedCollectiveEvent, Contracts";
    const string overlayType = "Contracts.OverlayAppliedCollectiveEvent, Contracts";
    var firstStream = Guid.CreateVersion7();
    var secondStream = Guid.CreateVersion7();
    var thirdStream = Guid.CreateVersion7();
    var firstWork = Guid.CreateVersion7();
    var secondWork = Guid.CreateVersion7();
    var overlayWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(firstStream, Guid.CreateVersion7(), firstWork, perspectiveName: CollectiveRouting.SINK_PERSPECTIVE_NAME)
        with { EventType = architectureType },
      _raw(secondStream, Guid.CreateVersion7(), secondWork, perspectiveName: CollectiveRouting.SINK_PERSPECTIVE_NAME)
        with { EventType = architectureType },
      _raw(thirdStream, Guid.CreateVersion7(), overlayWork, perspectiveName: CollectiveRouting.SINK_PERSPECTIVE_NAME)
        with { EventType = overlayType }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([]);
    var runner = new DrainRunner();
    var logger = new FakeLogger<PerspectiveWorker>();
    using var factory = new Whizbang.Core.Tests.Observability.TestMeterFactory();
    var compositeMetrics = new CompositeMetrics(new WhizbangMetrics(factory));

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), logger: logger, compositeMetrics: compositeMetrics);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(firstStream, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(TimeSpan.FromSeconds(25), firstWork, secondWork, overlayWork);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([firstWork, secondWork, overlayWork])
      .Because("nothing on this service applies them, so they are completed and the claim stops re-offering them");
    await Assert.That(harness.FailureCapture.Items).IsEmpty()
      .Because("a collective event no handler applies is not a failure to retry or dead-letter");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0);
    var meter = factory.CreatedMeters.Single(m => m.Name == CompositeMetrics.METER_NAME);
    await Assert.That(Whizbang.Core.Tests.Observability.ProbeMeterReader.ReadTotal(meter, "whizbang.collectives.unhandled"))
      .IsEqualTo(3);
    var warnings = logger.Collector.GetSnapshot().Where(r => r.Id.Id == UNHANDLED_COLLECTIVE_ROWS_EVENT_ID).ToList();
    await Assert.That(warnings.Count).IsEqualTo(2).Because("one line per collective event type per batch, with its count");
    await Assert.That(warnings.All(w => w.Level == LogLevel.Warning)).IsTrue();
    var architecture = warnings.Single(w => w.Message.Contains(architectureType, StringComparison.Ordinal));
    await Assert.That(architecture.Message).Contains("DeepPathDrainTest", StringComparison.Ordinal);
    await Assert.That(architecture.Message).Contains("completed 2 __collective__ row(s) without applying", StringComparison.Ordinal);
    await Assert.That(architecture.Message).Contains(firstStream.ToString(), StringComparison.Ordinal);
    await Assert.That(architecture.Message).Contains("no local collective handler", StringComparison.Ordinal);
    await Assert.That(architecture.Message).Contains("perspective rebuild applies", StringComparison.Ordinal);
    var overlay = warnings.Single(w => w.Message.Contains(overlayType, StringComparison.Ordinal));
    await Assert.That(overlay.Message).Contains("completed 1 __collective__ row(s)", StringComparison.Ordinal);
    await Assert.That(overlay.Message).Contains(thirdStream.ToString(), StringComparison.Ordinal);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_UnhandledCollectiveRowFetchedWithAReadableEvent_IsCompleted_AndTheEventAppliedAsync(
      CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var goodEvent = Guid.CreateVersion7();
    var sinkWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, goodEvent, Guid.CreateVersion7()),
      _raw(Guid.CreateVersion7(), Guid.CreateVersion7(), sinkWork, perspectiveName: CollectiveRouting.SINK_PERSPECTIVE_NAME)
        with { EventType = "Contracts.ArchitectureAppliedCollectiveEvent, Contracts" }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(goodEvent, new DrainDeepEvent("good"))]);
    var runner = new DrainRunner();

    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await harness.CompletionCapture.WaitForAnyEventWorkIdAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.CompletionCapture.EventWorkIds).Contains(sinkWork);
    await Assert.That(runner.ReceivedBatches.SelectMany(b => b)).IsEquivalentTo([goodEvent]);
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_HostWithNoPerspectiveRegistry_CompletesTheCollectiveRowsItsClaimLeases_WarnedAndCountedAsync(
      CancellationToken cancellationToken) {
    // #2142 follow-up: a service with no perspectives of its own has no perspective registry, yet it stores the
    // collective events of the namespaces it subscribes to and the store routes each to the __collective__ sink. The
    // claim leases those rows and hands their streams to the drain like any other, but the worker parked when it found
    // no registry, so nothing ever read the drain channel: the rows were leased in batches, re-offered, released and
    // leased again, for days, with no line in the log. The drain is the one place that concludes such a row, so it has
    // to run on this host too.
    const string architectureType = "Contracts.ArchitectureAppliedCollectiveEvent, Contracts";
    var streamId = Guid.CreateVersion7();
    var firstWork = Guid.CreateVersion7();
    var secondWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, Guid.CreateVersion7(), firstWork, perspectiveName: CollectiveRouting.SINK_PERSPECTIVE_NAME)
        with { EventType = architectureType },
      _raw(streamId, Guid.CreateVersion7(), secondWork, perspectiveName: CollectiveRouting.SINK_PERSPECTIVE_NAME)
        with { EventType = architectureType }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([]);
    var logger = new FakeLogger<PerspectiveWorker>();
    using var factory = new Whizbang.Core.Tests.Observability.TestMeterFactory();
    var compositeMetrics = new CompositeMetrics(new WhizbangMetrics(factory));

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(new DrainRunner()), logger: logger, compositeMetrics: compositeMetrics,
      withoutRegistry: true);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(TimeSpan.FromSeconds(25), firstWork, secondWork);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([firstWork, secondWork])
      .Because("nothing on a host with no perspectives applies a collective event, so its rows are completed");
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
    var meter = factory.CreatedMeters.Single(m => m.Name == CompositeMetrics.METER_NAME);
    await Assert.That(Whizbang.Core.Tests.Observability.ProbeMeterReader.ReadTotal(meter, "whizbang.collectives.unhandled"))
      .IsEqualTo(2);
    var warning = logger.Collector.GetSnapshot().Single(r => r.Id.Id == UNHANDLED_COLLECTIVE_ROWS_EVENT_ID);
    await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(warning.Message).Contains("completed 2 __collective__ row(s) without applying", StringComparison.Ordinal);
    await Assert.That(logger.Collector.GetSnapshot().Any(r => r.Message.StartsWith("Drain mode", StringComparison.Ordinal)))
      .IsFalse().Because("concluding the rows is the whole of the drain's work here, not a skipped or empty batch");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_HostWithAnEmptyPerspectiveRegistry_CompletesTheCollectiveRowsItsClaimLeasesAsync(
      CancellationToken cancellationToken) {
    // The same host with a registry that lists no perspective (every perspective removed): the drain skipped every
    // batch with a warning and concluded nothing, so the collective rows looped there too.
    var streamId = Guid.CreateVersion7();
    var sinkWork = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, Guid.CreateVersion7(), sinkWork, perspectiveName: CollectiveRouting.SINK_PERSPECTIVE_NAME)
        with { EventType = "Contracts.ArchitectureAppliedCollectiveEvent, Contracts" }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([]);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, new MultiRunnerRegistry([]));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForAnyEventWorkIdAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([sinkWork]);
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_HostWithNoEventStore_SkipsTheFetch_AndSaysWhyAsync(CancellationToken cancellationToken) {
    // Only a missing event store stops the drain before its fetch now: nothing could read what the fetch leases. The
    // skip is said once per batch, with how many streams it held.
    var streamId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    using var logger = new EventIdSignalingLogger(DRAIN_SKIPPED_NO_EVENT_STORE_EVENT_ID);

    var (worker, harness, _) = _createWorker(
      coordinator, new DrainEventStore(), _registry(new DrainRunner()), logger: logger, withoutEventStore: true);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    var message = await logger.Logged.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(message).Contains("for 1 stream(s): no event store is registered", StringComparison.Ordinal);
    await Assert.That(coordinator.GetStreamEventsCallCount).IsEqualTo(0)
      .Because("the fetch leases rows, and without a store nothing here could read them");
  }

  /// <summary>Completes <see cref="Logged"/> with the message of the first entry logged under one EventId.</summary>
  private sealed class EventIdSignalingLogger(int awaitedEventId) : ILogger<PerspectiveWorker>, IDisposable {
    private readonly TaskCompletionSource<string> _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string> Logged => _logged.Task;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (eventId.Id == awaitedEventId) {
        _logged.TrySetResult(formatter(state, exception));
      }
    }
    public void Dispose() => _logged.TrySetCanceled();
  }
}
