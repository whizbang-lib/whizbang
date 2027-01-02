// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A schedule occurrence with no destination reaches the receptor a consumer writes with no <c>[FireAt]</c> (#3398).
/// Such a receptor is registered at the two default stages and at no outbox stage, so the drain's hand-off at
/// PreOutboxInline used to pass it over: the schedule fired, its row completed, and nothing ran. The drain now hands an
/// occurrence to the receptors at PreOutboxInline and to the receptors registered at both default stages, each once,
/// under the same pre-fire gate, run-as principal and failure handling. These tests run the real receptor invoker
/// behind the worker, with a query that answers as the generated one does for an attribute-free receptor: nothing at
/// an outbox stage.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxLifecycleReach.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/OccurrenceReceptors.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
public partial class OutboxDrainWorkerCoverageTests {
  private static readonly LifecycleStage[] _defaultStages = [LifecycleStage.LocalImmediateInline, LifecycleStage.PostInboxDetached];

  /// <summary>
  /// An occurrence as the temporal engine writes it: no destination, the schedule's metadata, and an envelope with the
  /// dispatch context every stored-by-SQL envelope reads as (outbox, never dispatched locally).
  /// </summary>
  private static OutboxBatchRow _firedOccurrenceRow(Guid messageId, Guid streamId, string? metadata = null, string? scope = null) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("{}"),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
      Hops = [],
    };
    var typeInfo = _jsonOpts.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));
    return _row(messageId, streamId) with {
      Destination = null,
      EventData = JsonSerializer.Serialize(envelope, typeInfo),
      Metadata = metadata ?? _occurrenceMetadata(),
      Scope = scope,
    };
  }

  private static ServiceProvider _servicesWithRealInvoker(IReceptorRegistry registry) {
    var services = new ServiceCollection();
    services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));
    return services.BuildServiceProvider();
  }

  private static OutboxDrainWorker _workerOver(
      ServiceProvider sp, IReceptorRegistry registry, IFailureChannel failure, IOutboxCompletionChannel completion,
      IMessagePublishStrategy publish, IOccurrencePublishGate? gate = null) =>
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
      lifecycleMessageDeserializer: new PassthroughDeserializer(),
      receptorRegistry: new NothingCompiledQuery(),
      runtimeReceptorRegistry: registry,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      leaseRenewalOptions: Microsoft.Extensions.Options.Options.Create(new LeaseRenewalWorkerOptions())) {
      OccurrenceGate = gate,
    };

  [Test]
  public async Task AnAttributeFreeReceptor_ReceivesADestinationlessOccurrence_Once_OnBothPathsAsync() {
    var registry = new StagedRegistry();
    var receptor = registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    await using var sp = _servicesWithRealInvoker(registry);
    var bulkWorker = _workerOver(sp, registry, failure, completion, new BulkSuccessStrategy());
    var singleWorker = _workerOver(sp, registry, failure, completion, new PublishStrategy());
    var inBulk = (Guid)TrackedGuid.New();
    var single = (Guid)TrackedGuid.New();

    await bulkWorker.PublishBulkAsync([_firedOccurrenceRow(inBulk, (Guid)TrackedGuid.New())], CancellationToken.None);
    var published = await singleWorker.PublishOneAsync(_firedOccurrenceRow(single, (Guid)TrackedGuid.New()), CancellationToken.None);
    await bulkWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await singleWorker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(receptor.Received).IsEquivalentTo([inBulk, single])
      .Because("a receptor with no [FireAt] is the one a consumer writes for a scheduled message, and each occurrence reaches it once");
    await Assert.That(published).IsTrue();
    await Assert.That(completion.AllIds).IsEquivalentTo([inBulk, single]);
    await Assert.That(failure.All).IsEmpty();
  }

  [Test]
  public async Task AReceptorAtTheDefaultStagesAndAtPreOutboxInline_RunsOncePerOccurrence_GeneratedOrRuntimeAsync() {
    var registry = new StagedRegistry();
    var generated = registry.AddGenerated("AtEveryStage", [.. _defaultStages, LifecycleStage.PreOutboxInline]);
    var runtime = registry.AddRuntime(new object(), [.. _defaultStages, LifecycleStage.PreOutboxInline]);
    var frameworkStyle = registry.AddRuntime(new object(), LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline);
    var completion = new CompletionChannel();
    await using var sp = _servicesWithRealInvoker(registry);
    var worker = _workerOver(sp, registry, new FailureChannel(), completion, new PublishStrategy());
    var messageId = (Guid)TrackedGuid.New();

    var published = await worker.PublishOneAsync(_firedOccurrenceRow(messageId, (Guid)TrackedGuid.New()), CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsTrue();
    await Assert.That(generated.Received).IsEquivalentTo([messageId]).Because("a generated receptor is one receptor at every stage it is registered at");
    await Assert.That(runtime.Received).IsEquivalentTo([messageId]).Because("one runtime instance is one receptor at every stage it is registered at");
    await Assert.That(frameworkStyle.Received).IsEquivalentTo([messageId]);
  }

  [Test]
  public async Task AReceptorAttributedWithAnotherStageOnly_IsNotHandedAnOccurrenceAsync() {
    var registry = new StagedRegistry();
    var localOnly = registry.AddGenerated("LocalOnly", LifecycleStage.LocalImmediateInline);
    var inboxOnly = registry.AddGenerated("InboxOnly", LifecycleStage.PostInboxDetached);
    var elsewhere = registry.AddGenerated("Elsewhere", LifecycleStage.PostInboxInline, LifecycleStage.PostLifecycleInline, LifecycleStage.PostOutboxDetached);
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    await using var sp = _servicesWithRealInvoker(registry);
    var worker = _workerOver(sp, registry, failure, completion, new PublishStrategy());
    var messageId = (Guid)TrackedGuid.New();

    var published = await worker.PublishOneAsync(_firedOccurrenceRow(messageId, (Guid)TrackedGuid.New()), CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsTrue();
    await Assert.That(localOnly.Received).IsEmpty().Because("only a receptor at both default stages has the default registration");
    await Assert.That(inboxOnly.Received).IsEmpty();
    await Assert.That(elsewhere.Stages).IsEquivalentTo([LifecycleStage.PostOutboxDetached])
      .Because("a stage its attribute names still fires as it always has, and no other");
    await Assert.That(completion.AllIds).IsEquivalentTo([messageId]);
    await Assert.That(failure.All).IsEmpty();
  }

  [Test]
  public async Task AnOccurrenceWithNoReceptorAtAll_CompletesNormally_OnBothPathsAsync() {
    var registry = new StagedRegistry();
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWithRealInvoker(registry);
    var bulkWorker = _workerOver(sp, registry, failure, completion, bulk);
    var singleWorker = _workerOver(sp, registry, failure, completion, new PublishStrategy());
    var streamId = (Guid)TrackedGuid.New();
    var inBulk = (Guid)TrackedGuid.New();
    var behind = (Guid)TrackedGuid.New();
    var single = (Guid)TrackedGuid.New();

    await bulkWorker.PublishBulkAsync([_firedOccurrenceRow(inBulk, streamId), _row(behind, streamId)], CancellationToken.None);
    var published = await singleWorker.PublishOneAsync(_firedOccurrenceRow(single, (Guid)TrackedGuid.New()), CancellationToken.None);
    await bulkWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await singleWorker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsTrue().Because("a message is not required to have a receptor");
    await Assert.That(completion.AllIds).IsEquivalentTo([inBulk, behind, single]).Because("nothing is held behind it");
    await Assert.That(failure.All).IsEmpty();
  }

  [Test]
  public async Task AThrowingDefaultStageReceptor_LeavesTheOccurrenceUncompleted_AndHoldsItsStream_OnTheBulkPathAsync() {
    var registry = new StagedRegistry();
    var receptor = registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWithRealInvoker(registry);
    var worker = _workerOver(sp, registry, failure, completion, bulk);
    var streamId = (Guid)TrackedGuid.New();
    var occurrenceId = (Guid)TrackedGuid.New();
    var behind = (Guid)TrackedGuid.New();
    var laterBatch = (Guid)TrackedGuid.New();
    var otherStream = (Guid)TrackedGuid.New();
    receptor.ThrowFor.Add(occurrenceId);

    await worker.PublishBulkAsync(
      [_firedOccurrenceRow(occurrenceId, streamId), _row(behind, streamId), _row(otherStream, (Guid)TrackedGuid.New())], CancellationToken.None);
    await worker.PublishBulkAsync([_row(laterBatch, streamId)], CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(receptor.Attempted).IsEquivalentTo([occurrenceId]);
    await Assert.That(bulk.BatchCalls.SelectMany(b => b).Select(w => w.MessageId)).IsEquivalentTo([otherStream])
      .Because("the rows behind the failed occurrence wait for its retry; the other stream is not held");
    await Assert.That(completion.AllIds).IsEquivalentTo([otherStream]);
    await Assert.That(failure.All.Select(f => f.MessageId)).IsEquivalentTo([occurrenceId]);
  }

  [Test]
  public async Task AThrowingDefaultStageReceptor_LeavesTheOccurrenceUncompleted_AndHoldsItsStream_OnTheSingleRowPathAsync() {
    var registry = new StagedRegistry();
    var receptor = registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWithRealInvoker(registry);
    var worker = _workerOver(sp, registry, failure, completion, bulk);
    var streamId = (Guid)TrackedGuid.New();
    var occurrenceId = (Guid)TrackedGuid.New();
    var behind = (Guid)TrackedGuid.New();
    var otherStream = (Guid)TrackedGuid.New();
    receptor.ThrowFor.Add(occurrenceId);

    var published = await worker.PublishOneAsync(_firedOccurrenceRow(occurrenceId, streamId), CancellationToken.None);
    await worker.PublishBulkAsync([_row(behind, streamId), _row(otherStream, (Guid)TrackedGuid.New())], CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsFalse();
    await Assert.That(receptor.Attempted).IsEquivalentTo([occurrenceId]);
    await Assert.That(bulk.BatchCalls.SelectMany(b => b).Select(w => w.MessageId)).IsEquivalentTo([otherStream])
      .Because("the stream stays stopped for the cycle behind the occurrence whose only delivery failed");
    await Assert.That(completion.AllIds).IsEquivalentTo([otherStream]);
    await Assert.That(failure.All.Select(f => f.MessageId)).IsEquivalentTo([occurrenceId]);
  }

  /// <summary>
  /// The reach is the destinationless occurrence's alone. A row that is sent, a row stored for the event store only, and
  /// an occurrence that is also sent keep exactly what they had: the drain hands none of them to a default-stage
  /// receptor (a sent one is received where its transport delivers it; a stored one ran its receptors when dispatched).
  /// </summary>
  [Test]
  public async Task ARowThatIsNotADestinationlessOccurrence_IsNeverHandedToADefaultStageReceptor_ByTheDrainAsync() {
    var registry = new StagedRegistry();
    var receptor = registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var completion = new CompletionChannel();
    var failure = new FailureChannel();
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWithRealInvoker(registry);
    var bulkWorker = _workerOver(sp, registry, failure, completion, bulk);
    var singleWorker = _workerOver(sp, registry, failure, completion, new PublishStrategy());
    OutboxBatchRow[] rows() => [
      _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()),
      _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()) with { Destination = null },
      _row((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()) with { Metadata = _occurrenceMetadata() },
    ];
    var inBulk = rows();
    var singly = rows();

    await bulkWorker.PublishBulkAsync([.. inBulk], CancellationToken.None);
    foreach (var row in singly) {
      await singleWorker.PublishOneAsync(row, CancellationToken.None);
    }
    await bulkWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await singleWorker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(receptor.Attempted).IsEmpty().Because("an ordinary message's default-stage receptor is not the drain's to run");
    await Assert.That(completion.AllIds).IsEquivalentTo(inBulk.Concat(singly).Select(r => r.MessageId));
    await Assert.That(failure.All).IsEmpty();
  }

  [Test]
  public async Task ADefaultStageReceptor_RunsUnderTheOccurrencesRunAsPrincipal_AndOnlyWhenTheGateLetsItAsync() {
    var registry = new StagedRegistry();
    var receptor = registry.AddGenerated("AttributeFreeReceptor", _defaultStages);
    var completion = new CompletionChannel();
    var gate = new ScriptedGate(OccurrencePublishDecision.Drop, OccurrencePublishDecision.Deferred, OccurrencePublishDecision.Proceed);
    await using var sp = _servicesWithRealInvoker(registry);
    var worker = _workerOver(sp, registry, new FailureChannel(), completion, new PublishStrategy(), gate);
    var principal = (Guid)TrackedGuid.New();
    var dropped = (Guid)TrackedGuid.New();
    var deferred = (Guid)TrackedGuid.New();
    var proceeds = (Guid)TrackedGuid.New();
    OutboxBatchRow row(Guid id) => _firedOccurrenceRow(id, (Guid)TrackedGuid.New(),
      metadata: $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "occurrence": 1, "authorityPrincipalId": "{{principal}}"}""",
      scope: """{"TenantId": "tenant-7"}""");

    await worker.PublishOneAsync(row(dropped), CancellationToken.None);
    await worker.PublishOneAsync(row(deferred), CancellationToken.None);
    await worker.PublishOneAsync(row(proceeds), CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(gate.Asked).IsEquivalentTo([dropped, deferred, proceeds]);
    await Assert.That(receptor.Received).IsEquivalentTo([proceeds]).Because("a dropped or deferred occurrence reaches no receptor at any stage");
    var (userId, tenantId) = receptor.Scopes.Single();
    await Assert.That(userId).IsEqualTo(principal.ToString()).Because("the receptor runs as the principal its schedule names");
    await Assert.That(tenantId).IsEqualTo("tenant-7");
  }

  /// <summary>What one registered receptor was handed.</summary>
  private sealed class Handed {
    public ConcurrentQueue<Guid> Attempted { get; } = new();
    public ConcurrentQueue<Guid> Received { get; } = new();
    public ConcurrentQueue<(string? UserId, string? TenantId)> Scopes { get; } = new();
    public ConcurrentQueue<LifecycleStage> Stages { get; } = new();
    public ConcurrentBag<Guid> ThrowFor { get; } = [];
  }

  /// <summary>
  /// A registry that answers per stage, as the generated one does: a generated receptor carries one id at every stage
  /// and no instance; a runtime registration carries its instance and an id that names its stage.
  /// </summary>
  private sealed class StagedRegistry : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    public Handed AddGenerated(string receptorId, params LifecycleStage[] stages) {
      var handed = new Handed();
      foreach (var stage in stages) {
        _add(stage, new ReceptorInfo(typeof(JsonElement), receptorId, _body(handed, stage)));
      }
      return handed;
    }

    public Handed AddRuntime(object instance, params LifecycleStage[] stages) {
      var handed = new Handed();
      foreach (var stage in stages) {
        _add(stage, new ReceptorInfo(typeof(JsonElement), $"runtime_{instance.GetHashCode()}_{stage}", _body(handed, stage), RuntimeInstance: instance));
      }
      return handed;
    }

    private static Func<IServiceProvider, object, IMessageEnvelope, ICallerInfo?, CancellationToken, ValueTask<object?>> _body(
        Handed handed, LifecycleStage registeredAt) =>
      (_, _, envelope, _, _) => {
        var id = envelope.MessageId.Value;
        handed.Attempted.Enqueue(id);
        handed.Stages.Enqueue(registeredAt);
        if (handed.ThrowFor.Contains(id)) {
          throw new TimeoutException("the receptor's dependency did not answer");
        }
        var scope = envelope.GetCurrentScope()?.Scope;
        handed.Scopes.Enqueue((scope?.UserId, scope?.TenantId));
        handed.Received.Enqueue(id);
        return ValueTask.FromResult<object?>(null);
      };

    private void _add(LifecycleStage stage, ReceptorInfo info) {
      if (!_byStage.TryGetValue(stage, out var list)) {
        _byStage[stage] = list = [];
      }
      list.Add(info);
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(JsonElement) && _byStage.TryGetValue(stage, out var list) ? list : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();

    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();

    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;

    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>
  /// The generated query's answer for a service whose receptors are all found through the registry: nothing compiled
  /// in at any stage, so the drain's stage gate decides on the registry alone.
  /// </summary>
  private sealed class NothingCompiledQuery : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType) => false;
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [];
  }
}
