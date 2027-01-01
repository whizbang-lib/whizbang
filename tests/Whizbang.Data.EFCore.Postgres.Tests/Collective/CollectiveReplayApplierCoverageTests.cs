// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using Microsoft.Extensions.DependencyInjection;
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
/// Coverage for the <see cref="CollectiveReplayApplier"/> early-return branches and the
/// <c>_resolveExecutor</c> / <c>_toListAsync</c> private helpers that
/// <c>CollectiveReplayRebuildIntegrationTests</c> (the live-DB happy path) and
/// <c>Whizbang.Data.Dapper.Postgres.Tests.CollectiveReplayApplierGuardTests</c> (the
/// <c>ApplyInMemory</c> guards) don't reach. No database anywhere in this file — every case here is
/// either an ambient-mode / empty-registration short circuit, or an in-memory
/// <see cref="IQueryable{T}"/> standing in for the event store query.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveReplayApplierCoverageTests {

  private sealed record ProbeModel {
    public Guid Id { get; init; }
    public int Applied { get; init; }
  }

  private sealed record OtherModel {
  }

  private sealed record ProbeCollectiveEvent : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope("tenant-a");
  }

  private sealed record ProbeEvent : IEvent;

  private sealed class ProbeHandler;

  private sealed class OtherModelInMemoryExecutor : ICollectiveInMemoryExecutor {
    public Type ModelType => typeof(OtherModel);
    public object ApplyToRow(object spec, object currentModel, Guid streamId) => currentModel;
  }

  private sealed class RecordingExecutor : ICollectiveInMemoryExecutor {
    public Type ModelType => typeof(ProbeModel);
    public int Applications { get; private set; }

    public object ApplyToRow(object spec, object currentModel, Guid streamId) {
      Applications++;
      var model = (ProbeModel)currentModel;
      return model with { Applied = model.Applied + 1 };
    }
  }

  /// <summary>Inert event store, unless a case hands it collective streams to read back.</summary>
  private sealed class NoOpEventStore(IReadOnlyDictionary<Guid, List<MessageEnvelope<IEvent>>>? streams = null) : IEventStore {
    /// <summary>When set, each read observes only its enumerator's token and ignores the one passed to the read (#2869).</summary>
    public EnumeratorTokenOnlyRead? EnumeratorTokenOnly { get; init; }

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
      CancellationToken cancellationToken = default) =>
      EnumeratorTokenOnly is { } read
        ? read.Of(streams?.GetValueOrDefault(streamId) ?? [], CancellationToken.None)
        : (streams?.GetValueOrDefault(streamId) ?? []).ToAsyncEnumerable();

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

  /// <summary>Event-store query over whatever in-memory rows the case supplies (empty by default).</summary>
  private sealed class FakeEventStoreQuery(IReadOnlyList<EventStoreRecord>? records = null) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => (records ?? []).AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query;
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query;
  }

  private static List<MessageEnvelope<IEvent>> _oneStreamEvent() =>
    [new MessageEnvelope<IEvent>(MessageId.New(), new ProbeEvent(), [])];

  // ============================================================

  // A rebuild that folds collectives when it shouldn't would double-apply a mutation the live
  // drain already made via the set-based SQL path. Outside Rebuild/Replay mode the stream events
  // must come back completely untouched — not merely equal, but the same list — proving no folding
  // work (entry lookup, event-store query) ran at all.
  [Test]
  public async Task InterleaveForReplayAsync_NotInRebuildOrReplayMode_ReturnsStreamEventsUntouchedAsync() {
    var applier = new CollectiveReplayApplier(
      [], new ServiceCollection().BuildServiceProvider(),
      new NoOpEventStore(), new FakeEventStoreQuery(), []);
    var streamEvents = _oneStreamEvent();

    var result = await applier.InterleaveForReplayAsync(typeof(ProbeModel), streamEvents, CancellationToken.None);

    await Assert.That(result).IsSameReferenceAs(streamEvents)
      .Because("ProcessingModeAccessor.Current defaults to null (live processing) in this test, so "
             + "the ambient-mode guard must return the original list untouched before ever looking "
             + "at the entry table");
  }

  // A model with no [CollectiveApplyFor] entries has no collective events to fold in the first
  // place — the entry-lookup short circuit has to recognize that and hand the stream back as-is
  // rather than running an event-store query that could only ever come back empty.
  [Test]
  public async Task InterleaveForReplayAsync_NoEntriesRegisteredForTheModel_ReturnsStreamEventsUntouchedAsync() {
    var applier = new CollectiveReplayApplier(
      [], new ServiceCollection().BuildServiceProvider(),
      new NoOpEventStore(), new FakeEventStoreQuery(), []);
    var streamEvents = _oneStreamEvent();

    ProcessingModeAccessor.Current = ProcessingMode.Rebuild;
    try {
      var result = await applier.InterleaveForReplayAsync(typeof(ProbeModel), streamEvents, CancellationToken.None);

      await Assert.That(result).IsSameReferenceAs(streamEvents)
        .Because("no registered entry targets this model, so there is no collective event type to "
               + "look for and the stream must come back exactly as it went in");
    } finally {
      ProcessingModeAccessor.Current = null;
    }
  }

  // The model has a registered collective apply, but this tenant's event store holds none of that
  // event type — the query legitimately comes back empty. That must still hand the stream back
  // untouched rather than merging in an empty list's worth of nothing incorrectly, and it exercises
  // the in-memory (non-IAsyncEnumerable) materialization path every Dapper-style query provider uses.
  [Test]
  public async Task InterleaveForReplayAsync_NoMatchingCollectiveStreamsForTheTenant_ReturnsStreamEventsUntouchedAsync() {
    var entry = new CollectiveApplyEntry(
      ModelType: typeof(ProbeModel),
      EventType: typeof(ProbeCollectiveEvent),
      HandlerType: typeof(ProbeHandler),
      MethodName: "Apply",
      ScopeHandling: default,
      SpecKind: default,
      Invoker: (_, _, _) => new object());
    var applier = new CollectiveReplayApplier(
      [entry], new ServiceCollection().BuildServiceProvider(),
      new NoOpEventStore(), new FakeEventStoreQuery(records: []), executors: []);
    var streamEvents = _oneStreamEvent();

    ProcessingModeAccessor.Current = ProcessingMode.Rebuild;
    try {
      var result = await applier.InterleaveForReplayAsync(typeof(ProbeModel), streamEvents, CancellationToken.None);

      await Assert.That(result).IsSameReferenceAs(streamEvents)
        .Because("an entry is registered for this model, but the event store has zero matching "
               + "collective streams, so folding must still be a no-op rather than fabricating a merge");
    } finally {
      ProcessingModeAccessor.Current = null;
    }
  }

  // _resolveExecutor walks every registered executor looking for the ModelType match. A model
  // registered after some other model's executor still has to resolve correctly — if the search
  // stopped at (or was thrown off by) the first mismatch, a rebuild would apply the wrong model's
  // executor, or fail, for every model that doesn't happen to be first in the registration list.
  [Test]
  public async Task ApplyInMemory_SkipsNonMatchingExecutorsBeforeFindingTheRightOneAsync() {
    var recordingExecutor = new RecordingExecutor();
    var entry = new CollectiveApplyEntry(
      ModelType: typeof(ProbeModel),
      EventType: typeof(ProbeCollectiveEvent),
      HandlerType: typeof(ProbeHandler),
      MethodName: "Apply",
      ScopeHandling: default,
      SpecKind: default,
      Invoker: (_, _, _) => new object());
    var services = new ServiceCollection().AddSingleton<ProbeHandler>().BuildServiceProvider();
    var applier = new CollectiveReplayApplier(
      [entry], services, new NoOpEventStore(), new FakeEventStoreQuery(),
      [new OtherModelInMemoryExecutor(), recordingExecutor]);
    var current = new ProbeModel { Id = Guid.CreateVersion7() };

    var result = (ProbeModel)applier.ApplyInMemory(
      typeof(ProbeModel), current, current.Id, new ProbeCollectiveEvent());

    await Assert.That(recordingExecutor.Applications).IsEqualTo(1)
      .Because("the second executor's ModelType matches, and the mismatched first one must not "
             + "block or short-circuit the search");
    await Assert.That(result.Applied).IsEqualTo(1);
  }
  // #1956: a rewind folds the row's collectives committed after where it starts. It runs in the live processing mode, so
  // the merge must not wait for a rebuild, and the collectives committed before the start are already in its snapshot.
  [Test]
  public async Task InterleaveAfterAsync_OutsideARebuild_MergesTheCollectivesAfterTheStart_OnlyAsync() {
    var (applier, before, after) = _twoCollectives();
    var streamEvent = new MessageEnvelope<IEvent>(MessageId.New(), new ProbeEvent(), []) { LocalCommitSequence = 10 };

    var merged = await applier.InterleaveAfterAsync(
      typeof(ProbeModel), [streamEvent], new CollectiveReplayStart("tenant-a", Guid.CreateVersion7(), AfterCommitSequence: 7),
      CancellationToken.None);

    await Assert.That(merged.Select(e => e.MessageId)).IsEquivalentTo([streamEvent.MessageId, after.MessageId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the collective committed at 5 is before the start at 7, and the one at 15 goes after the stream event at 10");
    await Assert.That(merged.Select(e => e.MessageId)).DoesNotContain(before.MessageId);
  }

  [Test]
  public async Task InterleaveAfterAsync_WithNoStreamEvents_ReturnsTheCollectivesAloneAsync() {
    var (applier, before, after) = _twoCollectives();

    var merged = await applier.InterleaveAfterAsync(typeof(ProbeModel), [], new CollectiveReplayStart("tenant-a"), CancellationToken.None);

    await Assert.That(merged.Select(e => e.MessageId)).IsEquivalentTo([before.MessageId, after.MessageId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a replay whose only news since its snapshot is a collective still folds it");
  }

  [Test]
  public async Task InterleaveAfterAsync_RefusesNullArgumentsAsync() {
    var (applier, _, _) = _twoCollectives();
    var start = new CollectiveReplayStart("tenant-a");

    await Assert.That(async () => await applier.InterleaveAfterAsync(null!, [], start, CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(async () => await applier.InterleaveAfterAsync(typeof(ProbeModel), null!, start, CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(async () => await applier.InterleaveAfterAsync(typeof(ProbeModel), [], null!, CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
  }

  // #2869: a merge canceled while it reads the collective streams stops reading, even from a store whose read observes
  // only the token its enumerator is given.
  [Test]
  public async Task InterleaveAfterAsync_CancelledWhileItReadsTheCollectiveStreams_StopsReadingAsync() {
    using var cancellation = new CancellationTokenSource();
    var read = new EnumeratorTokenOnlyRead(cancellation);
    var (applier, _, _) = _twoCollectives(enumeratorTokenOnly: read);

    await Assert.That(async () => await applier.InterleaveAfterAsync(
        typeof(ProbeModel), [], new CollectiveReplayStart("tenant-a"), cancellation.Token))
      .Throws<OperationCanceledException>();

    await Assert.That(read.ReadAfterCancellation).IsEqualTo(0)
      .Because("each stream is read with the merge's token, so no collective is read after it is canceled");
  }

  // #1970: a replay that folds no collective has nothing to ask the live sink's progress about.
  [Test]
  public async Task InterleaveAfterAsync_WhenTheStartFollowsNoCollective_ReadsNoReachAsync() {
    var reads = 0;
    var (applier, _, _) = _twoCollectives(reach: (_, _) => {
      reads++;
      return Task.FromResult<IReadOnlyDictionary<Guid, CollectiveApplyReach>>(new Dictionary<Guid, CollectiveApplyReach>());
    });

    var merged = await applier.InterleaveAfterAsync(
      typeof(ProbeModel), _oneStreamEvent(), new CollectiveReplayStart("tenant-a") { CollectivesThroughSequence = 20 },
      CancellationToken.None);

    await Assert.That(merged).Count().IsEqualTo(1);
    await Assert.That(reads).IsEqualTo(0).Because("no collective follows the start, so no progress is read");
  }

  // #1970, #1981: the reach read with the collectives a replay merges in decides, per handler, which rows each folds into.
  [Test]
  public async Task ApplyInMemory_FoldsACollective_OnlyIntoTheRowsItsApplyReached_AndSaysItIsInFlightAsync() {
    var through = Guid.Parse("20000000-0000-0000-0000-000000000000");
    IReadOnlyList<Guid>? asked = null;
    MessageEnvelope<IEvent>? queued = null;
    var executor = new RecordingExecutor();
    var (applier, before, after) = _twoCollectives(
      reach: (ids, _) => {
        asked = ids;
        return Task.FromResult<IReadOnlyDictionary<Guid, CollectiveApplyReach>>(CollectiveApplyReach.From([
          (queued!.MessageId.Value, _entry.EntryKey, (Guid?)through, false, false, false),
          (queued.MessageId.Value, null, null, false, false, true),
        ]));
      },
      executor: executor);
    queued = after;

    var merged = await applier.InterleaveAfterAsync(typeof(ProbeModel), [], new CollectiveReplayStart("tenant-a"), CancellationToken.None);
    var reached = (ProbeModel)applier.ApplyInMemory(
      typeof(ProbeModel), new ProbeModel(), Guid.Parse("10000000-0000-0000-0000-000000000000"), after.Payload);
    var beyond = (ProbeModel)applier.ApplyInMemory(
      typeof(ProbeModel), new ProbeModel(), Guid.Parse("30000000-0000-0000-0000-000000000000"), after.Payload);
    var untracked = (ProbeModel)applier.ApplyInMemory(
      typeof(ProbeModel), new ProbeModel(), Guid.Parse("30000000-0000-0000-0000-000000000000"), before.Payload);

    await Assert.That(merged).Count().IsEqualTo(2);
    await Assert.That(asked).IsEquivalentTo([before.MessageId.Value, after.MessageId.Value]);
    await Assert.That((reached.Applied, beyond.Applied, untracked.Applied)).IsEqualTo((1, 0, 1))
      .Because("the queued apply reached the rows up to through_id only; a collective with no record folds in full");
    await Assert.That(applier.IsInFlight(after.Payload)).IsTrue();
    await Assert.That(applier.IsInFlight(before.Payload)).IsFalse();
    await Assert.That(() => applier.IsInFlight(null!)).Throws<ArgumentNullException>();
  }

  private static readonly CollectiveApplyEntry _entry = new(
    ModelType: typeof(ProbeModel),
    EventType: typeof(ProbeCollectiveEvent),
    HandlerType: typeof(ProbeHandler),
    MethodName: "Apply",
    ScopeHandling: default,
    SpecKind: default,
    Invoker: (_, _, _) => new object());

  // One registered collective for ProbeModel in tenant-a, twice: committed at 5 and at 15, each its own stream.
  private static (CollectiveReplayApplier Applier, MessageEnvelope<IEvent> Before, MessageEnvelope<IEvent> After) _twoCollectives(
      Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, CollectiveApplyReach>>>? reach = null,
      RecordingExecutor? executor = null,
      EnumeratorTokenOnlyRead? enumeratorTokenOnly = null) {
    var before = new MessageEnvelope<IEvent>(MessageId.New(), new ProbeCollectiveEvent(), []) { LocalCommitSequence = 5 };
    var after = new MessageEnvelope<IEvent>(MessageId.New(), new ProbeCollectiveEvent(), []) { LocalCommitSequence = 15 };
    var streams = new Dictionary<Guid, List<MessageEnvelope<IEvent>>> {
      [Guid.CreateVersion7()] = [before],
      [Guid.CreateVersion7()] = [after],
    };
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
    var services = new ServiceCollection().AddSingleton(new ProbeHandler()).BuildServiceProvider();
    var applier = new CollectiveReplayApplier(
      [_entry], services, new NoOpEventStore(streams) { EnumeratorTokenOnly = enumeratorTokenOnly }, new FakeEventStoreQuery(records),
      executor is null ? [] : new ICollectiveInMemoryExecutor[] { executor }, archivedStreams: null, reach);
    return (applier, before, after);
  }

  // #2449: since #2257 a late-arriving event replays at its origin position, so the stream's replay order no longer
  // rises with its commit sequence. A collective goes after every stream event it was committed after, wherever the
  // replay put that event; the late event's high commit sequence must not pull a collective ahead of the older
  // events that replay after it, which would let them overwrite it.
  [Test]
  public async Task InterleaveAfterAsync_WithALateEventReplayedAtItsOrigin_KeepsEachCollectiveAfterEveryEventItFollowedAsync() {
    var (applier, collectives) = _collectivesAt((_id(0x05), 5), (_id(0x15), 15), (_id(0x30), 30));
    var late = _streamEvent(_id(0x40), 40);
    var first = _streamEvent(_id(0x10), 10);
    var second = _streamEvent(_id(0x20), 20);

    var merged = await applier.InterleaveAfterAsync(
      typeof(ProbeModel), [late, first, second], new CollectiveReplayStart("tenant-a"), CancellationToken.None);

    await Assert.That(merged.Select(e => e.MessageId)).IsEquivalentTo(
      [collectives[0].MessageId, late.MessageId, first.MessageId, collectives[1].MessageId, second.MessageId, collectives[2].MessageId],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the collective at 5 precedes every event, the one at 15 follows the event at 10 only, and the one at 30 "
             + "follows the events at 10 and 20, which replay after the late event at 40");
  }

  // #2449, the same rule where a stream event or a collective has no commit sequence and the two compare by id: a late
  // event without a sequence must not pull a collective ahead of an event it was minted after.
  [Test]
  public async Task InterleaveAfterAsync_WithAnUnsequencedLateEvent_KeepsEachCollectiveAfterEveryEventItFollowedAsync() {
    var (applier, collectives) = _collectivesAt((_id(0x05), null), (_id(0x10), 5), (_id(0x25), null));
    var late = _streamEvent(_id(0x30), null);
    var sequenced = _streamEvent(_id(0x20), 10);

    var merged = await applier.InterleaveAfterAsync(
      typeof(ProbeModel), [late, sequenced], new CollectiveReplayStart("tenant-a"), CancellationToken.None);

    await Assert.That(merged.Select(e => e.MessageId)).IsEquivalentTo(
      [collectives[1].MessageId, late.MessageId, sequenced.MessageId, collectives[0].MessageId, collectives[2].MessageId],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("#3192: the collective at 5 precedes both events (the late one is unstamped, so after every stamped one), "
             + "and the unstamped collectives follow every event whatever their ids, the stamper numbering them last");
  }

  // #3192: a stamped collective compared with an unstamped event precedes it, whatever their ids: the stamper numbers the
  // unstamped one after every stamped one. Placed by id (#2449) it went after both events here.
  [Test]
  public async Task InterleaveAfterAsync_AStampedCollectiveBelowTheStampedEvent_PrecedesItAndTheUnstampedOneAfterIt_WhateverTheIdsAsync() {
    var (applier, collectives) = _collectivesAt((_id(0x35), 1));
    var sequenced = _streamEvent(_id(0x20), 10);
    var unsequenced = _streamEvent(_id(0x30), null);

    var merged = await applier.InterleaveAfterAsync(
      typeof(ProbeModel), [sequenced, unsequenced], new CollectiveReplayStart("tenant-a"), CancellationToken.None);

    await Assert.That(merged.Select(e => e.MessageId)).IsEquivalentTo(
      [collectives[0].MessageId, sequenced.MessageId, unsequenced.MessageId],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the collective at 1 was committed before the event at 10 and before the unstamped one, though its id sorts after both");
  }

  /// <summary>A fixed UUIDv7-shaped id whose order among the others is its last byte.</summary>
  private static Guid _id(byte order) => new($"01937000-0000-7000-8000-0000000000{order:x2}");

  private static MessageEnvelope<IEvent> _streamEvent(Guid id, long? sequence) =>
    new(MessageId.From(id), new ProbeEvent(), []) { LocalCommitSequence = sequence };

  // One registered collective for ProbeModel in tenant-a per (id, commit sequence), each its own stream.
  private static (CollectiveReplayApplier Applier, List<MessageEnvelope<IEvent>> Collectives) _collectivesAt(
      params (Guid Id, long? Sequence)[] at) {
    var collectives = at
      .Select(c => new MessageEnvelope<IEvent>(MessageId.From(c.Id), new ProbeCollectiveEvent(), []) { LocalCommitSequence = c.Sequence })
      .ToList();
    var streams = collectives.ToDictionary(_ => Guid.CreateVersion7(), c => new List<MessageEnvelope<IEvent>> { c });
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
    var services = new ServiceCollection().AddSingleton(new ProbeHandler()).BuildServiceProvider();
    var applier = new CollectiveReplayApplier(
      [_entry], services, new NoOpEventStore(streams), new FakeEventStoreQuery(records), [], archivedStreams: null);
    return (applier, collectives);
  }

  // A blue-green rebuild reads these names to notice a collective that committed while it ran, so the lookup
  // must name exactly this model's collective event types: once each, with or without the global:: prefix the
  // perspective registry may record, and none of another model's.
  [Test]
  public async Task CollectiveEventTypeNamesFor_NamesTheModelsCollectivesOnlyAsync() {
    static CollectiveApplyEntry entry(Type model, Type evt) => new(
      ModelType: model, EventType: evt, HandlerType: typeof(ProbeHandler), MethodName: "Apply",
      ScopeHandling: default, SpecKind: default, Invoker: (_, _, _) => new object());
    var applier = new CollectiveReplayApplier(
      [entry(typeof(ProbeModel), typeof(ProbeCollectiveEvent)),
       entry(typeof(ProbeModel), typeof(ProbeCollectiveEvent)),
       entry(typeof(OtherModel), typeof(ProbeEvent))],
      new ServiceCollection().BuildServiceProvider(), new NoOpEventStore(), new FakeEventStoreQuery(), []);
    var modelName = typeof(ProbeModel).FullName!.Replace('+', '.');
    var expected = new[] { TypeNameFormatter.Format(typeof(ProbeCollectiveEvent)) };

    await Assert.That(applier.CollectiveEventTypeNamesFor(modelName)).IsEquivalentTo(expected);
    await Assert.That(applier.CollectiveEventTypeNamesFor("global::" + modelName)).IsEquivalentTo(expected);
    await Assert.That(applier.CollectiveEventTypeNamesFor("Unknown.Model")).IsEmpty();
    await Assert.That(() => applier.CollectiveEventTypeNamesFor(null!)).Throws<ArgumentNullException>();
  }

  // An applier written against the interface before the lookup existed names no collectives, so a blue-green
  // rebuild over it simply has nothing to watch for.
  [Test]
  public async Task CollectiveEventTypeNamesFor_DefaultsToNoneAsync() {
    ICollectiveReplayApplier minimal = new MinimalApplier();

    await Assert.That(minimal.CollectiveEventTypeNamesFor("Any.Model")).IsEmpty();
  }

  private sealed class MinimalApplier : ICollectiveReplayApplier {
    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) => currentModel;
  }
}
