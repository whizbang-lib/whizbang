// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;

namespace Whizbang.Sagas.Tests.Generators;

/// <summary>A run starts, on the run's stream.</summary>
public record ItemStreamRunStartedEvent : IEvent {
  /// <summary>The run.</summary>
  [StreamId]
  public Guid SagaId { get; init; }

  /// <summary>How many items the run has.</summary>
  public int TotalItems { get; init; }
}

/// <summary>An item ends, on a stream of its own (<see cref="SagaItemStreams.Of(Guid, string)"/>), not the run's.</summary>
public record ItemStreamItemEndedEvent : IEvent {
  /// <summary>The item's stream.</summary>
  [StreamId]
  public Guid StreamId { get; init; }

  /// <summary>The run the item belongs to.</summary>
  public Guid SagaId { get; init; }

  /// <summary>The item within the run.</summary>
  public string ItemIdentifier { get; init; } = "";
}

/// <summary>A run's row that names its stream itself, hiding the base model's id.</summary>
public class OwnIdRun : BaseSagaModel {
  /// <summary>The run.</summary>
  [StreamId]
  public new Guid Id { get; set; }
}

/// <summary>A run's row that declares no id: the base model's is its stream id (#2746).</summary>
public class InheritedIdRun : BaseSagaModel;

/// <summary>A run's row whose projection reads the items' events too.</summary>
public class ItemReadingRun : BaseSagaModel;

/// <summary>The run's events alone, onto a model with its own id.</summary>
[PinnedId("6a4d6b8e-6a0f-4c51-8a56-0c5f9f2f2746")]
public class OwnIdRunProjection
    : IPerspectiveFor<OwnIdRun, ItemStreamRunStartedEvent, SagaCanceledEvent, SagaAbandonedEvent, SagaClosedEvent> {
  /// <summary>The run starts.</summary>
  public OwnIdRun Apply(OwnIdRun currentData, ItemStreamRunStartedEvent eventData) {
    currentData.TotalItems = eventData.TotalItems;
    return currentData;
  }

  /// <summary>The run was canceled.</summary>
  public OwnIdRun Apply(OwnIdRun currentData, SagaCanceledEvent eventData) => SagaRunEndings.Apply(currentData, eventData);

  /// <summary>The run was abandoned.</summary>
  public OwnIdRun Apply(OwnIdRun currentData, SagaAbandonedEvent eventData) => SagaRunEndings.Apply(currentData, eventData);

  /// <summary>The run closed.</summary>
  public OwnIdRun Apply(OwnIdRun currentData, SagaClosedEvent eventData) => SagaRunEndings.Apply(currentData, eventData);
}

/// <summary>The run's events alone, onto a model that declares no id.</summary>
[PinnedId("7b5e7c9f-7b10-4d62-9b67-1d60a0302746")]
public class InheritedIdRunProjection
    : IPerspectiveFor<InheritedIdRun, ItemStreamRunStartedEvent, SagaCanceledEvent, SagaAbandonedEvent, SagaClosedEvent> {
  /// <summary>The run starts.</summary>
  public InheritedIdRun Apply(InheritedIdRun currentData, ItemStreamRunStartedEvent eventData) {
    currentData.TotalItems = eventData.TotalItems;
    return currentData;
  }

  /// <summary>The run was canceled.</summary>
  public InheritedIdRun Apply(InheritedIdRun currentData, SagaCanceledEvent eventData) => SagaRunEndings.Apply(currentData, eventData);

  /// <summary>The run was abandoned.</summary>
  public InheritedIdRun Apply(InheritedIdRun currentData, SagaAbandonedEvent eventData) => SagaRunEndings.Apply(currentData, eventData);

  /// <summary>The run closed.</summary>
  public InheritedIdRun Apply(InheritedIdRun currentData, SagaClosedEvent eventData) => SagaRunEndings.Apply(currentData, eventData);
}

