// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// Census CPU finding (rewind cost): a rewind re-reads every collective event of its tenant
/// (<c>CollectiveReplayApplier._interleaveAsync</c>). The positions query already says where each collective stream's
/// collectives were committed, yet every collective stream of the tenant is read back from the event store and only then
/// filtered by <see cref="CollectiveReplayStart.Follows"/>. On the census 3.96M of the 4.38M events the rewinds handled were
/// collectives.
/// </summary>
/// <remarks>
/// A read count, not a timing: the collectives the event store hands the applier for a replay that starts after nine of
/// ten collectives of the tenant. Passes only when the store is read for the one collective after the start, and the
/// merge still folds it (so a fix that reads nothing is caught).
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</code-under-test>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveReplayReadsAfterStartTests {
  private const int COLLECTIVES = 10;

  private sealed record ProbeModel;

  private sealed record ProbeCollectiveEvent : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope("tenant-a");
  }

  private sealed record ProbeEvent : IEvent;

  private sealed class ProbeHandler;

  [Test]
  public async Task AReplayStartingAfterNineOfTenCollectives_ReadsOnlyTheOneAfterItAsync() {
    var (applier, store, streams) = _tenCollectiveStreams();
    var streamEvent = new MessageEnvelope<IEvent>(MessageId.New(), new ProbeEvent(), []) { LocalCommitSequence = 20 };
    var last = streams.Values.Single(s => s[0].LocalCommitSequence == COLLECTIVES)[0];

    var merged = await applier.InterleaveAfterAsync(
      typeof(ProbeModel), [streamEvent], new CollectiveReplayStart("tenant-a", Guid.CreateVersion7(), AfterCommitSequence: COLLECTIVES - 1),
      CancellationToken.None);

    await Assert.That(merged.Select(e => e.MessageId)).IsEquivalentTo([last.MessageId, streamEvent.MessageId],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("precondition: the one collective after the start is folded");
    await Assert.That(store.EventsRead).IsLessThanOrEqualTo(1)
      .Because("the positions already say nine of the ten collectives precede the start; reading them back costs a rewind "
        + $"the whole tenant's collectives ({store.EventsRead} read for 1 folded)");
  }

  [Test]
  public async Task AReplayFromTheStart_ReadsTheTenantsCollectiveStreams_InAtMostThreeStoreReadsAsync() {
    var (applier, store, _) = _tenCollectiveStreams();
    var streamEvent = new MessageEnvelope<IEvent>(MessageId.New(), new ProbeEvent(), []) { LocalCommitSequence = 20 };

    var merged = await applier.InterleaveAfterAsync(typeof(ProbeModel), [streamEvent], new CollectiveReplayStart("tenant-a"), CancellationToken.None);

    await Assert.That(merged.Count).IsEqualTo(COLLECTIVES + 1).Because("precondition: every collective of the tenant is folded");
    await Assert.That(store.StreamReads).IsLessThanOrEqualTo(3)
      .Because($"one read per collective stream is one statement per stream for every rewind ({store.StreamReads} reads for "
        + $"{COLLECTIVES} collective streams; about 720 per rewind on the census)");
  }

  private static (CollectiveReplayApplier Applier, CountingEventStore Store, Dictionary<Guid, List<MessageEnvelope<IEvent>>> Streams)
      _tenCollectiveStreams() {
    var streams = new Dictionary<Guid, List<MessageEnvelope<IEvent>>>();
    for (var at = 1; at <= COLLECTIVES; at++) {
      streams[Guid.CreateVersion7()] = [new MessageEnvelope<IEvent>(MessageId.New(), new ProbeCollectiveEvent(), []) { LocalCommitSequence = at }];
    }
    var records = streams.Select(s => new EventStoreRecord {
      Id = s.Value[0].MessageId.Value,
      StreamId = s.Key,
      AggregateId = s.Key,
      AggregateType = "Collective",
      Version = 1,
      EventType = TypeNameFormatter.Format(typeof(ProbeCollectiveEvent)),
      EventData = null,
      Metadata = null,
      Scope = new Whizbang.Core.Lenses.PerspectiveScope { TenantId = "tenant-a" },
      CommitSequence = s.Value[0].LocalCommitSequence,
    }).ToList();
    var store = new CountingEventStore(streams);
    var entry = new CollectiveApplyEntry(
      ModelType: typeof(ProbeModel), EventType: typeof(ProbeCollectiveEvent), HandlerType: typeof(ProbeHandler),
      MethodName: "Apply", ScopeHandling: default, SpecKind: default, Invoker: (_, _, _) => new object());
    var applier = new CollectiveReplayApplier(
      [entry], new ServiceCollection().AddSingleton(new ProbeHandler()).BuildServiceProvider(), store, new FakeEventStoreQuery(records), []);
    return (applier, store, streams);
  }

  /// <summary>
  /// An event store that hands back the collective streams it holds and counts every event it hands back. It reads in
  /// batches as the Postgres stores do (<see cref="IEventStore.ReadPolymorphicManyAsync"/>), a batch counted as one read.
  /// </summary>
  private sealed class CountingEventStore(IReadOnlyDictionary<Guid, List<MessageEnvelope<IEvent>>> held) : IEventStore {
    private int _read;
    private int _streamReads;

    public int EventsRead => Volatile.Read(ref _read);

    public int StreamReads => Volatile.Read(ref _streamReads);

    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope,
      CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task AppendAsync<TMessage>(Guid streamId, TMessage message,
      CancellationToken cancellationToken = default) where TMessage : notnull => Task.CompletedTask;

    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
      Guid streamId, long fromSequence, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();

    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
      Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();

    public IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
      Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _streamReads);
      return (held.GetValueOrDefault(streamId) ?? []).Select(e => {
        Interlocked.Increment(ref _read);
        return e;
      }).ToAsyncEnumerable();
    }

    /// <summary>The store's batched read (#2246): one read, however many streams it is asked for.</summary>
    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?> ReadPolymorphicManyAsync(
        IReadOnlyList<(Guid StreamId, Guid? FromEventId)> streams, IReadOnlyList<Type> eventTypes,
        CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _streamReads);
      var read = new Dictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>();
      foreach (var (streamId, _) in streams) {
        var events = held.GetValueOrDefault(streamId) ?? [];
        Interlocked.Add(ref _read, events.Count);
        read[streamId] = events;
      }
      return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?>(read);
    }

    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(
      Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<TMessage>>());

    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
      Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<IEvent>>());

    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(0L);

    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(
      IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => [];
  }

  private sealed class FakeEventStoreQuery(IReadOnlyList<EventStoreRecord> records) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => records.AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query;
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query;
  }
}
