// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A schedule occurrence reaches its receptor in a service that configures owned domains (#3398). The receptor
/// invoker's owned-domain filter skips an owned command and a non-owned event at the PreOutbox stages, because each is
/// the outbox echo of a message this service dispatched. The drain's hand-off of an occurrence ran under that filter
/// too, so a scheduled command in an owned namespace, and a scheduled event in a namespace owned elsewhere, completed
/// with no receptor run. An occurrence was never dispatched, so its delivery is exempt; an ordinary message through
/// the same drain is filtered as before. These tests run the real receptor invoker behind the worker, on both
/// publish paths.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
public partial class OutboxDrainWorkerCoverageTests {
  /// <summary>The namespace the service under test owns: the one the passthrough payload, a <see cref="JsonElement"/>, is in.</summary>
  private const string OWNED_DOMAIN = "System.Text.Json";

  /// <summary>
  /// An owned command: the payload is not an event and its namespace is owned. Before, neither receptor ran and the
  /// row completed; now both run, once each, on either path.
  /// </summary>
  [Test]
  public async Task AScheduledOwnedCommand_ReachesItsReceptors_InAServiceWithOwnedDomains_OnBothPathsAsync() {
    var registry = new OwnedDomainRegistry(typeof(JsonElement));
    var attributeFree = registry.Add("AttributeFree", _defaultStages);
    var explicitStage = registry.Add("Explicit", LifecycleStage.PreOutboxInline);
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    await using var sp = _servicesWithOwnedDomains(registry);
    var bulkWorker = _ownedDomainWorker(sp, registry, failure, completion, new BulkSuccessStrategy(), new PassthroughDeserializer());
    var singleWorker = _ownedDomainWorker(sp, registry, failure, completion, new PublishStrategy(), new PassthroughDeserializer());
    var inBulk = (Guid)TrackedGuid.New();
    var single = (Guid)TrackedGuid.New();

    await bulkWorker.PublishBulkAsync([_firedOccurrenceRow(inBulk, (Guid)TrackedGuid.New())], CancellationToken.None);
    var published = await singleWorker.PublishOneAsync(_firedOccurrenceRow(single, (Guid)TrackedGuid.New()), CancellationToken.None);
    await bulkWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await singleWorker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(attributeFree).IsEquivalentTo([inBulk, single])
      .Because("a scheduled command was never dispatched, so the drain's hand-off is its delivery and not an echo");
    await Assert.That(explicitStage).IsEquivalentTo([inBulk, single]);
    await Assert.That(published).IsTrue();
    await Assert.That(completion.AllIds).IsEquivalentTo([inBulk, single]);
    await Assert.That(failure.All).IsEmpty();
  }

  /// <summary>
  /// A non-owned event: the payload is an event and its namespace is not one this service owns. Before, neither
  /// receptor ran and the row completed; now both run, once each, on either path.
  /// </summary>
  [Test]
  public async Task AScheduledEventOfANamespaceOwnedElsewhere_ReachesItsReceptors_OnBothPathsAsync() {
    var registry = new OwnedDomainRegistry(typeof(ScheduledElsewhereEvent));
    var attributeFree = registry.Add("AttributeFree", _defaultStages);
    var explicitStage = registry.Add("Explicit", LifecycleStage.PreOutboxInline);
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    await using var sp = _servicesWithOwnedDomains(registry);
    var bulkWorker = _ownedDomainWorker(sp, registry, failure, completion, new BulkSuccessStrategy(), new EventDeserializer());
    var singleWorker = _ownedDomainWorker(sp, registry, failure, completion, new PublishStrategy(), new EventDeserializer());
    var inBulk = (Guid)TrackedGuid.New();
    var single = (Guid)TrackedGuid.New();

    await bulkWorker.PublishBulkAsync([_firedOccurrenceRow(inBulk, (Guid)TrackedGuid.New())], CancellationToken.None);
    var published = await singleWorker.PublishOneAsync(_firedOccurrenceRow(single, (Guid)TrackedGuid.New()), CancellationToken.None);
    await bulkWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await singleWorker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(attributeFree).IsEquivalentTo([inBulk, single]);
    await Assert.That(explicitStage).IsEquivalentTo([inBulk, single]);
    await Assert.That(published).IsTrue();
    await Assert.That(completion.AllIds).IsEquivalentTo([inBulk, single]);
    await Assert.That(failure.All).IsEmpty();
  }