/// <summary>The run's events and its items' events, onto a model that declares no id.</summary>
[PinnedId("8c6f8da0-8c21-4e73-8c78-2e71b1412746")]
public class ItemReadingRunProjection
    : IPerspectiveFor<ItemReadingRun, ItemStreamRunStartedEvent, ItemStreamItemEndedEvent, SagaCanceledEvent, SagaAbandonedEvent, SagaClosedEvent> {
  /// <summary>The run starts.</summary>
  public ItemReadingRun Apply(ItemReadingRun currentData, ItemStreamRunStartedEvent eventData) {
    currentData.TotalItems = eventData.TotalItems;
    return currentData;
  }

  /// <summary>An item ends.</summary>
  public ItemReadingRun Apply(ItemReadingRun currentData, ItemStreamItemEndedEvent eventData) {
    currentData.CompletedItems++;
    return currentData;
  }

  /// <summary>The run was canceled.</summary>
  public ItemReadingRun Apply(ItemReadingRun currentData, SagaCanceledEvent eventData) => SagaRunEndings.Apply(currentData, eventData);

  /// <summary>The run was abandoned.</summary>
  public ItemReadingRun Apply(ItemReadingRun currentData, SagaAbandonedEvent eventData) => SagaRunEndings.Apply(currentData, eventData);

  /// <summary>The run closed.</summary>
  public ItemReadingRun Apply(ItemReadingRun currentData, SagaClosedEvent eventData) => SagaRunEndings.Apply(currentData, eventData);
}

/// <summary>Each item's row, keyed by the item's stream.</summary>
[PinnedId("9d709eb1-9d32-4f84-9d89-3f82c2522746")]
public class ItemStreamItemProjection : IPerspectiveFor<SagaItemModel, ItemStreamItemEndedEvent> {
  /// <summary>The item ends.</summary>
  public SagaItemModel Apply(SagaItemModel currentData, ItemStreamItemEndedEvent eventData) {
    currentData.SagaId = eventData.SagaId;
    currentData.ItemIdentifier = eventData.ItemIdentifier;
    currentData.State = SagaItemState.Completed;
    return currentData;
  }
}

/// <summary>The endings every saga projection applies.</summary>
internal static class SagaRunEndings {
  public static TModel Apply<TModel>(TModel run, SagaCanceledEvent canceled) where TModel : BaseSagaModel {
    SagaApplyHelper.TrackCanceled(run, canceled);
    return run;
  }

  public static TModel Apply<TModel>(TModel run, SagaAbandonedEvent abandoned) where TModel : BaseSagaModel {
    SagaApplyHelper.TrackAbandoned(run, abandoned);
    return run;
  }

  public static TModel Apply<TModel>(TModel run, SagaClosedEvent closed) where TModel : BaseSagaModel {
    SagaApplyHelper.TrackClosed(run, closed);
    return run;
  }
}

/// <summary>
/// #2746: the id of a saga run's row is the run's stream, for a saga whose items have a stream each. The runs and items
/// here are folded by the generated runners, each with the events of one stream, as the perspective worker hands them over.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Models/BaseSagaModel.cs</code-under-test>
/// <docs>fundamentals/sagas/whizbang-sagas#per-item-streams-cross-pod-safe-fan-out</docs>
[Category("Unit")]
[Category("Saga")]
[Category("Generator")]
public class SagaModelStreamIdTests {
  private static readonly Guid _run = Guid.Parse("0b1c2d3e-0000-7000-8000-000000002746");
  private static readonly string[] _items = ["one", "two"];

  /// <summary>
  /// A run whose row names its own stream id, with items on streams of their own: the run's row is keyed by the run, and
  /// each item's by its item stream, which is not the run's.
  /// </summary>
  [Test]
  public async Task ItemsWithAStreamEach_TheRunsRowIsKeyedByTheRunAsync() {
    var runs = new Rows<OwnIdRun>();
    var items = new Rows<SagaItemModel>();

    await _foldAsync(nameof(OwnIdRunProjection), runs, _run, _started());
    foreach (var item in _items) {
      await _foldAsync(nameof(ItemStreamItemProjection), items, _itemStream(item), _ended(item));
    }

    await Assert.That(runs.ByStream.Keys).IsEquivalentTo([_run]);
    await Assert.That(runs.ByStream[_run].Id).IsEqualTo(_run);
    await Assert.That(items.ByStream.Keys).IsEquivalentTo(_items.Select(_itemStream));
    foreach (var (stream, item) in items.ByStream) {
      await Assert.That((item.Id, item.SagaId)).IsEqualTo((stream, _run));
      await Assert.That(stream).IsNotEqualTo(_run);
    }
  }

  /// <summary>The same run with no id declared: the base model's id is the run's, set before any Apply runs.</summary>
  [Test]
  public async Task AModelThatDeclaresNoId_IsKeyedByTheBaseModelsIdAsync() {
    var runs = new Rows<InheritedIdRun>();

    await _foldAsync(nameof(InheritedIdRunProjection), runs, _run, _started());

    await Assert.That(runs.ByStream.Keys).IsEquivalentTo([_run]);
    await Assert.That(runs.ByStream[_run].Id).IsEqualTo(_run).Because("nothing in the projection sets it");
    await Assert.That(runs.ByStream[_run].TotalItems).IsEqualTo(2);
  }

