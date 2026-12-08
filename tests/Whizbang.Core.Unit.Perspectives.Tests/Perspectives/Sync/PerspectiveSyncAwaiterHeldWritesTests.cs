// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Diagnostics;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.Sync;

/// <summary>
/// A receptor's outbox writes are held until it returns (#2653), so a receptor that publishes and then waits, inside
/// its own body, for what it published to be applied would wait out its whole timeout. The awaiter refuses that wait
/// at once with a message that says why, on every wait it offers; a wait for anything not held is unchanged.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/Sync/PerspectiveSyncAwaiter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
[Category("Perspectives")]
public class PerspectiveSyncAwaiterHeldWritesTests {
  private sealed class HeldPerspective;
  private sealed class HeldEvent;

  // A wait that does not fail fast reaches its token: an already-canceled one ends it at once with a cancellation, or it
  // returns. The guard throws before the wait looks at the token, so only a fail-fast wait throws the reason, and no
  // version of the code can make a test wait.
  private static readonly TimeSpan _neverEnding = TimeSpan.FromDays(1);
  private static readonly CancellationToken _canceled = new(canceled: true);

  [Test]
  public async Task WaitForAppliedAsync_ForAnEventStillHeld_FailsAtOnceSayingWhyAsync() {
    var eventId = (Guid)TrackedGuid.New();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(eventId, Guid.CreateVersion7()));

