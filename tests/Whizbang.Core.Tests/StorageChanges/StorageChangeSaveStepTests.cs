// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.StorageChanges;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: the save step holds what publishing a batch writes and stores it with the batch's provider ids and position, in
/// one save. Nothing is stored before it, nothing is acknowledged unless it happened, and a change another caller
/// dispatched meanwhile is dropped with everything held for it. The transaction itself is covered on each Postgres driver.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeSaveStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeOutbox.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
public class StorageChangeSaveStepTests {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

  private sealed class Harness : IAsyncDisposable {
    private readonly ServiceProvider _provider;

    public Harness(IConsumerRegistry? consumers = null) {
      var services = new ServiceCollection();
      services.AddLogging();
      services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
      services.AddSingleton(new WorkCoordinatorOptions());
      services.Configure<Whizbang.Core.Workers.ClaimWorkerOptions>(options => options.PartitionCount = 7);
      services.AddSingleton<IWorkCoordinator>(Coordinator);
      if (consumers is not null) {
        services.AddSingleton(consumers);
      }
      _provider = services.BuildServiceProvider();
      Options.Watches["w"] = new StorageChangeWatch();
      Step = new StorageChangeSaveStep(Source, Options,
        new StorageChangeSaveServices(Ledger, Publisher, _provider.GetRequiredService<IServiceScopeFactory>()));
    }

    public FakeStorageChangeSource Source { get; } = new(StorageChangeCapabilities.AllKinds);
    public StorageChangeOptions Options { get; } = new();
    public InMemoryStorageChangeLedger Ledger { get; } = new();
    public RecordingCoordinator Coordinator { get; } = new();
    public HoldingPublisher Publisher { get; } = new();
    public StorageChangeSaveStep Step { get; }

    public ValueTask DisposeAsync() {
      Ledger.Dispose();
      return _provider.DisposeAsync();
    }
  }

  /// <summary>Publishes as the dispatcher does under a held outbox: each change's message goes to the open collector.</summary>
  private sealed class HoldingPublisher : IStorageChangePublisher {
    public List<string> Published { get; } = [];
    public Func<IStorageChangeEvent, Task>? BeforeHolding { get; set; }
    public Func<string, OutboxMessage> Message { get; set; } = static id => _message(id);

