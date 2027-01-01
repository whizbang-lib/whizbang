// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>An item's command, as a saga's fan-out sends one for each item.</summary>
/// <param name="SagaId">The run the item belongs to.</param>
/// <param name="EntityId">The run's entity.</param>
/// <param name="Item">The item.</param>
/// <param name="Finish">Whether the handler finishes the item (records it completed) or starts it.</param>
public sealed record RunProbeItem(Guid SagaId, Guid EntityId, string Item, bool Finish) : ICommand;

/// <summary>
/// The item's handler as a saga's item handlers are written: it does the item's work (here, queuing one outbox message
/// that stands for the item's effect), then reports the item to the saga service.
/// </summary>
/// <param name="services">The scope's services.</param>
[Whizbang.Core.Messaging.FireAt(LifecycleStage.PostInboxInline)]
public sealed class RunProbeItemReceptor(IServiceProvider services) : IReceptor<RunProbeItem> {
  /// <inheritdoc />
  public async ValueTask HandleAsync(RunProbeItem message, CancellationToken cancellationToken = default) {
    var host = services.GetRequiredService<SagaRefusalHost>();
    var ctx = new SagaContext(message.SagaId, message.EntityId);
    if (!message.Finish) {
      await host.Saga.UpdateItemAsync(ctx, message.Item, SagaItemState.Running, null, cancellationToken);
      return;
    }
    DispatchOutboxCollector.Current!.Add(SagaRefusalHost.Effect(message.SagaId));
    await host.Saga.UpdateItemAsync(ctx, message.Item, SagaItemState.Completed, null, cancellationToken);
  }
}

/// <summary>The saga service and its claim store, as one host holds them.</summary>
internal sealed class SagaRefusalHost {
  public SagaRefusalHost() {
    Emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero))));
    Saga = new ProbeSagaService(Emitter, [], new SagaOptions { TimeProvider = Emitter.Claims.Clock });
  }

  public ClaimTableEmitter Emitter { get; }

  public ProbeSagaService Saga { get; }

  /// <summary>The outbox message an item's work queues: its effect, which must never land once the run is final.</summary>
  public static OutboxMessage Effect(Guid sagaId) {
    var id = (Guid)TrackedGuid.New();
    return new OutboxMessage {
      MessageId = id,
      MessageType = "Tests.ItemEffect, Tests",
      StreamId = sagaId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
      },
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement, System.Text.Json]], Whizbang.Core",
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(id), Hops = [] },
    };
  }
}

/// <summary>
/// An item that starts or finishes after its run is final is refused as a command (#2691, decision 5 of the
/// closing-the-books design): handled at the inbox stage through the real receptor registry and invoker, it completes
/// without throwing (so no worker retries it or dead-letters it), the sender is told <see cref="CommandRefused"/> with
/// code <c>saga-run-closed</c>, and what the item's handler queued before reporting is dropped.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaRunClosedException.cs</code-under-test>
[Category("Integration")]
[Category("Saga")]
public class SagaRefusalTests {

  /// <summary>
  /// An item starting after the run's ending was decided is refused: the invocation ends without an exception for a
  /// worker to retry or dead-letter, the sender is told why, and the saga records no start.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-final-run-refuses-new-work</docs>
  [Test]
  public async Task ItemStart_AfterFinality_IsRefusedWithoutRetryOrDeadLetterAsync() {
    var host = new SagaRefusalHost();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await host.Emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(ProbeSaga.SagaName, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);
    var (strategy, cascader) = (new RecordingStrategy(), new RecordingCascader());

    await _deliverAsync(host, strategy, cascader, new RunProbeItem(ctx.SagaId, ctx.EntityId, "a", Finish: false));

    var refused = await Assert.That(cascader.Cascaded.Single()).IsTypeOf<CommandRefused>();
    await Assert.That(refused!.Code).IsEqualTo(SagaRunClosedException.CODE);
    await Assert.That(host.Emitter.Published).IsEmpty().Because("the refused item records no start");
  }

  /// <summary>
  /// An item finishing after the run's ending was decided is refused, and the effect its handler queued before
  /// reporting never reaches the outbox: nothing it did lands after the compensators ran.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-final-run-refuses-new-work</docs>
  [Test]
  public async Task ItemCompleted_AfterFinality_DropsTheItemsQueuedWorkAsync() {
    var host = new SagaRefusalHost();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await host.Emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(ProbeSaga.SagaName, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);
    var (strategy, cascader) = (new RecordingStrategy(), new RecordingCascader());

    await _deliverAsync(host, strategy, cascader, new RunProbeItem(ctx.SagaId, ctx.EntityId, "a", Finish: true));

    var refused = await Assert.That(cascader.Cascaded.Single()).IsTypeOf<CommandRefused>();
    await Assert.That(refused!.Code).IsEqualTo(SagaRunClosedException.CODE);
    await Assert.That(strategy.Queued).IsEmpty().Because("the item's queued effect is dropped with the refusal");
    await Assert.That(host.Emitter.Published).IsEmpty();
  }

  /// <summary>
  /// The control: on an open run the same handler's effect reaches the outbox and the item is recorded, so the two
  /// tests above fail for the refusal and nothing else.
  /// </summary>
  [Test]
  public async Task ItemCompleted_OpenRun_ItsQueuedWorkReachesTheOutboxAsync() {
    var host = new SagaRefusalHost();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var (strategy, cascader) = (new RecordingStrategy(), new RecordingCascader());

    await _deliverAsync(host, strategy, cascader, new RunProbeItem(ctx.SagaId, ctx.EntityId, "a", Finish: true));

    await Assert.That(cascader.Cascaded).IsEmpty();
    await Assert.That(strategy.Queued.Select(m => m.MessageType)).IsEquivalentTo(["Tests.ItemEffect, Tests"]);
    await Assert.That(host.Emitter.Published.OfType<ProbeSaga.ItemCompletedEvent>().Count()).IsEqualTo(1);
  }

  private static async Task _deliverAsync(SagaRefusalHost host, RecordingStrategy strategy, RecordingCascader cascader, RunProbeItem command) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton(host);
    services.AddSingleton<IWorkCoordinatorStrategy>(strategy);
    global::Whizbang.Sagas.Component.Tests.Generated.DispatcherRegistrations.AddReceptors(services);
    global::Whizbang.Sagas.Component.Tests.Generated.DispatcherRegistrations.AddWhizbangReceptorRegistry(services);
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(provider.GetRequiredService<IReceptorRegistry>(), scope.ServiceProvider, cascader);
    await invoker.InvokeAsync(new MessageEnvelope<RunProbeItem> {
      MessageId = MessageId.New(),
      Payload = command,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    }, LifecycleStage.PostInboxInline);
  }

  private sealed class RecordingCascader : IEventCascader {
    private readonly List<object> _cascaded = [];
    public IReadOnlyList<object> Cascaded { get { lock (_cascaded) { return [.. _cascaded]; } } }
    public Task CascadeFromResultAsync(object result, IMessageEnvelope? sourceEnvelope, DispatchModes? receptorDefault = null, CancellationToken cancellationToken = default) {
      lock (_cascaded) {
        _cascaded.Add(result);
      }
      return Task.CompletedTask;
    }
  }

  private sealed class RecordingStrategy : IWorkCoordinatorStrategy {
    private readonly List<OutboxMessage> _queued = [];
    public IReadOnlyList<OutboxMessage> Queued { get { lock (_queued) { return [.. _queued]; } } }
    public void QueueOutboxMessage(OutboxMessage message) {
      lock (_queued) {
        _queued.Add(message);
      }
    }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
  }
}