  /// <summary>
  /// The filter is unchanged for a message that is not an occurrence: an owned command and a non-owned event that are
  /// sent go through the drain without their PreOutboxInline receptor running, and are published and completed.
  /// </summary>
  [Test]
  public async Task AnOrdinaryOwnedCommand_AndAnOrdinaryNonOwnedEvent_AreStillFilteredAtTheDrainAsync() {
    var commands = new OwnedDomainRegistry(typeof(JsonElement));
    var commandReceptor = commands.Add("Explicit", LifecycleStage.PreOutboxInline);
    var events = new OwnedDomainRegistry(typeof(ScheduledElsewhereEvent));
    var eventReceptor = events.Add("Explicit", LifecycleStage.PreOutboxInline);
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    await using var commandServices = _servicesWithOwnedDomains(commands);
    await using var eventServices = _servicesWithOwnedDomains(events);
    var commandWorker = _ownedDomainWorker(commandServices, commands, failure, completion, new PublishStrategy(), new PassthroughDeserializer());
    var eventWorker = _ownedDomainWorker(eventServices, events, failure, completion, new PublishStrategy(), new EventDeserializer());
    var command = (Guid)TrackedGuid.New();
    var @event = (Guid)TrackedGuid.New();

    await commandWorker.PublishOneAsync(_row(command, (Guid)TrackedGuid.New()), CancellationToken.None);
    await eventWorker.PublishOneAsync(_row(@event, (Guid)TrackedGuid.New()), CancellationToken.None);
    await commandWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await eventWorker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(commandReceptor).IsEmpty().Because("an owned command's outbox copy is an echo of its dispatch");
    await Assert.That(eventReceptor).IsEmpty().Because("a non-owned event is not pushed back through its outbox");
    await Assert.That(completion.AllIds).IsEquivalentTo([command, @event]);
    await Assert.That(failure.All).IsEmpty();
  }

  /// <summary>
  /// The exemption covers the detached pre-outbox stage too: a receptor at PreOutboxDetached is handed a scheduled owned
  /// command and a scheduled event of a namespace owned elsewhere, once each, on either path, where the filter used to
  /// skip both. An ordinary message of each kind through the same workers is still filtered there.
  /// </summary>
  [Test]
  public async Task AScheduledMessage_ReachesItsReceptorAtPreOutboxDetached_InAServiceWithOwnedDomains_AndAnOrdinaryOneIsStillFilteredAsync() {
    var commands = new OwnedDomainRegistry(typeof(JsonElement));
    var commandReceptor = commands.Add("Detached", LifecycleStage.PreOutboxDetached);
    var events = new OwnedDomainRegistry(typeof(ScheduledElsewhereEvent));
    var eventReceptor = events.Add("Detached", LifecycleStage.PreOutboxDetached);
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    await using var commandServices = _servicesWithOwnedDomains(commands);
    await using var eventServices = _servicesWithOwnedDomains(events);
    var commandBulk = _ownedDomainWorker(commandServices, commands, failure, completion, new BulkSuccessStrategy(), new PassthroughDeserializer());
    var commandSingle = _ownedDomainWorker(commandServices, commands, failure, completion, new PublishStrategy(), new PassthroughDeserializer());
    var eventBulk = _ownedDomainWorker(eventServices, events, failure, completion, new BulkSuccessStrategy(), new EventDeserializer());
    var eventSingle = _ownedDomainWorker(eventServices, events, failure, completion, new PublishStrategy(), new EventDeserializer());
    Guid[] scheduled = [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()];
    Guid[] ordinary = [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()];

    await commandBulk.PublishBulkAsync([_firedOccurrenceRow(scheduled[0], (Guid)TrackedGuid.New())], CancellationToken.None);
    await commandSingle.PublishOneAsync(_firedOccurrenceRow(scheduled[1], (Guid)TrackedGuid.New()), CancellationToken.None);
    await eventBulk.PublishBulkAsync([_firedOccurrenceRow(scheduled[2], (Guid)TrackedGuid.New())], CancellationToken.None);
    await eventSingle.PublishOneAsync(_firedOccurrenceRow(scheduled[3], (Guid)TrackedGuid.New()), CancellationToken.None);
    await commandSingle.PublishOneAsync(_row(ordinary[0], (Guid)TrackedGuid.New()), CancellationToken.None);
    await eventSingle.PublishOneAsync(_row(ordinary[1], (Guid)TrackedGuid.New()), CancellationToken.None);
    foreach (var worker in new[] { commandBulk, commandSingle, eventBulk, eventSingle }) {
      await worker.DetachedWork.DrainAsync(CancellationToken.None);
    }

    await Assert.That(commandReceptor).IsEquivalentTo([scheduled[0], scheduled[1]])
      .Because("a scheduled command was never dispatched, so the detached stage observes no echo of it either");
    await Assert.That(eventReceptor).IsEquivalentTo([scheduled[2], scheduled[3]]);
    await Assert.That(completion.AllIds).IsEquivalentTo([.. scheduled, .. ordinary]);
    await Assert.That(failure.All).IsEmpty();
  }