    public async Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) {
      Published.Add(change.ProviderEventId);
      if (BeforeHolding is { } before) {
        await before(change);
      }
      DispatchOutboxCollector.Current!.Add(Message(change.ProviderEventId));
    }
  }

  private sealed class RecordingCoordinator : IWorkCoordinator {
    public List<string> Stored { get; } = [];
    public List<Guid> StoredIds { get; } = [];
    public int PartitionCount { get; private set; }
    public Func<Exception>? Fail { get; set; }

    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) {
      if (Fail is { } fail) {
        throw fail();
      }
      Stored.AddRange(messages.Select(m => m.MessageType));
      StoredIds.AddRange(messages.Select(m => m.MessageId));
      PartitionCount = partitionCount;
      return Task.CompletedTask;
    }

    public List<InboxMessage> Inbox { get; } = [];
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) {
      Inbox.AddRange(messages);
      return Task.CompletedTask;
    }
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }

  private static OutboxMessage _message(string type, DispatchModes mode = DispatchModes.Outbox) {
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = mode, Source = MessageSource.Outbox },
    };
    return new OutboxMessage {
      MessageId = envelope.MessageId.Value,
      Destination = "storage",
      Envelope = envelope,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
      EnvelopeType = "test",
      StreamId = Guid.CreateVersion7(),
      IsEvent = true,
      MessageType = type,
    };
  }

  private static StorageChangeBatch _batch(string? cursor, params string[] ids) => new([.. ids.Select(id => FakeStorageChangeSource.Change(id))], cursor);

  [Test]
  public async Task Save_StoresWhatWasHeld_OnlyOnceTheWholeBatchIsPublishedAsync() {
    await using var harness = new Harness();
    var storedWhilePublishing = 0;
    harness.Publisher.BeforeHolding = _ => {
      storedWhilePublishing += harness.Coordinator.Stored.Count;
      return Task.CompletedTask;
    };

    var pass = await harness.Step.SaveAsync(_batch("1", "e1", "e2"), readPosition: null, default);

    await Assert.That(pass).IsEqualTo(new StorageChangePass("fake", 2, 2, 0, 0, "1", Advanced: true));
    await Assert.That(storedWhilePublishing).IsEqualTo(0).Because("a publish only holds its messages; the save stores them");
    await Assert.That(harness.Coordinator.Stored).IsEquivalentTo(["e1", "e2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(harness.Coordinator.PartitionCount).IsEqualTo(7).Because("the messages are stored with the service's partition count");
    await Assert.That(harness.Source.Acknowledged.Count).IsEqualTo(1);
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsEqualTo("1");
  }

  [Test]
  public async Task Save_PutsEachEventInTheServicesOwnInbox_ToBeHandledOnceItIsSavedAsync() {
    await using var harness = new Harness();

    _ = await harness.Step.SaveAsync(_batch("1", "e1", "e2"), null, default);

    var inbox = harness.Coordinator.Inbox;
    await Assert.That(inbox.Select(m => m.MessageType)).IsEquivalentTo(["e1", "e2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(inbox.Select(m => m.MessageId)).IsEquivalentTo(harness.Coordinator.StoredIds, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("it is the same message as the one sent out, so the copy that comes back is a duplicate");
    await Assert.That(inbox.All(static m => m is { IsEvent: true, Envelope.DispatchContext: { LocalDeferred: true, CompletesAfterHandling: true } })).IsTrue();
  }

  [Test]
  public async Task Save_LeavesTheInboxAlone_ForWhatTheServiceDoesNotHandle_OrAlreadyDidAsync() {
    await using var unconsumed = new Harness(new Consumers("e2"));
    await using var handled = new Harness();
    await using var command = new Harness();
    handled.Publisher.Message = static id => _message(id, DispatchModes.Both);
    command.Publisher.Message = static id => _message(id) with { IsEvent = false };

    _ = await unconsumed.Step.SaveAsync(_batch("1", "e1", "e2"), null, default);
    _ = await handled.Step.SaveAsync(_batch("1", "e1"), null, default);
    _ = await command.Step.SaveAsync(_batch("1", "e1"), null, default);

    await Assert.That(unconsumed.Coordinator.Inbox.Select(m => m.MessageType)).IsEquivalentTo(["e2"]);
    await Assert.That(handled.Coordinator.Inbox.Count).IsEqualTo(0).Because("a publisher that ran the service's handlers is not run after");
    await Assert.That(command.Coordinator.Inbox.Count).IsEqualTo(0);
    await Assert.That(handled.Coordinator.Stored).IsEquivalentTo(["e1"]);
  }

  private sealed class Consumers(string consumed) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => messageType == consumed;
  }

  [Test]
  public async Task AStoreThatFails_SavesAndAcknowledgesNothing_AndTheNextAttemptSavesItAllAsync() {
    await using var harness = new Harness();
    harness.Coordinator.Fail = () => new TimeoutException("the store failed");

    await Assert.That(async () => await harness.Step.SaveAsync(_batch("1", "e1"), null, default)).Throws<TimeoutException>();
    var acknowledged = harness.Source.Acknowledged.Count;
    var position = await harness.Ledger.ReadCursorAsync("fake", default);
    harness.Coordinator.Fail = null;
    var retry = await harness.Step.SaveAsync(_batch("1", "e1"), null, default);

    await Assert.That(acknowledged).IsEqualTo(0);
    await Assert.That(position).IsNull();
    await Assert.That(retry.Dispatched).IsEqualTo(1);
    await Assert.That(harness.Coordinator.Stored).IsEquivalentTo(["e1"]);
  }

  [Test]
  public async Task AStoreCanceledByItsOwnFailure_IsAFailure_NotAnUnsavedBatchAsync() {
    await using var harness = new Harness();
    harness.Coordinator.Fail = () => new OperationCanceledException("the command was canceled");

    await Assert.That(async () => await harness.Step.SaveAsync(_batch("1", "e1"), null, default)).Throws<OperationCanceledException>();

    await Assert.That(harness.Source.Acknowledged.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AChangeAnotherCallerDispatchesMeanwhile_IsDropped_AndTheRestIsSavedAsync() {
    await using var harness = new Harness();
    harness.Publisher.BeforeHolding = change => change.ProviderEventId == "e2"
      ? harness.Ledger.SaveAsync("fake", read: null, next: null, _t0, "e1")
      : Task.CompletedTask;

    var pass = await harness.Step.SaveAsync(_batch(null, "e1", "e2"), null, default);

    await Assert.That(pass).IsEqualTo(new StorageChangePass("fake", 2, 1, 1, 0, null));
    await Assert.That(harness.Coordinator.Stored).IsEquivalentTo(["e2"]).Because("what was held for e1 goes with it");
    await Assert.That(harness.Source.Acknowledged.Count).IsEqualTo(1);
  }

  [Test]
  public async Task WhenEveryChangeWasDispatchedMeanwhile_TheBatchIsStillAcknowledgedAsync() {
    await using var harness = new Harness();
    harness.Publisher.BeforeHolding = _ => harness.Ledger.SaveAsync("fake", read: null, next: null, _t0, "e1");

    var pass = await harness.Step.SaveAsync(_batch("1", "e1"), null, default);

    await Assert.That(pass).IsEqualTo(new StorageChangePass("fake", 1, 0, 1, 0, "1", Advanced: true));
    await Assert.That(harness.Coordinator.Stored.Count).IsEqualTo(0);
    await Assert.That(harness.Source.Acknowledged.Count).IsEqualTo(1);
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsEqualTo("1");
  }

  [Test]
  public async Task APositionAnotherReaderMoved_SavesAndAcknowledgesNothingAsync() {
    await using var harness = new Harness();
    harness.Publisher.BeforeHolding = _ => harness.Ledger.SaveAsync("fake", read: null, next: "theirs", _t0);

    var pass = await harness.Step.SaveAsync(_batch("1", "e1"), null, default);

    await Assert.That(pass).IsEqualTo(new StorageChangePass("fake", 1, 0, 0, 0, null, PositionMoved: true));
    await Assert.That(harness.Coordinator.Stored.Count).IsEqualTo(0);
    await Assert.That(harness.Source.Acknowledged.Count).IsEqualTo(0);
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsEqualTo("theirs");
  }

  [Test]
  public async Task AnUnchangedPositionWithNothingWanted_IsNotSavedAgainAsync() {
    await using var harness = new Harness();

    var pass = await harness.Step.SaveAsync(StorageChangeBatch.Empty("never saved"), "never saved", default);

    await Assert.That(pass.PositionMoved).IsFalse().Because("there is nothing to save, so nothing checks the position");
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsNull();
  }

  [Test]
  public async Task APublishThatFails_KeepsTheChangesBeforeIt_AndReportsASaveThatFailsTooAsync() {
    await using var harness = new Harness();
    harness.Publisher.BeforeHolding = change =>
      change.ProviderEventId == "e2" ? throw new InvalidOperationException("publish failed") : Task.CompletedTask;
    harness.Coordinator.Fail = () => new TimeoutException("the store failed");

    var both = await Assert.That(async () => await harness.Step.SaveAsync(_batch("1", "e1", "e2", "e3"), null, default)).Throws<AggregateException>();
    harness.Coordinator.Fail = null;
    await Assert.That(async () => await harness.Step.SaveAsync(_batch("1", "e1", "e2", "e3"), null, default)).Throws<InvalidOperationException>();

    await Assert.That(both!.InnerExceptions.Select(e => e.GetType())).IsEquivalentTo([typeof(InvalidOperationException), typeof(TimeoutException)]);
    await Assert.That(harness.Coordinator.Stored).IsEquivalentTo(["e1"]).Because("e1 was handled, so it is kept, and not handled again");
    await Assert.That(harness.Publisher.Published).IsEquivalentTo(["e1", "e2", "e1", "e2"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the batch stops at the change that fails, so an object's later change never overtakes it");
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsNull();
    await Assert.That(harness.Source.Acknowledged.Count).IsEqualTo(0);
  }

  [Test]
  public async Task ABatchTakenInsideAHandling_IsPublishedOutsideIt_AndLeavesItAsItWasAsync() {
    await using var harness = new Harness();
    IMessageEnvelope? seen = _message("unset").Envelope;
    harness.Publisher.BeforeHolding = _ => {
      seen = ReceptorHandling.Current;
      return Task.CompletedTask;
    };
    var handling = _message("tick").Envelope;
    IMessageEnvelope? after;
    using (ReceptorHandling.Enter(handling)) {
      using var outer = DispatchOutboxCollector.BeginCollecting();

      _ = await harness.Step.SaveAsync(_batch("1", "e1"), null, default);
      after = ReceptorHandling.Current;

      await Assert.That(outer.Collector.Collected.Count).IsEqualTo(0).Because("the events commit with the save, not with the handling around it");
    }

    await Assert.That(seen).IsNull()
      .Because("an id derived from the handling would repeat on its retry, for a change the first run never saw, and be absorbed");
    await Assert.That(after).IsSameReferenceAs(handling);
    await Assert.That(harness.Coordinator.Stored).IsEquivalentTo(["e1"]);
  }

  [Test]
  public async Task Save_RefusesAMissingBatchAsync() {
    await using var harness = new Harness();

    await Assert.That(harness.Step.HasWatches).IsTrue();
    await Assert.That(async () => await harness.Step.SaveAsync(null!, null, default)).Throws<ArgumentNullException>();
  }
}
