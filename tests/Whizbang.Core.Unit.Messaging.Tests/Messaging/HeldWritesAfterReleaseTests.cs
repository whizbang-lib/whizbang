// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2944: work a receptor body starts and that outlives it (a <c>Task.Run</c>, a timer, a token registration, a singleton
/// built in the body) captures the body's execution context, held-writes collector included. Once the body returns and
/// its held writes are released, that collector is never a write target again: a later write goes to the nearest unit of
/// work still open around it, or, with none, through the outbox as a write outside any unit does. It is never dropped.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CommandRefusal.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>fundamentals/receptors/command-refusal#work-that-outlives-the-receptor</docs>
[Category("Messaging")]
public class HeldWritesAfterReleaseTests {
  private sealed record LateProbe(string Value) : ICommand;

  [Test]
  public async Task DetachedWork_AfterTheBodyReleased_SeesNoCollectorSoItsWriteGoesThroughAsync(CancellationToken cancellationToken) {
    var bodyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var seenAfterRelease = new TaskCompletionSource<DispatchOutboxCollector?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var released = new List<OutboxMessage>();
    var inBody = _outbox("in-body");

    await CommandRefusal.HoldingWritesAsync(
      0,
      state => {
        DispatchOutboxCollector.Current!.Add(inBody);
        _ = Task.Run(async () => {
          await bodyReturned.Task;
          seenAfterRelease.SetResult(DispatchOutboxCollector.Current);
        }, CancellationToken.None);
        return ValueTask.FromResult(true);
      },
      (_, held) => {
        released.AddRange(held);
        return ValueTask.CompletedTask;
      });
    bodyReturned.SetResult();

    await Assert.That(await seenAfterRelease.Task.WaitAsync(cancellationToken)).IsNull()
      .Because("a released collector is never a write target, so the dispatcher writes the late write through the outbox");
    await Assert.That(released).IsEquivalentTo([inBody]);
  }

  [Test]
  public async Task DetachedWork_AfterTheBodyAndItsOuterUnitReleased_SeesNoCollectorAsync(CancellationToken cancellationToken) {
    var bothReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var seen = new TaskCompletionSource<DispatchOutboxCollector?>(TaskCreationOptions.RunContinuationsAsynchronously);

    using (DispatchOutboxCollector.BeginCollecting()) {
      await CommandRefusal.HoldingWritesAsync(
        0,
        state => {
          _ = Task.Run(async () => {
            await bothReturned.Task;
            seen.SetResult(DispatchOutboxCollector.Current);
          }, CancellationToken.None);
          return ValueTask.FromResult(true);
        },
        (_, _) => ValueTask.CompletedTask);
    }
    bothReturned.SetResult();

    await Assert.That(await seen.Task.WaitAsync(cancellationToken)).IsNull()
      .Because("with every unit around it released, a late write goes through the outbox");
  }

  [Test]
  public async Task Add_OnACollectorWhoseUnitEnded_WithNothingOpen_FailsLoudlyAsync() {
    var ended = DispatchOutboxCollector.BeginCollecting();
    ended.Dispose();

    var thrown = await Assert.That(() => ended.Collector.Add(_outbox("late"))).ThrowsExactly<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains("dispatcher")
      .Because("a write the collector cannot take must never report success and disappear");
    await Assert.That(ended.Collector.Collected).IsEmpty();
  }

  [Test]
  public async Task DetachedWork_StartedUnderSuppressFlow_SeesNoCollectorAsync(CancellationToken cancellationToken) {
    var seen = new TaskCompletionSource<DispatchOutboxCollector?>(TaskCreationOptions.RunContinuationsAsynchronously);

    await CommandRefusal.HoldingWritesAsync(
      0,
      state => {
        using (ExecutionContext.SuppressFlow()) {
          _ = Task.Run(() => seen.SetResult(DispatchOutboxCollector.Current), CancellationToken.None);
        }
        return ValueTask.FromResult(true);
      },
      (_, _) => ValueTask.CompletedTask);

    await Assert.That(await seen.Task.WaitAsync(cancellationToken)).IsNull();
  }

  [Test]
  [Arguments(LifecycleStage.PostAllPerspectivesDetached)]
  [Arguments(LifecycleStage.PostLifecycleDetached)]
  [Arguments(LifecycleStage.PostInboxDetached)]
  [Arguments(LifecycleStage.PostAllPerspectivesInline)]
  public async Task ReceptorInvoker_WorkTheBodyStarted_SeesNoCollectorAfterItReturnsAsync(LifecycleStage stage, CancellationToken cancellationToken) {
    var strategy = new RecordingStrategy();
    var inBody = _outbox("in-body");
    var bodyReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var seenAfterReturn = new TaskCompletionSource<DispatchOutboxCollector?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var registry = new OneStageRegistry(stage, new ReceptorInfo(typeof(LateProbe), "starts-work", (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(inBody);
      _ = Task.Run(async () => {
        await bodyReturned.Task;
        seenAfterReturn.SetResult(DispatchOutboxCollector.Current);
      }, CancellationToken.None);
      return ValueTask.FromResult<object?>(null);
    }));
    await using var provider = new ServiceCollection().AddSingleton<IWorkCoordinatorStrategy>(strategy).BuildServiceProvider();
    var invoker = new ReceptorInvoker(registry, provider);

    await invoker.InvokeAsync(_envelope(), stage, cancellationToken: cancellationToken);
    bodyReturned.SetResult();

    await Assert.That(await seenAfterReturn.Task.WaitAsync(cancellationToken)).IsNull()
      .Because("the receptor's handling is over, so a write from work it started is written through");
    await Assert.That(strategy.Queued).IsEquivalentTo([inBody]);
  }

  // ========================================
  // Helpers
  // ========================================

  private static MessageEnvelope<LateProbe> _envelope() =>
    new() {
      MessageId = MessageId.New(),
      Payload = new LateProbe("probe"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

  private static OutboxMessage _outbox(string id) => new() {
    MessageId = (Guid)TrackedGuid.New(),
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse($"{{\"id\":\"{id}\"}}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
    MessageType = "TestApp.E, TestApp",
  };

  private sealed class OneStageRegistry(LifecycleStage registeredAt, ReceptorInfo receptor) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(LateProbe) && stage == registeredAt ? [receptor] : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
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
      Task.FromResult(new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] });
  }
}