  /// <summary>An event in this test's namespace, which the service under test does not own.</summary>
  private sealed record ScheduledElsewhereEvent([property: StreamId] Guid Id = default) : IEvent;

  /// <summary>Reads every payload as a <see cref="ScheduledElsewhereEvent"/>.</summary>
  private sealed class EventDeserializer : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => new ScheduledElsewhereEvent();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => new ScheduledElsewhereEvent();
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => new ScheduledElsewhereEvent();
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => new ScheduledElsewhereEvent();
  }

  private static ServiceProvider _servicesWithOwnedDomains(IReceptorRegistry registry) {
    var routing = new RoutingOptions();
    routing.OwnDomains(OWNED_DOMAIN);
    var services = new ServiceCollection();
    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(routing));
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));
    return services.BuildServiceProvider();
  }

  private static OutboxDrainWorker _ownedDomainWorker(
      ServiceProvider sp, IReceptorRegistry registry, IFailureChannel failure, IOutboxCompletionChannel completion,
      IMessagePublishStrategy publish, ILifecycleMessageDeserializer deserializer) =>
    new(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: new DrainChannel(),
      completionChannel: completion,
      failureChannel: failure,
      options: Microsoft.Extensions.Options.Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      jsonOptions: _jsonOpts,
      logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish,
      lifecycleMessageDeserializer: deserializer,
      receptorRegistry: new NothingCompiledQuery(),
      runtimeReceptorRegistry: registry,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      leaseRenewalOptions: Microsoft.Extensions.Options.Options.Create(new LeaseRenewalWorkerOptions()));

  /// <summary>A registry for one message type; a receptor carries one id at every stage, as a generated one does.</summary>
  private sealed class OwnedDomainRegistry(Type forType) : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    /// <summary>Registers a receptor and returns the ids of the messages it is handed.</summary>
    public ConcurrentQueue<Guid> Add(string receptorId, params LifecycleStage[] stages) {
      var received = new ConcurrentQueue<Guid>();
      foreach (var stage in stages) {
        if (!_byStage.TryGetValue(stage, out var list)) {
          _byStage[stage] = list = [];
        }
        list.Add(new ReceptorInfo(forType, receptorId, (_, _, envelope, _, _) => {
          received.Enqueue(envelope.MessageId.Value);
          return ValueTask.FromResult<object?>(null);
        }));
      }
      return received;
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == forType && _byStage.TryGetValue(stage, out var list) ? list : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();

    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();

    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;

    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }
}
