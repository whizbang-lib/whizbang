// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// An occurrence the temporal engine fired reaches its receptor through the outbox drain (#3009). The engine writes the
/// occurrence into the outbox with no destination, so nothing dispatched it; the drain hands it to the receptors at
/// PreOutboxInline, where an ordinary destination-less row (an event stored for the event store only) is still passed
/// over. That hand-off is the occurrence's only delivery, so a receptor that fails leaves the row uncompleted and
/// reported as failed, to be tried again, on the single-row path and on the bulk path alike.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxLifecycleReach.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
public partial class OutboxDrainWorkerCoverageTests {
  private static string _occurrenceMetadata() =>
    $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "occurrence": 1, "deliveryGuarantee": 0, "authorityPrincipalId": null, "authorityClaims": null}""";

  private static OutboxBatchRow _occurrenceRow(Guid messageId, Guid streamId) =>
    _row(messageId, streamId) with { Destination = null, Metadata = _occurrenceMetadata() };

  private static ServiceProvider _servicesWith(IReceptorInvoker invoker) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton(invoker);
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task OnlyARowWithADestination_OrADestinationlessScheduleOccurrence_ReachesTheOutboxStagesAsync() {
    var id = (Guid)TrackedGuid.New();
    var sent = _work(id, "a-topic");
    var storedOnly = _work(id, destination: null);
    var occurrence = storedOnly with { MetadataJson = _occurrenceMetadata() };
    var sentOccurrence = sent with { MetadataJson = _occurrenceMetadata() };
    var mentionsTheKey = storedOnly with { MetadataJson = """{"note": "\"scheduleId\" is only text here"}""" };
    var scheduleIdIsNoId = storedOnly with { MetadataJson = """{"scheduleId": "not-a-guid"}""" };
    var emptyDestination = _work(id, destination: "") with { MetadataJson = "{}" };
    var scheduleIdIsANumber = storedOnly with { MetadataJson = """{"scheduleId": 7}""" };
    var withAuthority = storedOnly with {
      MetadataJson = $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "authorityPrincipalId": "{{(Guid)TrackedGuid.New()}}"}""",
    };

    await Assert.That(OutboxLifecycleReach.Reaches(sent)).IsTrue();
    await Assert.That(OutboxLifecycleReach.Reaches(storedOnly)).IsFalse().Because("an event stored for the event store only was dispatched already");
    await Assert.That(OutboxLifecycleReach.Reaches(emptyDestination)).IsFalse();
    await Assert.That(OutboxLifecycleReach.Reaches(occurrence)).IsTrue().Because("nothing dispatched an occurrence the engine fired");
    await Assert.That(OutboxLifecycleReach.IsLocalOccurrence(occurrence)).IsTrue();
    await Assert.That(OutboxLifecycleReach.IsLocalOccurrence(sentOccurrence)).IsFalse()
      .Because("an occurrence that is also sent is delivered by its transport, like any sent message");
    await Assert.That(OutboxLifecycleReach.Reaches(mentionsTheKey)).IsFalse();
    await Assert.That(OutboxLifecycleReach.Reaches(scheduleIdIsNoId)).IsFalse();
    await Assert.That(OutboxLifecycleReach.Reaches(scheduleIdIsANumber)).IsFalse();
    await Assert.That(OutboxLifecycleReach.Reaches(withAuthority)).IsTrue();
  }

  [Test]
  public async Task ADestinationlessOccurrence_IsHandedToTheReceptorsAtPreOutboxInlineAsync() {
    var failure = new FailureChannel();
    var worker = _buildDirectCallWorker(failure);
    var invoker = new CapturingReceptorInvoker();
    var work = _work((Guid)TrackedGuid.New(), destination: null) with { MetadataJson = _occurrenceMetadata() };

    var delivered = await worker.InvokeOutboxLifecycleStageAsync(
      work, work.Envelope, invoker, LifecycleStage.PreOutboxDetached, LifecycleStage.PreOutboxInline, "PreOutbox", CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(delivered).IsTrue();
    await Assert.That(invoker.Stages).Contains(LifecycleStage.PreOutboxInline);
    await Assert.That(failure.All).IsEmpty();
  }

  [Test]
  public async Task AnOccurrenceWhoseReceptorFails_IsNotCompleted_AndIsReportedFailed_OnTheSingleRowPathAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var invoker = new ThrowingAtPreOutboxInvoker();
    await using var sp = _servicesWith(invoker);
    var worker = _buildDirectCallWorker(failure, completion, new ThrowIfCalledPublishStrategy(), deserializer: new PassthroughDeserializer(), sp: sp);
    var messageId = (Guid)TrackedGuid.New();

    var published = await worker.PublishOneAsync(_occurrenceRow(messageId, (Guid)TrackedGuid.New()), CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsFalse();
    await Assert.That(invoker.Attempts).IsEqualTo(1);
    await Assert.That(completion.AllIds).IsEmpty().Because("its only delivery failed, so the row stays to be tried again");
    await Assert.That(failure.All.Select(f => f.MessageId)).IsEquivalentTo([messageId]);
  }

  [Test]
  public async Task AnOccurrenceWhoseReceptorFails_IsLeftOutOfTheBatch_WhileItsNeighborIsPublished_OnTheBulkPathAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var invoker = new ThrowingAtPreOutboxInvoker { OnlyForOccurrences = true };
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWith(invoker);
    var worker = _buildDirectCallWorker(failure, completion, bulk, deserializer: new PassthroughDeserializer(), sp: sp);
    var streamId = (Guid)TrackedGuid.New();
    var occurrenceId = (Guid)TrackedGuid.New();
    var neighborId = (Guid)TrackedGuid.New();

    await worker.PublishBulkAsync([_occurrenceRow(occurrenceId, streamId), _row(neighborId, streamId)], CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(bulk.BatchCalls.Single().Select(w => w.MessageId)).IsEquivalentTo([neighborId]);
    await Assert.That(completion.AllIds).IsEquivalentTo([neighborId]);
    await Assert.That(failure.All.Select(f => f.MessageId)).IsEquivalentTo([occurrenceId]);
  }

  /// <summary>
  /// The rule above is the occurrence's alone. A row with a destination keeps the behavior it always had: its receptor
  /// failing at PreOutboxInline is reported and does not stop the publish or the completion, on either path, because the
  /// transport delivers it. That holds for a schedule occurrence that is also sent.
  /// </summary>
  [Test]
  public async Task ARowWithADestination_WhoseReceptorFails_IsStillPublishedAndCompleted_OnBothPaths_OccurrenceOrNotAsync() {
    var failure = new FailureChannel();
    var completion = new CompletionChannel();
    var invoker = new ThrowingAtPreOutboxInvoker();
    var bulk = new BulkSuccessStrategy();
    var single = new PublishStrategy();
    await using var sp = _servicesWith(invoker);
    var bulkWorker = _buildDirectCallWorker(failure, completion, bulk, deserializer: new PassthroughDeserializer(), sp: sp);
    var singleWorker = _buildDirectCallWorker(failure, completion, single, deserializer: new PassthroughDeserializer(), sp: sp);
    var ordinaryInBulk = (Guid)TrackedGuid.New();
    var sentOccurrenceInBulk = (Guid)TrackedGuid.New();
    var ordinarySingle = (Guid)TrackedGuid.New();
    var sentOccurrenceSingle = (Guid)TrackedGuid.New();
    static OutboxBatchRow sentOccurrence(Guid id) => _row(id, (Guid)TrackedGuid.New()) with { Metadata = _occurrenceMetadata() };

    await bulkWorker.PublishBulkAsync([_row(ordinaryInBulk, (Guid)TrackedGuid.New()), sentOccurrence(sentOccurrenceInBulk)], CancellationToken.None);
    var publishedOrdinary = await singleWorker.PublishOneAsync(_row(ordinarySingle, (Guid)TrackedGuid.New()), CancellationToken.None);
    var publishedOccurrence = await singleWorker.PublishOneAsync(sentOccurrence(sentOccurrenceSingle), CancellationToken.None);
    await bulkWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await singleWorker.DetachedWork.DrainAsync(CancellationToken.None);

    Guid[] all = [ordinaryInBulk, sentOccurrenceInBulk, ordinarySingle, sentOccurrenceSingle];
    await Assert.That(invoker.Attempts).IsEqualTo(4);
    await Assert.That(publishedOrdinary && publishedOccurrence).IsTrue();
    await Assert.That(bulk.BatchCalls.Single().Select(w => w.MessageId)).IsEquivalentTo([ordinaryInBulk, sentOccurrenceInBulk]);
    await Assert.That(single.Published.Select(w => w.MessageId)).IsEquivalentTo([ordinarySingle, sentOccurrenceSingle]);
    await Assert.That(completion.AllIds).IsEquivalentTo(all).Because("a sent row is completed whatever its pre-outbox receptor did");
    await Assert.That(failure.All.Select(f => f.MessageId)).IsEquivalentTo(all).Because("and each failure is reported, as before");
  }

  [Test]
  public async Task AnOccurrenceWhoseReceptorSucceeds_IsCompleted_OnBothPathsAsync() {
    var completion = new CompletionChannel();
    var invoker = new ThrowingAtPreOutboxInvoker { Throws = false };
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWith(invoker);
    var bulkWorker = _buildDirectCallWorker(new FailureChannel(), completion, bulk, deserializer: new PassthroughDeserializer(), sp: sp);
    var singleWorker = _buildDirectCallWorker(new FailureChannel(), completion, new PublishStrategy(), deserializer: new PassthroughDeserializer(), sp: sp);
    var inBulk = (Guid)TrackedGuid.New();
    var single = (Guid)TrackedGuid.New();

    await bulkWorker.PublishBulkAsync([_occurrenceRow(inBulk, (Guid)TrackedGuid.New())], CancellationToken.None);
    var published = await singleWorker.PublishOneAsync(_occurrenceRow(single, (Guid)TrackedGuid.New()), CancellationToken.None);
    await bulkWorker.DetachedWork.DrainAsync(CancellationToken.None);
    await singleWorker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(published).IsTrue();
    await Assert.That(invoker.Attempts).IsEqualTo(2).Because("each occurrence was handed to its receptor once");
    await Assert.That(completion.AllIds).IsEquivalentTo([inBulk, single]);
  }

  /// <summary>An invoker whose PreOutboxInline stage throws, for every message or only for schedule occurrences.</summary>
  private sealed class ThrowingAtPreOutboxInvoker : IReceptorInvoker {
    private int _attempts;

    public bool Throws { get; init; } = true;

    /// <summary>Throw only for a message with no destination hop: the occurrence, not its neighbor.</summary>
    public bool OnlyForOccurrences { get; init; }

    public int Attempts => Volatile.Read(ref _attempts);

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage != LifecycleStage.PreOutboxInline) {
        return ValueTask.CompletedTask;
      }
      var attempt = Interlocked.Increment(ref _attempts);
      return Throws && (!OnlyForOccurrences || attempt == 1)
        ? ValueTask.FromException(new TimeoutException("the key store did not answer"))
        : ValueTask.CompletedTask;
    }
  }

  // ---- the pre-fire hook and the run-as principal (#3018) ----

  private static OutboxDrainWorker _gatedWorker(
      ServiceProvider sp, IOccurrencePublishGate gate, CompletionChannel completion, IMessagePublishStrategy publish) =>
    new(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new ServiceInstanceProvider(),
      drainChannel: new DrainChannel(),
      completionChannel: completion,
      failureChannel: new FailureChannel(),
      options: Microsoft.Extensions.Options.Options.Create(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      jsonOptions: _jsonOpts,
      logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxDrainWorker>.Instance,
      publishStrategy: publish,
      lifecycleMessageDeserializer: new PassthroughDeserializer(),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      governor: OutboxDrainWorker.CreateDefaultGovernor(new OutboxDrainWorkerOptions { Enabled = true, MaxPerStream = 100 }),
      leaseRenewalOptions: Microsoft.Extensions.Options.Options.Create(new LeaseRenewalWorkerOptions())) {
      OccurrenceGate = gate,
    };

  [Test]
  [Arguments(OccurrencePublishDecision.Drop, true)]
  [Arguments(OccurrencePublishDecision.Deferred, false)]
  public async Task TheGate_IsAskedBeforeAnOccurrenceIsDelivered_AndADroppedOrDeferredOneReachesNoReceptor_OnTheSingleRowPathAsync(
      OccurrencePublishDecision decision, bool completed) {
    var completion = new CompletionChannel();
    var invoker = new CapturingReceptorInvoker();
    var gate = new ScriptedGate(decision);
    await using var sp = _servicesWith(invoker);
    var worker = _gatedWorker(sp, gate, completion, new ThrowIfCalledPublishStrategy());
    var messageId = (Guid)TrackedGuid.New();

    var published = await worker.PublishOneAsync(_occurrenceRow(messageId, (Guid)TrackedGuid.New()), CancellationToken.None);

    await Assert.That(gate.Asked).IsEquivalentTo([messageId]);
    await Assert.That(invoker.Stages).IsEmpty().Because("the hook's verdict comes before anything of the occurrence runs");
    await Assert.That(published).IsEqualTo(completed)
      .Because("a dropped occurrence is done; a deferred one stays, and the rows behind it on its stream wait for it");
    await Assert.That(completion.AllIds.Contains(messageId)).IsEqualTo(completed);
  }

  [Test]
  public async Task TheGate_IsAskedOnTheBulkPath_AndOnlyAboutOccurrencesAsync() {
    var completion = new CompletionChannel();
    var invoker = new CapturingReceptorInvoker();
    var gate = new ScriptedGate(OccurrencePublishDecision.Drop, OccurrencePublishDecision.Deferred, OccurrencePublishDecision.Proceed);
    var bulk = new BulkSuccessStrategy();
    await using var sp = _servicesWith(invoker);
    var worker = _gatedWorker(sp, gate, completion, bulk);
    var dropped = (Guid)TrackedGuid.New();
    var deferred = (Guid)TrackedGuid.New();
    var proceeds = (Guid)TrackedGuid.New();
    var ordinary = (Guid)TrackedGuid.New();

    await worker.PublishBulkAsync([
      _occurrenceRow(dropped, (Guid)TrackedGuid.New()), _occurrenceRow(deferred, (Guid)TrackedGuid.New()),
      _occurrenceRow(proceeds, (Guid)TrackedGuid.New()), _row(ordinary, (Guid)TrackedGuid.New()),
    ], CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(gate.Asked).IsEquivalentTo([dropped, deferred, proceeds]).Because("an ordinary message is never the gate's");
    await Assert.That(bulk.BatchCalls.Single().Select(w => w.MessageId)).IsEquivalentTo([proceeds, ordinary]);
    await Assert.That(completion.AllIds).IsEquivalentTo([dropped, proceeds, ordinary])
      .Because("a dropped occurrence is completed without being delivered; a deferred one is left for its new time");
  }

  [Test]
  public async Task AnOccurrence_IsDeliveredUnderItsRunAsPrincipal_InTheSchedulesScope_AndOneWithNoPrincipalCarriesNoneAsync() {
    var principal = (Guid)TrackedGuid.New();
    var withPrincipal = _work((Guid)TrackedGuid.New(), destination: null) with {
      MetadataJson = $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "occurrence": 1, "authorityPrincipalId": "{{principal}}"}""",
    };
    var noPrincipal = _work((Guid)TrackedGuid.New(), destination: null) with { MetadataJson = _occurrenceMetadata() };
    var ordinary = _work((Guid)TrackedGuid.New(), "a-topic");

    OccurrenceRunAs.Apply(withPrincipal, """{"TenantId": "tenant-7", "UserId": "someone-else"}""");
    OccurrenceRunAs.Apply(noPrincipal, """{"TenantId": "tenant-7"}""");
    OccurrenceRunAs.Apply(ordinary, null);
    var unreadableScope = _work((Guid)TrackedGuid.New(), destination: null) with { MetadataJson = withPrincipal.MetadataJson };
    OccurrenceRunAs.Apply(unreadableScope, "not json");
    var noScope = _work((Guid)TrackedGuid.New(), destination: null) with { MetadataJson = withPrincipal.MetadataJson };
    OccurrenceRunAs.Apply(noScope, null);
    var scopeIsNoObject = _work((Guid)TrackedGuid.New(), destination: null) with { MetadataJson = withPrincipal.MetadataJson };
    OccurrenceRunAs.Apply(scopeIsNoObject, """["tenant-7"]""");
    var tenantIsNoText = _work((Guid)TrackedGuid.New(), destination: null) with { MetadataJson = withPrincipal.MetadataJson };
    OccurrenceRunAs.Apply(tenantIsNoText, """{"TenantId": 7}""");

    var scope = withPrincipal.Envelope.GetCurrentScope()!.Scope;
    await Assert.That(scope.UserId).IsEqualTo(principal.ToString()).Because("the occurrence runs as the principal its schedule names");
    await Assert.That(scope.TenantId).IsEqualTo("tenant-7").Because("in the scope its schedule was created with");
    await Assert.That(noPrincipal.Envelope.GetCurrentScope()).IsNull()
      .Because("a schedule stored with no principal runs as no one, and the service's message security decides, as for any message with no caller");
    await Assert.That(ordinary.Envelope.Hops).IsEmpty();
    await Assert.That(unreadableScope.Envelope.GetCurrentScope()!.Scope.UserId).IsEqualTo(principal.ToString());
    await Assert.That(unreadableScope.Envelope.GetCurrentScope()!.Scope.TenantId).IsNull();
    foreach (var tenantless in new[] { noScope, scopeIsNoObject, tenantIsNoText }) {
      await Assert.That(tenantless.Envelope.GetCurrentScope()!.Scope.UserId).IsEqualTo(principal.ToString())
        .Because("a schedule with no tenant in its scope still runs as its principal");
      await Assert.That(tenantless.Envelope.GetCurrentScope()!.Scope.TenantId).IsNull();
    }
  }

  [Test]
  public async Task WithNoGateRegistered_OrTheHostsOwn_AnOccurrenceProceedsAsync() {
    var completion = new CompletionChannel();
    // Services put together by hand, with a receptor invoker and no gate; and a host's services, whose default gate proceeds.
    await using var bare = new ServiceCollection().AddSingleton<IReceptorInvoker>(new CapturingReceptorInvoker()).BuildServiceProvider();
    await using var hosted = _servicesWith(new CapturingReceptorInvoker());
    var onBare = _buildDirectCallWorker(new FailureChannel(), completion, new PublishStrategy(), deserializer: new PassthroughDeserializer(), sp: bare);
    var onHosted = _buildDirectCallWorker(new FailureChannel(), completion, new PublishStrategy(), deserializer: new PassthroughDeserializer(), sp: hosted);
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();

    var publishedBare = await onBare.PublishOneAsync(_occurrenceRow(first, (Guid)TrackedGuid.New()), CancellationToken.None);
    var publishedHosted = await onHosted.PublishOneAsync(_occurrenceRow(second, (Guid)TrackedGuid.New()), CancellationToken.None);
    await onHosted.PublishOneAsync(_occurrenceRow((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()), CancellationToken.None);

    await Assert.That(publishedBare && publishedHosted).IsTrue();
    await Assert.That(completion.AllIds.Count).IsEqualTo(3).Because("the gate is resolved once and every occurrence proceeds");
  }

  /// <summary>A gate that answers each occurrence it is asked about with the next scripted decision.</summary>
  private sealed class ScriptedGate(params OccurrencePublishDecision[] decisions) : IOccurrencePublishGate {
    private int _next;

    public System.Collections.Concurrent.ConcurrentQueue<Guid> Asked { get; } = new();

    public ValueTask<OccurrencePublishDecision> EvaluateAsync(OutboxWork work, CancellationToken cancellationToken = default) {
      Asked.Enqueue(work.MessageId);
      return ValueTask.FromResult(decisions[Math.Min(Interlocked.Increment(ref _next) - 1, decisions.Length - 1)]);
    }
  }
}