    var thrown = await Assert.That(async () => await _awaiter().WaitForAppliedAsync(typeof(HeldPerspective), eventId, _neverEnding, _canceled))
      .ThrowsExactly<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(eventId.ToString()).And.Contains("held");
  }

  [Test]
  public async Task WaitForAppliedAsync_ForAStreamPositionOnAHeldStream_FailsAtOnceAsync() {
    var streamId = Guid.CreateVersion7();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));

    await Assert.That(async () => await _awaiter().WaitForAppliedAsync(typeof(HeldPerspective), streamId, 1, _neverEnding, _canceled))
      .ThrowsExactly<InvalidOperationException>();
  }

  [Test]
  public async Task WaitForStreamAsync_OnAHeldStream_FailsAtOnceAsync() {
    var streamId = Guid.CreateVersion7();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));

    await Assert.That(async () => await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), streamId, null, _neverEnding, ct: _canceled))
      .ThrowsExactly<InvalidOperationException>();
  }

  [Test]
  public async Task WaitAsync_ForAnEmittedEventStillHeld_FailsAtOnceAsync() {
    var eventId = (Guid)TrackedGuid.New();
    var streamId = Guid.CreateVersion7();
    var scoped = new ScopedEventTracker();
    scoped.TrackEmittedEvent(streamId, typeof(HeldEvent), eventId);
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(eventId, streamId));

    await Assert.That(async () => await _awaiter(scoped).WaitAsync(typeof(HeldPerspective),
        new PerspectiveSyncOptions { Filter = new AllPendingFilter(), Timeout = _neverEnding }, _canceled))
      .ThrowsExactly<InvalidOperationException>();
  }

  [Test]
  public async Task WaitForStreamAsync_OnAStreamAnOuterStepHolds_FailsAtOnceAsync() {
    // A receptor that publishes and then invokes another locally: the nested receptor's wait is for a write the outer
    // one holds until it returns, which is after the nested wait, so the wait could never finish either.
    var streamId = Guid.CreateVersion7();
    using var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));
    using var nested = DispatchOutboxCollector.BeginCollecting();

    await Assert.That(async () => await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), streamId, null, _neverEnding, ct: _canceled))
      .ThrowsExactly<InvalidOperationException>();
  }

  [Test]
  public async Task WaitForAppliedAsync_ForAnEventAnOuterStepHolds_FailsAtOnceAsync() {
    var eventId = (Guid)TrackedGuid.New();
    using var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_outbox(eventId, Guid.CreateVersion7()));
    using var nested = DispatchOutboxCollector.BeginCollecting();
    nested.Collector.Add(_outbox((Guid)TrackedGuid.New(), Guid.CreateVersion7()));

    await Assert.That(async () => await _awaiter().WaitForAppliedAsync(typeof(HeldPerspective), eventId, _neverEnding, _canceled))
      .ThrowsExactly<InvalidOperationException>();
  }

  [Test]
  public async Task WaitForStreamAsync_NoStepInTheChainHoldsTheStream_WaitsAsBeforeAsync() {
    using var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_outbox((Guid)TrackedGuid.New(), Guid.CreateVersion7()));
    using var nested = DispatchOutboxCollector.BeginCollecting();
    nested.Collector.Add(_outbox((Guid)TrackedGuid.New(), Guid.CreateVersion7()));

    var result = await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), Guid.CreateVersion7(), null, _neverEnding);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents);
  }

  [Test]
  public async Task WaitForStreamAsync_AnotherStreamIsHeld_WaitsAsBeforeAsync() {
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), Guid.CreateVersion7()));

    var result = await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), Guid.CreateVersion7(), null, _neverEnding);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents);
  }

  [Test]
  public async Task WaitForStreamAsync_ForAnEventNotHeldOnAHeldStream_FailsAtOnceAsync() {
    var streamId = Guid.CreateVersion7();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));

    await Assert.That(async () => await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), streamId, null, _neverEnding,
        eventIdToAwait: (Guid)TrackedGuid.New(), ct: _canceled))
      .ThrowsExactly<InvalidOperationException>()
      .Because("the stream the wait is on still has a held write, whatever event it names");
  }

  [Test]
  public async Task WaitForStreamAsync_HeldMessageHasNoStream_WaitsAsBeforeAsync() {
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId: null));

    var result = await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), Guid.CreateVersion7(), null, _neverEnding);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents);
  }

  [Test]
  public async Task WaitForStreamAsync_NothingHeld_WaitsAsBeforeAsync() {
    var result = await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), Guid.CreateVersion7(), null, _neverEnding);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents);
  }

  [Test]
  public async Task WaitAsync_EmittedEventsNoneHeld_WaitsAsBeforeAsync() {
    var scoped = new ScopedEventTracker();
    scoped.TrackEmittedEvent(Guid.CreateVersion7(), typeof(HeldEvent), (Guid)TrackedGuid.New());
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), Guid.CreateVersion7()));

    var result = await _awaiter(scoped, new AnsweringSyncTracker()).WaitAsync(typeof(HeldPerspective),
      new PerspectiveSyncOptions { Filter = new AllPendingFilter(), Timeout = _neverEnding });

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.Synced);
  }

  [Test]
  public async Task WaitForStreamAsync_FromWorkAReleasedStepStarted_DoesNotTreatItsReleasedWritesAsHeldAsync(CancellationToken cancellationToken) {
    // #2944: work the step started outlives it and still carries its collector; once the step released its writes,
    // nothing it held is held any more, so a wait for them is an ordinary wait.
    var streamId = Guid.CreateVersion7();
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));
    var detached = Task.Run(async () => {
      await released.Task;
      return await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), streamId, null, _neverEnding);
    }, CancellationToken.None);
    holding.Dispose();
    released.SetResult();

    var result = await detached.WaitAsync(cancellationToken);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents);
  }

  [Test]
  public async Task WaitForStreamAsync_InAStepNestedInAReleasedOne_DoesNotTreatTheReleasedWritesAsHeldAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var nestedOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox((Guid)TrackedGuid.New(), streamId));
    var detached = Task.Run(async () => {
      using var nested = DispatchOutboxCollector.BeginCollecting();
      nestedOpen.SetResult();
      await released.Task;
      return await _awaiter().WaitForStreamAsync(typeof(HeldPerspective), streamId, null, _neverEnding);
    }, CancellationToken.None);
    await nestedOpen.Task.WaitAsync(cancellationToken);
    holding.Dispose();
    released.SetResult();

    var result = await detached.WaitAsync(cancellationToken);

    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents)
      .Because("the step around the nested one already released what it held");
  }

  [Test]
  public async Task Receptor_PublishesThenAwaitsItInsideItsBody_TheStageFailsFastWithTheReasonAsync() {
    // End to end: a detached-stage receptor (the stage a receptor without [FireAt] runs at) queues an event, then waits
    // for it to be applied. Its writes are held until it returns, so the wait fails at once with the reason instead of
    // running out its timeout; the stage then fails like any receptor that throws.
    var eventId = (Guid)TrackedGuid.New();
    var awaiter = _awaiter();
    var registry = new OneReceptorRegistry(new ReceptorInfo(typeof(HeldCommand), "publish-then-wait", async (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(_outbox(eventId, Guid.CreateVersion7()));
      await awaiter.WaitForAppliedAsync(typeof(HeldPerspective), eventId, _neverEnding, _canceled);
      return null;
    }));
    await using var provider = new ServiceCollection().AddSingleton<IWorkCoordinatorStrategy>(new NoOpStrategy()).BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    var thrown = await Assert.That(async () => await invoker.InvokeAsync(_envelope(), LifecycleStage.PostInboxDetached))
      .ThrowsExactly<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains("held");
  }

  // ========================================
  // Helpers
  // ========================================

  private sealed record HeldCommand(string Value) : ICommand;

  private static PerspectiveSyncAwaiter _awaiter(IScopedEventTracker? scoped = null, ISyncEventTracker? syncTracker = null) =>
    new(
      coordinator: new MockWorkCoordinator(),
      clock: new DebuggerAwareClock(new DebuggerAwareClockOptions { Mode = DebuggerDetectionMode.Disabled }),
      logger: NullLogger<PerspectiveSyncAwaiter>.Instance,
      syncEventTracker: syncTracker ?? new SyncEventTracker(),
      tracker: scoped ?? new ScopedEventTracker(),
      lifecycleContextAccessor: new AsyncLocalLifecycleContextAccessor());

  private static MessageEnvelope<HeldCommand> _envelope() => new() {
    MessageId = MessageId.New(),
    Payload = new HeldCommand("probe"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox }
  };

  private static OutboxMessage _outbox(Guid messageId, Guid? streamId) => new() {
    MessageId = messageId,
    StreamId = streamId,
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
    MessageType = "TestApp.E, TestApp",
  };

  /// <summary>Answers every wait at once as processed.</summary>
  private sealed class AnsweringSyncTracker : ISyncEventTracker {
    public void TrackEvent(Type eventType, Guid eventId, Guid streamId, string perspectiveName) { }
    public IReadOnlyList<TrackedSyncEvent> GetPendingEvents(Guid streamId, string perspectiveName, Type[]? eventTypes = null) => [];
    public void MarkProcessed(IEnumerable<Guid> eventIds) { }
    public IReadOnlyList<Guid> GetAllTrackedEventIds() => [];
    public Task<bool> WaitForEventsAsync(IReadOnlyList<Guid> eventIds, TimeSpan timeout, Guid? awaiterId = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(true);
    public void MarkProcessedByPerspective(IEnumerable<Guid> eventIds, string perspectiveName) { }
    public Task<bool> WaitForPerspectiveEventsAsync(IReadOnlyList<Guid> eventIds, string perspectiveName, TimeSpan timeout, Guid? awaiterId = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(true);
    public Task<bool> WaitForAllPerspectivesAsync(IReadOnlyList<Guid> eventIds, TimeSpan timeout, Guid? awaiterId = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(true);
    public void UnregisterAwaiter(Guid awaiterId) { }
    public int CleanupStaleEntries(TimeSpan maxAge) => 0;
    public void MarkPerspectiveStreamProcessed(string perspectiveName, Guid streamId) { }
  }

  private sealed class OneReceptorRegistry(ReceptorInfo receptor) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(HeldCommand) && stage == LifecycleStage.PostInboxDetached ? [receptor] : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  private sealed class NoOpStrategy : IWorkCoordinatorStrategy {
    public void QueueOutboxMessage(OutboxMessage message) { }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] });
  }
}