  /// <summary>
  /// A run projection that also reads events stored on the items' streams folds each of those streams onto a row of its
  /// own, whatever the model's stream id is: a perspective's row is one stream's. The run's row still has the run's id and
  /// is not touched by them, and every row's id is the stream it is keyed by.
  /// </summary>
  [Test]
  public async Task ARunProjectionThatReadsItemStreams_KeepsTheRunsRowApart_AndEveryIdIsItsRowsStreamAsync() {
    var runs = new Rows<ItemReadingRun>();

    await _foldAsync(nameof(ItemReadingRunProjection), runs, _run, _started());
    foreach (var item in _items) {
      await _foldAsync(nameof(ItemReadingRunProjection), runs, _itemStream(item), _ended(item));
    }

    await Assert.That(runs.ByStream.Keys).IsEquivalentTo([_run, .. _items.Select(_itemStream)]);
    foreach (var (stream, row) in runs.ByStream) {
      await Assert.That(row.Id).IsEqualTo(stream);
    }
    await Assert.That((runs.ByStream[_run].TotalItems, runs.ByStream[_run].CompletedItems)).IsEqualTo((2, 0));
  }

  private static Guid _itemStream(string item) => SagaItemStreams.Of(SagaItemStreams.DefaultNamespace, _run, item);

  private static ItemStreamRunStartedEvent _started() => new() { SagaId = _run, TotalItems = _items.Length };

  private static ItemStreamItemEndedEvent _ended(string item) =>
    new() { StreamId = _itemStream(item), SagaId = _run, ItemIdentifier = item };

  /// <summary>Folds one stream's event with the generated runner of the projection.</summary>
  private static async Task _foldAsync<TModel>(string projection, Rows<TModel> rows, Guid stream, IEvent stored) where TModel : class {
    // Resolved by name: naming a generated type in source does not compile in a workspace that loads without running the
    // generators (the formatting gate).
    var assembly = typeof(SagaModelStreamIdTests).Assembly;
    var runnerType = assembly.GetType($"Whizbang.Sagas.Tests.Generated.{projection}Runner", throwOnError: false);
    await Assert.That(runnerType).IsNotNull().Because($"{projection} has a runner only when its model has a stream id");
    var services = new ServiceCollection();
    services.AddSingleton(assembly.GetType($"Whizbang.Sagas.Tests.Generators.{projection}", throwOnError: true)!);
    await using var provider = services.BuildServiceProvider();
    var constructor = runnerType!.GetConstructors().Single();
    var arguments = new object?[constructor.GetParameters().Length];
    arguments[0] = provider;
    arguments[1] = Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(runnerType));
    arguments[2] = new NoHistory();
    arguments[3] = rows;
    arguments[4] = provider.GetRequiredService<IServiceScopeFactory>();
    var runner = (IPerspectiveRunner)constructor.Invoke(arguments);

    await runner.RunWithEventsAsync(stream, projection, null, [new MessageEnvelope<IEvent> {
      MessageId = MessageId.New(),
      Payload = stored,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    }], CancellationToken.None);
  }

  private sealed class Rows<TModel> : IPerspectiveStore<TModel> where TModel : class {
    public Dictionary<Guid, TModel> ByStream { get; } = [];
    public Task<TModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(ByStream.GetValueOrDefault(streamId));
    public Task UpsertAsync(Guid streamId, TModel model, CancellationToken cancellationToken = default) {
      ByStream[streamId] = model;
      return Task.CompletedTask;
    }
    public Task UpsertWithPhysicalFieldsAsync(Guid streamId, TModel model, IDictionary<string, object?> physicalFieldValues, PerspectiveScope? scope = null, CancellationToken cancellationToken = default) =>
      UpsertAsync(streamId, model, cancellationToken);
    public Task<TModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull => throw new NotSupportedException();
    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, TModel model, CancellationToken cancellationToken = default) where TPartitionKey : notnull => throw new NotSupportedException();
    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull => throw new NotSupportedException();
  }

  /// <summary>An event store in which every stream is new.</summary>
  private sealed class NoHistory : IEventStore {
    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull => throw new NotSupportedException();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, CancellationToken cancellationToken = default) => AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) => AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();
    public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, [EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) => Task.FromResult(new List<MessageEnvelope<TMessage>>());
    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) => Task.FromResult(new List<MessageEnvelope<IEvent>>());
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(0L);
    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => [];
  }
}
