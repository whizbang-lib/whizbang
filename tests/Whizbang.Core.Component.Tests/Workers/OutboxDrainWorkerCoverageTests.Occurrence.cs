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
}
