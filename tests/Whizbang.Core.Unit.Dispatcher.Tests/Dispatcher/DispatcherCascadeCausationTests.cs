// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Unit.Dispatcher.Tests.Generated;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// The causation id of a message a receptor returns is the id of the message that receptor was handling
/// (its parent), and the correlation id is the one the whole flow shares. These tests read both off the
/// outbox copy of the returned message, which is what other services and the stored record see.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
[Category("Dispatcher")]
[Category("Messaging")]
public class DispatcherCascadeCausationTests {

  // ---- messages ----

  public record CausationRootCommand(Guid Id);

  public record CausationFirstEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationChainCommand(Guid Id);

  public record CausationChainFirstEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationChainSecondEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationInboundEvent([property: StreamId] Guid Id) : IEvent;

  // ---- receptors (discovered by the source generator) ----

  /// <summary>Handles the root command (M0) and returns an event (X) with the default route.</summary>
  public class CausationRootCommandReceptor : IReceptor<CausationRootCommand, CausationFirstEvent> {
    public ValueTask<CausationFirstEvent> HandleAsync(CausationRootCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationFirstEvent(message.Id));
  }

  /// <summary>Receptor A of the chain: handles M0 and returns X with the default route.</summary>
  public class CausationChainCommandReceptor : IReceptor<CausationChainCommand, CausationChainFirstEvent> {
    public ValueTask<CausationChainFirstEvent> HandleAsync(CausationChainCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationChainFirstEvent(message.Id));
  }

  /// <summary>Receptor B of the chain: handles X locally and returns Y with the default route.</summary>
  public class CausationChainFirstEventReceptor : IReceptor<CausationChainFirstEvent, CausationChainSecondEvent> {
    public ValueTask<CausationChainSecondEvent> HandleAsync(CausationChainFirstEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationChainSecondEvent(message.Id));
  }

  // ---- infrastructure ----

  /// <summary>What an outbox copy carried when the dispatcher handed it to the serializer.</summary>
  private sealed record OutboxCopy(Type PayloadType, MessageId MessageId, CorrelationId? CorrelationId, MessageId? CausationId);

  /// <summary>Records the identity of every envelope the dispatcher serializes for the outbox.</summary>
  private sealed class RecordingEnvelopeSerializer : IEnvelopeSerializer {
    public List<OutboxCopy> Copies { get; } = [];

    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      Copies.Add(new OutboxCopy(envelope.Payload!.GetType(), envelope.MessageId, envelope.GetCorrelationId(), envelope.GetCausationId()));
      var jsonEnvelope = new MessageEnvelope<System.Text.Json.JsonElement> {
        MessageId = envelope.MessageId,
        Payload = System.Text.Json.JsonElement.Parse("{}"),
        Hops = [.. envelope.Hops],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      };
      return new SerializedEnvelope(jsonEnvelope, "envelope", envelope.Payload.GetType().AssemblyQualifiedName!);
    }

    public object DeserializeMessage(MessageEnvelope<System.Text.Json.JsonElement> jsonEnvelope, string messageTypeName) =>
      throw new NotSupportedException();
  }

  private sealed class StubWorkCoordinatorStrategy : IWorkCoordinatorStrategy {
    public void QueueOutboxMessage(OutboxMessage message) { }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
  }

  private static (ServiceProvider Provider, IDispatcher Dispatcher, RecordingEnvelopeSerializer Serializer, InMemoryTraceStore Traces) _build() {
    var serializer = new RecordingEnvelopeSerializer();
    var traces = new InMemoryTraceStore();
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<IEnvelopeSerializer>(serializer);
    services.AddSingleton<ITraceStore>(traces);
    services.AddScoped<IWorkCoordinatorStrategy>(_ => new StubWorkCoordinatorStrategy());
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    var provider = services.BuildServiceProvider();
    return (provider, provider.GetRequiredService<IDispatcher>(), serializer, traces);
  }

  // ---- tests ----

  /// <summary>
  /// (a) A receptor handling M0 returns X with the default route: the outbox copy of X is caused by M0.
  /// </summary>
  [Test]
  public async Task LocalInvoke_ReturnedEvent_OutboxCopyIsCausedByTheHandledMessageAsync() {
    var (provider, dispatcher, serializer, traces) = _build();
    await using var _ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<CausationFirstEvent>(new CausationRootCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var handled = (await traces.GetByCorrelationAsync(correlation)).Single(e => e.Payload is CausationRootCommand);
    var copy = serializer.Copies.Single(c => c.PayloadType == typeof(CausationFirstEvent));
    await Assert.That(copy.CorrelationId).IsEqualTo(correlation)
      .Because("the returned message belongs to the flow of the message that produced it");
    await Assert.That(copy.CausationId).IsEqualTo(handled.MessageId)
      .Because("a message a receptor returns is caused by the message that receptor was handling, so its causation id is that message's id");
  }

  /// <summary>
  /// (a), as a worker cascades it: the source envelope is an inbound message M0 whose own causation is
  /// its parent P. The outbox copy of X is caused by M0, not by P.
  /// </summary>
  [Test]
  public async Task CascadeMessage_FromInboundEnvelope_OutboxCopyIsCausedByTheInboundMessage_NotItsParentAsync() {
    var (provider, dispatcher, serializer, _) = _build();
    await using var __ = provider;
    var correlation = CorrelationId.New();
    var parentOfInbound = MessageId.From(Guid.CreateVersion7());
    var inbound = new MessageEnvelope<object> {
      MessageId = MessageId.From(Guid.CreateVersion7()),
      Payload = new CausationInboundEvent(Guid.CreateVersion7()),
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Timestamp = DateTimeOffset.UnixEpoch,
          CorrelationId = correlation,
          CausationId = parentOfInbound,
        },
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox, HandlerName = "InboundHandler" },
    };

    await dispatcher.CascadeMessageAsync(new CausationFirstEvent(Guid.CreateVersion7()), inbound, DispatchModes.Outbox);

    var copy = serializer.Copies.Single(c => c.PayloadType == typeof(CausationFirstEvent));
    await Assert.That(copy.CorrelationId).IsEqualTo(correlation);
    await Assert.That(copy.CausationId).IsEqualTo(inbound.MessageId)
      .Because("the cascaded message is caused by the inbound message being handled; the inbound message's own causation id names its parent, one level too far up");
  }

  /// <summary>
  /// (b) A handles M0 and returns X; B handles X locally and returns Y: the outbox copy of Y is caused
  /// by X and keeps M0's correlation id.
  /// </summary>
  [Test]
  public async Task LocalChain_SecondLevelReturnedEvent_OutboxCopyIsCausedByTheFirstReturnedEventAsync() {
    var (provider, dispatcher, serializer, _) = _build();
    await using var __ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<CausationChainFirstEvent>(new CausationChainCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var first = serializer.Copies.Single(c => c.PayloadType == typeof(CausationChainFirstEvent));
    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationChainSecondEvent));
    await Assert.That(second.CorrelationId).IsEqualTo(correlation)
      .Because("every message in a local chain shares the correlation id of the message that started it");
    await Assert.That(second.CausationId).IsEqualTo(first.MessageId)
      .Because("the second event was returned by the receptor handling the first event, so the first event's id is its causation id");
  }
}
