// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
/// The check every lens read by id runs when it finds nothing (#2783): inside a receptor handling that holds the write on
/// that stream it throws, naming the receptor and the held message; anywhere else it lets the "not found" stand.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
[Category("Messaging")]
public class HeldWriteReadTests {
  private const LifecycleStage STAGE = LifecycleStage.PreInboxInline;

  private sealed record CreateDraft(string Value) : ICommand;

  private sealed record DraftView;

  [Test]
  public async Task ThrowIfReadMissesAHeldWrite_InsideAReceptorHoldingTheStream_NamesTheReceptorAndTheHeldMessageAsync() {
    var streamId = Guid.CreateVersion7();
    var held = _outbox(streamId);
    Exception? thrown = null;
    var registry = new SingleReceptorRegistry(new ReceptorInfo(typeof(CreateDraft), "DraftReceptor", (_, _, _, _, _) => {
      DispatchOutboxCollector.Current!.Add(held);
      try {
        DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(streamId, typeof(DraftView));
      } catch (InvalidOperationException ex) {
        thrown = ex;
      }
      return ValueTask.FromResult<object?>(null);
    }));
    using var outer = DispatchOutboxCollector.BeginCollecting();
    await using var provider = new ServiceCollection().BuildServiceProvider();

    await new ReceptorInvoker(registry, provider).InvokeAsync(_envelope(), STAGE);

    await Assert.That(thrown).IsNotNull();
    await Assert.That(thrown!.Message)
      .Contains("Receptor DraftReceptor").And.Contains(nameof(DraftView)).And.Contains(streamId.ToString())
      .And.Contains(held.MessageId.ToString()).And.Contains("TestApp.DraftCreated").And.Contains("one handling per item");
  }

  [Test]
  public async Task ThrowIfReadMissesAHeldWrite_UnitOfWorkNamingNoReceptor_SaysAReceptorAsync() {
    // A worker's own unit of work (the inbox's pre-fanout hook) is not a receptor's, so it names none.
    var streamId = Guid.CreateVersion7();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(streamId));

    var thrown = await Assert.That(() => DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(streamId, typeof(DraftView)))
      .ThrowsExactly<InvalidOperationException>();

    await Assert.That(thrown!.Message).StartsWith("A receptor read DraftView");
  }

  [Test]
  public async Task ThrowIfReadMissesAHeldWrite_HandlingHoldsOnlyOtherStreams_ReturnsAsync() {
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(Guid.CreateVersion7()));

    DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(Guid.CreateVersion7(), typeof(DraftView));

    await Assert.That(holding.Collector.Collected).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ThrowIfReadMissesAHeldWrite_InAUnitNestedInAReleasedOne_IgnoresWhatTheReleasedOneHeldAsync() {
    // Work a handling started that outlives it (#2944): the handling's writes were released, so they are no longer held
    var streamId = Guid.CreateVersion7();
    using var released = DispatchOutboxCollector.BeginCollecting();
    released.Collector.Add(_outbox(streamId));
    using var open = DispatchOutboxCollector.BeginCollecting();
    _ = released.Release();

    DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(streamId, typeof(DraftView));

    await Assert.That(DispatchOutboxCollector.Current).IsSameReferenceAs(open.Collector);
  }

  [Test]
  public async Task ThrowIfReadMissesAHeldWrite_HandlingHoldsAWriteOnNoStream_ReturnsAsync() {
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(null));

    DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(Guid.CreateVersion7(), typeof(DraftView));

    await Assert.That(holding.Collector.Collected).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ThrowIfReadMissesAHeldWrite_OutsideAnyHandling_ReturnsAsync() {
    DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(Guid.CreateVersion7(), typeof(DraftView));

    await Assert.That(DispatchOutboxCollector.Current).IsNull();
  }

  [Test]
  public async Task ThrowIfReadMissesAHeldWrite_NoModelType_ThrowsAsync() {
    await Assert.That(() => DispatchOutboxCollector.ThrowIfReadMissesAHeldWrite(Guid.CreateVersion7(), null!))
      .ThrowsExactly<ArgumentNullException>();
  }

  private static MessageEnvelope<CreateDraft> _envelope() =>
    new() {
      MessageId = MessageId.New(),
      Payload = new CreateDraft("draft"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

  private static OutboxMessage _outbox(Guid? streamId) => new() {
    MessageId = (Guid)TrackedGuid.New(),
    StreamId = streamId,
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.DraftCreated, TestApp]], Whizbang.Core",
    MessageType = "TestApp.DraftCreated, TestApp",
  };

  private sealed class SingleReceptorRegistry(ReceptorInfo receptor) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(CreateDraft) && stage == STAGE ? [receptor] : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }
}
