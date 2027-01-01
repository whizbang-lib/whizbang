// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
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

  public record CausationReturnsCommandCommand(Guid Id);

  public record CausationFollowUpCommand(Guid Id) : ICommand;

  public record CausationRoutedCommand(Guid Id, DispatchModes Mode);

  public record CausationRoutedEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationTupleCommand(Guid Id);

  public record CausationTupleFirstEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationTupleSecondEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationListCommand(Guid Id);

  public record CausationListEvent([property: StreamId] Guid Id, int Position) : IEvent;

  public record CausationDeepCommand(Guid Id);

  public record CausationDeepFirstEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationDeepSecondEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationDeepThirdEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationSentCommand(Guid Id) : ICommand;

  public record CausationSentEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationInboxEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationInboxFirstEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationInboxSecondEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationInboxThirdEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationUnstoredCommand(Guid Id);

  public record CausationUnstoredFirstEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationUnstoredSecondEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationPublishedRootEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationPublishedRootFollowUpEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationPublishingEvent([property: StreamId] Guid Id) : IEvent;

  public record CausationPublishedEvent([property: StreamId] Guid Id) : IEvent;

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

  /// <summary>Returns a command, which goes out with the default route.</summary>
  public class CausationReturnsCommandReceptor : IReceptor<CausationReturnsCommandCommand, CausationFollowUpCommand> {
    public ValueTask<CausationFollowUpCommand> HandleAsync(CausationReturnsCommandCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationFollowUpCommand(message.Id));
  }

  /// <summary>Returns its event wrapped in the route the command names.</summary>
  public class CausationRoutedCommandReceptor : IReceptor<CausationRoutedCommand, Routed<CausationRoutedEvent>> {
    public ValueTask<Routed<CausationRoutedEvent>> HandleAsync(CausationRoutedCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new Routed<CausationRoutedEvent>(new CausationRoutedEvent(message.Id), message.Mode));
  }

  /// <summary>Returns two events as a tuple.</summary>
  public class CausationTupleCommandReceptor : IReceptor<CausationTupleCommand, (CausationTupleFirstEvent, CausationTupleSecondEvent)> {
    public ValueTask<(CausationTupleFirstEvent, CausationTupleSecondEvent)> HandleAsync(CausationTupleCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult((new CausationTupleFirstEvent(message.Id), new CausationTupleSecondEvent(message.Id)));
  }

  /// <summary>Returns two events as a collection.</summary>
  public class CausationListCommandReceptor : IReceptor<CausationListCommand, CausationListEvent[]> {
    public ValueTask<CausationListEvent[]> HandleAsync(CausationListCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<CausationListEvent[]>([new CausationListEvent(message.Id, 0), new CausationListEvent(message.Id, 1)]);
  }

  /// <summary>Level one of the three-level chain.</summary>
  public class CausationDeepCommandReceptor : IReceptor<CausationDeepCommand, CausationDeepFirstEvent> {
    public ValueTask<CausationDeepFirstEvent> HandleAsync(CausationDeepCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationDeepFirstEvent(message.Id));
  }

  /// <summary>Level two of the three-level chain.</summary>
  public class CausationDeepFirstEventReceptor : IReceptor<CausationDeepFirstEvent, CausationDeepSecondEvent> {
    public ValueTask<CausationDeepSecondEvent> HandleAsync(CausationDeepFirstEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationDeepSecondEvent(message.Id));
  }

  /// <summary>Level three of the three-level chain.</summary>
  public class CausationDeepSecondEventReceptor : IReceptor<CausationDeepSecondEvent, CausationDeepThirdEvent> {
    public ValueTask<CausationDeepThirdEvent> HandleAsync(CausationDeepSecondEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationDeepThirdEvent(message.Id));
  }

  /// <summary>Handles a sent command, which also has a stored copy, and returns an event.</summary>
  public class CausationSentCommandReceptor : IReceptor<CausationSentCommand, CausationSentEvent> {
    public ValueTask<CausationSentEvent> HandleAsync(CausationSentCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationSentEvent(message.Id));
  }

  /// <summary>Level one of the chain a worker starts from a received message.</summary>
  public class CausationInboxEventReceptor : IReceptor<CausationInboxEvent, CausationInboxFirstEvent> {
    public ValueTask<CausationInboxFirstEvent> HandleAsync(CausationInboxEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationInboxFirstEvent(message.Id));
  }

  /// <summary>Level two of the chain a worker starts from a received message.</summary>
  public class CausationInboxFirstEventReceptor : IReceptor<CausationInboxFirstEvent, CausationInboxSecondEvent> {
    public ValueTask<CausationInboxSecondEvent> HandleAsync(CausationInboxFirstEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationInboxSecondEvent(message.Id));
  }

  /// <summary>Level three of the chain a worker starts from a received message.</summary>
  public class CausationInboxSecondEventReceptor : IReceptor<CausationInboxSecondEvent, CausationInboxThirdEvent> {
    public ValueTask<CausationInboxThirdEvent> HandleAsync(CausationInboxSecondEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationInboxThirdEvent(message.Id));
  }

  /// <summary>Returns an event that is handled here only and stored nowhere.</summary>
  public class CausationUnstoredCommandReceptor : IReceptor<CausationUnstoredCommand, Routed<CausationUnstoredFirstEvent>> {
    public ValueTask<Routed<CausationUnstoredFirstEvent>> HandleAsync(CausationUnstoredCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(Route.LocalNoPersist(new CausationUnstoredFirstEvent(message.Id)));
  }

  /// <summary>Handles the unstored event and returns one that is stored.</summary>
  public class CausationUnstoredFirstEventReceptor : IReceptor<CausationUnstoredFirstEvent, CausationUnstoredSecondEvent> {
    public ValueTask<CausationUnstoredSecondEvent> HandleAsync(CausationUnstoredFirstEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationUnstoredSecondEvent(message.Id));
  }

  /// <summary>A local receptor of a published event, which returns a follow-up.</summary>
  public class CausationPublishedRootEventReceptor : IReceptor<CausationPublishedRootEvent, CausationPublishedRootFollowUpEvent> {
    public ValueTask<CausationPublishedRootFollowUpEvent> HandleAsync(CausationPublishedRootEvent message, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(new CausationPublishedRootFollowUpEvent(message.Id));
  }

  /// <summary>Publishes an event from inside its body instead of returning it.</summary>
  public class CausationPublishingEventReceptor(IDispatcher dispatcher) : IReceptor<CausationPublishingEvent> {
    public async ValueTask HandleAsync(CausationPublishingEvent message, CancellationToken cancellationToken = default) =>
      await dispatcher.PublishAsync(new CausationPublishedEvent(message.Id));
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

  /// <summary>A dispatcher over the generated receptors, with the outbox copies and the traces recorded.</summary>
  /// <param name="withMessageContext">
  /// Registers the message and scope context accessors, as a host does, so a worker establishes the handled
  /// message as the ambient context a receptor body dispatches from.
  /// </param>
  /// <param name="withEnvelopeRegistry">
  /// Registers the envelope registry, as a host does, so a local run registers the envelope of the message it handles.
  /// </param>
  private static (ServiceProvider Provider, IDispatcher Dispatcher, RecordingEnvelopeSerializer Serializer, InMemoryTraceStore Traces) _build(
      bool withMessageContext = false, bool withEnvelopeRegistry = false) {
    var serializer = new RecordingEnvelopeSerializer();
    var traces = new InMemoryTraceStore();
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<IEnvelopeSerializer>(serializer);
    services.AddSingleton<ITraceStore>(traces);
    services.AddScoped<IWorkCoordinatorStrategy>(_ => new StubWorkCoordinatorStrategy());
    if (withEnvelopeRegistry) {
      services.AddSingleton<IEnvelopeRegistry, EnvelopeRegistry>();
    }
    if (withMessageContext) {
      services.AddScoped<IScopeContextAccessor, ScopeContextAccessor>();
      services.AddScoped<IMessageContextAccessor, MessageContextAccessor>();
    }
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

  /// <summary>A returned command is caused by the handled message, as a returned event is.</summary>
  [Test]
  public async Task LocalInvoke_ReturnedCommand_OutboxCopyIsCausedByTheHandledMessageAsync() {
    var (provider, dispatcher, serializer, traces) = _build();
    await using var _ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<CausationFollowUpCommand>(new CausationReturnsCommandCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var handled = (await traces.GetByCorrelationAsync(correlation)).Single(e => e.Payload is CausationReturnsCommandCommand);
    var copy = serializer.Copies.Single(c => c.PayloadType == typeof(CausationFollowUpCommand));
    await Assert.That(copy.CorrelationId).IsEqualTo(correlation);
    await Assert.That(copy.CausationId).IsEqualTo(handled.MessageId);
  }

  /// <summary>
  /// Whatever route a returned event is wrapped in, every copy of it that is stored or sent is caused
  /// by the handled message and belongs to its flow.
  /// </summary>
  [Test]
  [Arguments(DispatchModes.Local)]
  [Arguments(DispatchModes.Outbox)]
  [Arguments(DispatchModes.Both)]
  [Arguments(DispatchModes.EventStoreOnly)]
  public async Task LocalInvoke_RoutedReturnedEvent_StoredCopyIsCausedByTheHandledMessageAsync(DispatchModes mode) {
    var (provider, dispatcher, serializer, traces) = _build();
    await using var _ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<Routed<CausationRoutedEvent>>(new CausationRoutedCommand(Guid.CreateVersion7(), mode), MessageContext.Create(correlation));

    var handled = (await traces.GetByCorrelationAsync(correlation)).Single(e => e.Payload is CausationRoutedCommand);
    var copy = serializer.Copies.Single(c => c.PayloadType == typeof(CausationRoutedEvent));
    await Assert.That(copy.CorrelationId).IsEqualTo(correlation);
    await Assert.That(copy.CausationId).IsEqualTo(handled.MessageId);
  }

  /// <summary>Every member of a returned tuple is caused by the handled message.</summary>
  [Test]
  public async Task LocalInvoke_ReturnedTuple_EveryMemberIsCausedByTheHandledMessageAsync() {
    var (provider, dispatcher, serializer, traces) = _build();
    await using var _ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<(CausationTupleFirstEvent, CausationTupleSecondEvent)>(
      new CausationTupleCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var handled = (await traces.GetByCorrelationAsync(correlation)).Single(e => e.Payload is CausationTupleCommand);
    var first = serializer.Copies.Single(c => c.PayloadType == typeof(CausationTupleFirstEvent));
    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationTupleSecondEvent));
    await Assert.That(first.CorrelationId).IsEqualTo(correlation);
    await Assert.That(first.CausationId).IsEqualTo(handled.MessageId);
    await Assert.That(second.CorrelationId).IsEqualTo(correlation);
    await Assert.That(second.CausationId).IsEqualTo(handled.MessageId)
      .Because("the members of one result are siblings: each is caused by the handled message, not by the member before it");
  }

  /// <summary>Every item of a returned collection is caused by the handled message.</summary>
  [Test]
  public async Task LocalInvoke_ReturnedCollection_EveryItemIsCausedByTheHandledMessageAsync() {
    var (provider, dispatcher, serializer, traces) = _build();
    await using var _ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<CausationListEvent[]>(new CausationListCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var handled = (await traces.GetByCorrelationAsync(correlation)).Single(e => e.Payload is CausationListCommand);
    var copies = serializer.Copies.Where(c => c.PayloadType == typeof(CausationListEvent)).ToList();
    await Assert.That(copies).Count().IsEqualTo(2);
    foreach (var copy in copies) {
      await Assert.That(copy.CorrelationId).IsEqualTo(correlation);
      await Assert.That(copy.CausationId).IsEqualTo(handled.MessageId);
    }
  }

  /// <summary>
  /// The design choice, three levels deep: the correlation id is the root's all the way down, each
  /// causation id is the id of the direct parent, and every id is time ordered (version 7).
  /// </summary>
  /// <docs>fundamentals/messages/cascade-context#returned-message-lineage</docs>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task LocalChain_ThreeLevels_CorrelationIsTheRoots_AndEachCausationIsTheDirectParentAsync(bool withEnvelopeRegistry) {
    var (provider, dispatcher, serializer, traces) = _build(withEnvelopeRegistry: withEnvelopeRegistry);
    await using var _ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<CausationDeepFirstEvent>(new CausationDeepCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var root = (await traces.GetByCorrelationAsync(correlation)).Single(e => e.Payload is CausationDeepCommand);
    var first = serializer.Copies.Single(c => c.PayloadType == typeof(CausationDeepFirstEvent));
    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationDeepSecondEvent));
    var third = serializer.Copies.Single(c => c.PayloadType == typeof(CausationDeepThirdEvent));
    await Assert.That(first.CorrelationId).IsEqualTo(correlation);
    await Assert.That(second.CorrelationId).IsEqualTo(correlation);
    await Assert.That(third.CorrelationId).IsEqualTo(correlation);
    await Assert.That(first.CausationId).IsEqualTo(root.MessageId);
    await Assert.That(second.CausationId).IsEqualTo(first.MessageId);
    await Assert.That(third.CausationId).IsEqualTo(second.MessageId);
    foreach (var copy in new[] { first, second, third }) {
      await Assert.That(copy.MessageId.Value.Version).IsEqualTo(7);
    }
  }

  /// <summary>
  /// A middle message that is handled here only and stored nowhere has no id a reader could find. What
  /// its receptor returns still belongs to the flow; its cause is an id of the unstored message's handling.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task LocalChain_ThroughAnUnstoredMessage_KeepsTheFlowsCorrelationAsync(bool withEnvelopeRegistry) {
    var (provider, dispatcher, serializer, traces) = _build(withEnvelopeRegistry: withEnvelopeRegistry);
    await using var _ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.LocalInvokeAsync<Routed<CausationUnstoredFirstEvent>>(new CausationUnstoredCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var root = (await traces.GetByCorrelationAsync(correlation)).Single(e => e.Payload is CausationUnstoredCommand);
    await Assert.That(serializer.Copies.Where(c => c.PayloadType == typeof(CausationUnstoredFirstEvent))).IsEmpty();
    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationUnstoredSecondEvent));
    await Assert.That(second.CorrelationId).IsEqualTo(correlation);
    await Assert.That(second.CausationId.HasValue).IsTrue();
    await Assert.That(second.CausationId).IsNotEqualTo(root.MessageId)
      .Because("the second event was returned by the receptor of the unstored event, not by the root's");
  }

  /// <summary>
  /// A cascade with no source and no ambient flow has no lineage to continue: what the local receptor
  /// returns starts a root, with a correlation id and a cause of its own, as before.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Cascade_WithNoSourceAndNoFlow_ReturnedEventStartsARootAsync(bool withEnvelopeRegistry) {
    var (provider, dispatcher, serializer, _) = _build(withEnvelopeRegistry: withEnvelopeRegistry);
    await using var __ = provider;

    await dispatcher.CascadeMessageAsync(new CausationUnstoredFirstEvent(Guid.CreateVersion7()), sourceEnvelope: null, DispatchModes.LocalNoPersist);

    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationUnstoredSecondEvent));
    await Assert.That(second.CorrelationId.HasValue).IsTrue();
    await Assert.That(second.CorrelationId.GetValueOrDefault().Value).IsNotEqualTo(Guid.Empty);
    await Assert.That(second.CausationId.HasValue).IsTrue();
  }

  /// <summary>
  /// A cascade with no source envelope inside a flow (an ambient handled message): the cascaded message
  /// and what its local receptor returns stay in the flow, and each names its direct parent.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Cascade_WithNoSourceInsideAFlow_LocalChainKeepsTheFlowAndNamesEachParentAsync(bool withEnvelopeRegistry) {
    var (provider, dispatcher, serializer, _) = _build(withEnvelopeRegistry: withEnvelopeRegistry);
    await using var __ = provider;
    var flow = new MessageContext { MessageId = MessageId.New(), CorrelationId = CorrelationId.New(), CausationId = MessageId.New() };
    var previous = ScopeContextAccessor.CurrentInitiatingContext;
    ScopeContextAccessor.CurrentInitiatingContext = flow;
    try {
      await dispatcher.CascadeMessageAsync(new CausationChainFirstEvent(Guid.CreateVersion7()), sourceEnvelope: null, DispatchModes.Both);
    } finally {
      ScopeContextAccessor.CurrentInitiatingContext = previous;
    }

    var first = serializer.Copies.Single(c => c.PayloadType == typeof(CausationChainFirstEvent));
    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationChainSecondEvent));
    await Assert.That(first.CorrelationId).IsEqualTo(flow.CorrelationId);
    await Assert.That(first.CausationId).IsEqualTo(flow.MessageId);
    await Assert.That(second.CorrelationId).IsEqualTo(flow.CorrelationId);
    await Assert.That(second.CausationId).IsEqualTo(first.MessageId);
  }

  /// <summary>
  /// A source envelope that carries no correlation id names no flow: what the local receptor returns
  /// starts a root, as the cascaded message itself does.
  /// </summary>
  [Test]
  public async Task Cascade_FromASourceWithNoCorrelation_ReturnedEventStartsARootAsync() {
    var (provider, dispatcher, serializer, _) = _build();
    await using var __ = provider;
    var source = new MessageEnvelope<object> {
      MessageId = MessageId.From(Guid.CreateVersion7()),
      Payload = new CausationInboundEvent(Guid.CreateVersion7()),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox, HandlerName = "InboundHandler" },
    };

    await dispatcher.CascadeMessageAsync(new CausationChainFirstEvent(Guid.CreateVersion7()), source, DispatchModes.Both);

    var first = serializer.Copies.Single(c => c.PayloadType == typeof(CausationChainFirstEvent));
    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationChainSecondEvent));
    await Assert.That(first.CorrelationId.HasValue).IsTrue();
    await Assert.That(second.CorrelationId.HasValue).IsTrue();
  }

  /// <summary>
  /// An event published inside a flow and handled by a local receptor: what that receptor returns is
  /// caused by the published event, under the id its copy is stored under, and stays in the flow.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Publish_InsideAFlow_LocalReceptorsReturnedEvent_IsCausedByThePublishedEventAsync(bool withEnvelopeRegistry) {
    var (provider, dispatcher, serializer, _) = _build(withEnvelopeRegistry: withEnvelopeRegistry);
    await using var __ = provider;
    var flow = new MessageContext { MessageId = MessageId.New(), CorrelationId = CorrelationId.New(), CausationId = MessageId.New() };
    var previous = ScopeContextAccessor.CurrentInitiatingContext;
    ScopeContextAccessor.CurrentInitiatingContext = flow;
    try {
      await dispatcher.PublishAsync(new CausationPublishedRootEvent(Guid.CreateVersion7()));
    } finally {
      ScopeContextAccessor.CurrentInitiatingContext = previous;
    }

    var published = serializer.Copies.Single(c => c.PayloadType == typeof(CausationPublishedRootEvent));
    var followUp = serializer.Copies.Single(c => c.PayloadType == typeof(CausationPublishedRootFollowUpEvent));
    await Assert.That(published.CorrelationId).IsEqualTo(flow.CorrelationId);
    await Assert.That(published.CausationId).IsEqualTo(flow.MessageId);
    await Assert.That(followUp.CorrelationId).IsEqualTo(flow.CorrelationId);
    await Assert.That(followUp.CausationId).IsEqualTo(published.MessageId);
  }

  /// <summary>
  /// A sent command that is also handled here has a stored copy under an id of its own. What its
  /// receptor returns names that stored id as its cause, so the chain can be followed in the store.
  /// </summary>
  [Test]
  public async Task Send_ReturnedEvent_OutboxCopyIsCausedByTheStoredCopyOfTheSentCommandAsync() {
    var (provider, dispatcher, serializer, _) = _build();
    await using var __ = provider;
    var correlation = CorrelationId.New();

    await dispatcher.SendAsync(new CausationSentCommand(Guid.CreateVersion7()), MessageContext.Create(correlation));

    var sent = serializer.Copies.Single(c => c.PayloadType == typeof(CausationSentCommand));
    var copy = serializer.Copies.Single(c => c.PayloadType == typeof(CausationSentEvent));
    await Assert.That(copy.CorrelationId).IsEqualTo(correlation);
    await Assert.That(copy.CausationId).IsEqualTo(sent.MessageId)
      .Because("the sent command is stored under this id, so a reader of the store finds the cause there");
  }

  /// <summary>
  /// A worker runs a receptor for a received message (M0, whose own cause is P) and cascades what it
  /// returns; the local chain below it keeps M0's correlation and names each direct parent.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task WorkerInvokedReceptor_LocalChain_CorrelationIsTheReceivedMessages_AndEachCausationIsTheDirectParentAsync(bool withMessageContext) {
    var (provider, _, serializer, _) = _build(withMessageContext);
    await using var __ = provider;
    var correlation = CorrelationId.New();
    var inbound = _received(new CausationInboxEvent(Guid.CreateVersion7()), correlation);

    await _runAsWorkerAsync(provider, inbound);

    var first = serializer.Copies.Single(c => c.PayloadType == typeof(CausationInboxFirstEvent));
    var second = serializer.Copies.Single(c => c.PayloadType == typeof(CausationInboxSecondEvent));
    var third = serializer.Copies.Single(c => c.PayloadType == typeof(CausationInboxThirdEvent));
    await Assert.That(first.CorrelationId).IsEqualTo(correlation);
    await Assert.That(second.CorrelationId).IsEqualTo(correlation);
    await Assert.That(third.CorrelationId).IsEqualTo(correlation);
    await Assert.That(first.CausationId).IsEqualTo(inbound.MessageId)
      .Because("the received message is the one the receptor handled; its own causation id names its parent");
    await Assert.That(second.CausationId).IsEqualTo(first.MessageId);
    await Assert.That(third.CausationId).IsEqualTo(second.MessageId);
  }

  /// <summary>
  /// A message a receptor publishes from inside its body, instead of returning it, is caused by the
  /// message that receptor is handling.
  /// </summary>
  [Test]
  public async Task WorkerInvokedReceptor_PublishesFromItsBody_OutboxCopyIsCausedByTheHandledMessageAsync() {
    var (provider, _, serializer, _) = _build(withMessageContext: true);
    await using var __ = provider;
    var correlation = CorrelationId.New();
    var inbound = _received(new CausationPublishingEvent(Guid.CreateVersion7()), correlation);

    await _runAsWorkerAsync(provider, inbound);

    var copy = serializer.Copies.Single(c => c.PayloadType == typeof(CausationPublishedEvent));
    await Assert.That(copy.CorrelationId).IsEqualTo(correlation);
    await Assert.That(copy.CausationId).IsEqualTo(inbound.MessageId);
  }

  private static readonly LifecycleStage[] _stagesOfTheInbox = [
    LifecycleStage.PreInboxDetached, LifecycleStage.PreInboxInline,
    LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline,
  ];

  /// <summary>A received message whose own cause is some other message, as a transport delivers it.</summary>
  private static MessageEnvelope<TEvent> _received<TEvent>(TEvent payload, CorrelationId correlation) where TEvent : IEvent => new() {
    MessageId = MessageId.From(Guid.CreateVersion7()),
    Payload = payload,
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Timestamp = DateTimeOffset.UnixEpoch,
        CorrelationId = correlation,
        CausationId = MessageId.From(Guid.CreateVersion7()),
      },
    ],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
  };

  /// <summary>Runs the inbox stages over a received envelope with the worker's invoker and cascader.</summary>
  private static async Task _runAsWorkerAsync(ServiceProvider provider, IMessageEnvelope received) {
    await using var scope = provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(provider.GetRequiredService<IReceptorRegistry>(), scope.ServiceProvider,
      new DispatcherEventCascader(provider, NullLogger<DispatcherEventCascader>.Instance));
    foreach (var stage in _stagesOfTheInbox) {
      await invoker.InvokeAsync(received, stage);
    }
  }
}
