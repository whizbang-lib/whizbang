// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: each storage change event is published through the dispatcher by its concrete type, so routing and the event
/// store see the real event; without a dispatcher the publish fails rather than dropping the change.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeReader.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#how-a-change-becomes-an-event</docs>
public class DispatcherStorageChangePublisherTests {
  private static readonly StorageObjectLocation _location = new("p", "a", "c", "x.txt");

  [Test]
  public async Task Publish_PublishesEachEventByItsConcreteTypeAsync() {
    var dispatcher = new StorageEventRecordingDispatcher();
    await using var services = new ServiceCollection().AddSingleton<IDispatcher>(dispatcher).BuildServiceProvider();
    var publisher = new DispatcherStorageChangePublisher(services.GetRequiredService<IServiceScopeFactory>());
    var kinds = new[] {
      StorageChangeKind.ObjectCreated, StorageChangeKind.ObjectContentUpdated, StorageChangeKind.ObjectPropertiesChanged,
      StorageChangeKind.ObjectDeleted, StorageChangeKind.ObjectRenamed, StorageChangeKind.ContainerCreated, StorageChangeKind.ContainerDeleted,
      StorageChangeKind.ObjectWritten,
    };
    var events = kinds.Select(kind => new StorageChange {
      Kind = kind,
      Location = _location,
      PreviousLocation = _location with { Path = "old.txt" },
      OccurredAt = DateTimeOffset.UnixEpoch,
      ProviderEventId = kind.ToString(),
    }.ToEvent("s")).ToList();

    foreach (var e in events) {
      await publisher.PublishAsync(e, default);
    }

    await Assert.That(dispatcher.Published.Select(p => p.PublishedAs)).IsEquivalentTo(events.Select(e => e.GetType()),
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(dispatcher.Published.Select(p => p.Event)).IsEquivalentTo(events.Cast<object?>(),
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task Publish_WithAnOutbox_GoesToItAlone_SoNoHandlerRunsBeforeTheSaveAsync() {
    var dispatcher = new StorageEventRecordingDispatcher();
    await using var services = new ServiceCollection().AddSingleton<IDispatcher>(dispatcher)
      .AddSingleton<Whizbang.Core.Messaging.IWorkCoordinatorStrategy>(new UnusedStrategy()).BuildServiceProvider();
    var publisher = new DispatcherStorageChangePublisher(services.GetRequiredService<IServiceScopeFactory>());
    var e = new StorageChange { Kind = StorageChangeKind.ObjectDeleted, Location = _location, OccurredAt = default, ProviderEventId = "x" }.ToEvent("s");

    await publisher.PublishAsync(e, default);

    var routed = (Whizbang.Core.Dispatch.IRouted)dispatcher.Published.Single().Event!;
    await Assert.That(routed.Mode).IsEqualTo(Whizbang.Core.Dispatch.DispatchModes.Outbox);
    await Assert.That(routed.Value).IsSameReferenceAs(e);
  }

  [Test]
  public async Task Publish_IsTheSystemsAct_ForNoOneTenantAsync() {
    var dispatcher = new StorageEventRecordingDispatcher();
    await using var services = new ServiceCollection().AddSingleton<IDispatcher>(dispatcher).BuildServiceProvider();
    var publisher = new DispatcherStorageChangePublisher(services.GetRequiredService<IServiceScopeFactory>());

    await publisher.PublishAsync(
      new StorageChange { Kind = StorageChangeKind.ObjectDeleted, Location = _location, OccurredAt = default, ProviderEventId = "x" }.ToEvent("s"), default);

    await Assert.That(dispatcher.Callers.Single()?.Scope.TenantId).IsEqualTo(Whizbang.Core.Lenses.TenantConstants.AllTenants)
      .Because("nobody's request made the change, and a service that requires a caller refuses a message that has none");
    await Assert.That(Whizbang.Core.Security.ScopeContextAccessor.CurrentContext).IsNull().Because("the context is the publish's alone");
  }

  [Test]
  public async Task Publish_WithoutADispatcher_FailsRatherThanDroppingTheChangeAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();
    var publisher = new DispatcherStorageChangePublisher(services.GetRequiredService<IServiceScopeFactory>());
    var e = new StorageChange { Kind = StorageChangeKind.ObjectDeleted, Location = _location, OccurredAt = default, ProviderEventId = "x" }.ToEvent("s");

    await Assert.That(() => publisher.PublishAsync(e, default)).Throws<InvalidOperationException>().WithMessageMatching("*IDispatcher*");
    await Assert.That(() => publisher.PublishAsync(null!, default)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Publish_AnEventOfAnotherType_IsRefusedAsync() {
    await using var services = new ServiceCollection().AddSingleton<IDispatcher>(new StorageEventRecordingDispatcher()).BuildServiceProvider();
    var publisher = new DispatcherStorageChangePublisher(services.GetRequiredService<IServiceScopeFactory>());

    await Assert.That(() => publisher.PublishAsync(new ForeignStorageEvent(), default)).Throws<ArgumentException>();
  }
}

/// <summary>Marks a service with an outbox; the recording dispatcher never writes to it.</summary>
internal sealed class UnusedStrategy : Whizbang.Core.Messaging.IWorkCoordinatorStrategy {
  public void QueueOutboxMessage(Whizbang.Core.Messaging.OutboxMessage message) => throw new NotSupportedException();
  public void QueueInboxMessage(Whizbang.Core.Messaging.InboxMessage message) => throw new NotSupportedException();
  public void QueueOutboxCompletion(Guid messageId, Whizbang.Core.Messaging.MessageProcessingStatus completedStatus) => throw new NotSupportedException();
  public void QueueInboxCompletion(Guid messageId, Whizbang.Core.Messaging.MessageProcessingStatus completedStatus) => throw new NotSupportedException();
  public void QueueOutboxFailure(Guid messageId, Whizbang.Core.Messaging.MessageProcessingStatus completedStatus, string errorMessage) => throw new NotSupportedException();
  public void QueueInboxFailure(Guid messageId, Whizbang.Core.Messaging.MessageProcessingStatus completedStatus, string errorMessage) => throw new NotSupportedException();
  public Task FlushAsync(Whizbang.Core.Messaging.WorkBatchOptions flags, CancellationToken ct = default) => throw new NotSupportedException();
  public Task<Whizbang.Core.Messaging.WorkBatch> FlushAndGetBatchAsync(Whizbang.Core.Messaging.WorkBatchOptions flags, CancellationToken ct = default) =>
    throw new NotSupportedException();
}

/// <summary>A storage change event the framework does not define.</summary>
public sealed record ForeignStorageEvent : IStorageChangeEvent {
  [StreamId]
  public Guid StreamId { get; init; }
  public StorageObjectLocation Location { get; init; } = new("p", "a", "c", "x.txt");
  public string Source { get; init; } = "s";
  public DateTimeOffset OccurredAt { get; init; }
  public string ProviderEventId { get; init; } = "x";
  public string? Position { get; init; }
}
