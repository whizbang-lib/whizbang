// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// A replay folds a key's collectives in the order the live sink applied them, commit order, even where their ids run
/// the other way (#963). Everything else keeps its place: a replay still interleaves by message id, and the collectives
/// sharing a key only change places among themselves, in the slots their ids gave them.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveReplayOrderingTests {
  private static readonly TenantCollectiveScope _scope = new("tenant-a");
  private static readonly Guid _keyStream = CollectiveOrdering.StreamIdFor(_scope, "family-7");

  // Minted in this order; committed in the opposite order for the two collectives.
  private static readonly Guid _perStreamId = Guid.Parse("00000000-0000-7000-8000-000000000001");
  private static readonly Guid _laterCommitId = Guid.Parse("00000000-0000-7000-8000-000000000002");
  private static readonly Guid _earlierCommitId = Guid.Parse("00000000-0000-7000-8000-000000000003");
  private static readonly Guid _unkeyedId = Guid.Parse("00000000-0000-7000-8000-000000000004");

  [Test]
  public async Task Interleave_AKeysCollectives_FoldInCommitOrder_WhenIdsRunBackwardAsync() {
    var (applier, _) = _applier(
      records: [
        _record(_keyStream, _earlierCommitId, typeof(FlipCollectiveEvent), commitSequence: 10),
        _record(_keyStream, _laterCommitId, typeof(FlipCollectiveEvent), commitSequence: 11),
      ],
      streams: new() { [_keyStream] = [_envelope(_laterCommitId, "b"), _envelope(_earlierCommitId, "a")] });
    var streamEvents = _perStream();

    var merged = await _interleaveAsync(applier, streamEvents);

    await Assert.That(merged.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [_perStreamId, _earlierCommitId, _laterCommitId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("The per-stream event keeps its place; the two collectives sharing a key swap into commit order.");
  }

  [Test]
  public async Task Fold_TwoCollectivesSharingAKey_EndsAtTheLaterCommitsResultAsync() {
    var (applier, _) = _applier(
      records: [
        _record(_keyStream, _earlierCommitId, typeof(FlipCollectiveEvent), commitSequence: 10),
        _record(_keyStream, _laterCommitId, typeof(FlipCollectiveEvent), commitSequence: 11),
      ],
      streams: new() { [_keyStream] = [_envelope(_laterCommitId, "b"), _envelope(_earlierCommitId, "a")] });
    var streamEvents = _perStream();

    var merged = await _interleaveAsync(applier, streamEvents);
    object model = new FlipModel();
    foreach (var envelope in merged.Where(e => e.Payload is ICollectiveEvent)) {
      model = applier.ApplyInMemory(typeof(FlipModel), model, Guid.CreateVersion7(), envelope.Payload);
    }

    await Assert.That(((FlipModel)model).Chosen).IsEqualTo("b")
      .Because("The live sink applied the key's collectives in commit order and ended at the later commit; the "
        + "rebuild has to end there too.");
  }

  [Test]
  public async Task Interleave_AnUnstampedCollective_FoldsAfterTheStampedOnesAsync() {
    var (applier, _) = _applier(
      records: [
        _record(_keyStream, _laterCommitId, typeof(FlipCollectiveEvent), commitSequence: null),
        _record(_keyStream, _earlierCommitId, typeof(FlipCollectiveEvent), commitSequence: 10),
      ],
      streams: new() { [_keyStream] = [_envelope(_laterCommitId, "b"), _envelope(_earlierCommitId, "a")] });

    var merged = await _interleaveAsync(applier, _perStream());

    await Assert.That(merged.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [_perStreamId, _earlierCommitId, _laterCommitId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("The sink queue orders an unstamped row last; the replay must do the same.");
  }

  [Test]
  public async Task Interleave_TwoUnstampedCollectives_FoldInStreamOrder_NotByIdAsync() {
    // #2551: with no commit sequence to go by, the sink queue breaks the
    // tie by the stream's version, and so does the replay. The ids run the other way (the earlier event has the higher id).
    var earlier = _envelope(_earlierCommitId, "a");
    earlier.LocalStreamVersion = 1;
    var later = _envelope(_laterCommitId, "b");
    later.LocalStreamVersion = 2;
    var (applier, _) = _applier(
      records: [
        _record(_keyStream, _earlierCommitId, typeof(FlipCollectiveEvent), commitSequence: null),
        _record(_keyStream, _laterCommitId, typeof(FlipCollectiveEvent), commitSequence: null),
      ],
      streams: new() { [_keyStream] = [later, earlier] });

    var merged = await _interleaveAsync(applier, _perStream());

    await Assert.That(merged.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [_perStreamId, _earlierCommitId, _laterCommitId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("With no commit sequence to go by, the sink queue breaks the tie on the stream's version, and so does the "
        + "replay, never on the id.");
  }

  // #3192: collectives of different streams share no stream position, and fold in commit order, never by id.
  [Test]
  public async Task Interleave_CollectivesOfDifferentStreams_FoldInCommitOrder_NotByIdAsync() {
    var otherStream = Guid.CreateVersion7();
    var (applier, _) = _applier(
      records: [
        _record(_keyStream, _laterCommitId, typeof(FlipCollectiveEvent), commitSequence: 11),
        _record(otherStream, _unkeyedId, typeof(FlipCollectiveEvent), commitSequence: 5),
      ],
      streams: new() {
        [_keyStream] = [_envelope(_laterCommitId, "b")],
        [otherStream] = [_envelope(_unkeyedId, "u")],
      });

    var merged = await _interleaveAsync(applier, _perStream());

    await Assert.That(merged.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [_perStreamId, _unkeyedId, _laterCommitId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("The other stream's collective was committed first (5 before 11), though its id sorts after the key's.");
  }

  [Test]
  public async Task Interleave_KeepsTheStreamsOwnEventsInTheOrderGiven_WhenTheirIdsRunBackwardAsync() {
    // The runner hands the interleave a stream already in replay order (commit order). A stream's first event can
    // carry its highest id; re-sorting the whole list by id folded it last and checkpointed on it (#1346).
    var firstCommitted = _stamped(Guid.Parse("00000000-0000-7000-8000-000000000009"), 1);
    var secondCommitted = _stamped(Guid.Parse("00000000-0000-7000-8000-000000000005"), 2);
    var collectiveStream = Guid.CreateVersion7();
    var (applier, _) = _applier(
      records: [_record(collectiveStream, _unkeyedId, typeof(FlipCollectiveEvent), commitSequence: 3)],
      streams: new() { [collectiveStream] = [_envelope(_unkeyedId, "u", localCommitSequence: 3)] });

    var merged = await _interleaveAsync(applier, [firstCommitted, secondCommitted]);

    await Assert.That(merged.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [firstCommitted.MessageId.Value, secondCommitted.MessageId.Value, _unkeyedId],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("The stream's own events keep the order the runner gave them, and the collective, committed last, "
        + "folds last whatever its id says.");
  }

  [Test]
  public async Task Interleave_PlacesACollectiveByCommitSequence_WhenBothSidesCarryOneAsync() {
    var firstCommitted = _stamped(Guid.Parse("00000000-0000-7000-8000-000000000009"), 1);
    var lastCommitted = _stamped(Guid.Parse("00000000-0000-7000-8000-000000000005"), 3);
    var collectiveStream = Guid.CreateVersion7();
    var (applier, _) = _applier(
      records: [_record(collectiveStream, _unkeyedId, typeof(FlipCollectiveEvent), commitSequence: 2)],
      streams: new() { [collectiveStream] = [_envelope(_unkeyedId, "u", localCommitSequence: 2)] });

    var merged = await _interleaveAsync(applier, [firstCommitted, lastCommitted]);

    await Assert.That(merged.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [firstCommitted.MessageId.Value, _unkeyedId, lastCommitted.MessageId.Value],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("Committed between the two, the collective folds between them, though its id is the lowest of the three.");
  }

  [Test]
  public async Task Interleave_AKeysCollectives_InAStreamArchivedWhole_FoldInTheCommitOrderTheirEventsCarryAsync() {
    // #1932: a stream archived whole has no hot row, so no position names its collectives' commit order. The events read
    // back through the archive carry it, and the key's collectives still fold in the order the live sink applied them.
    var asked = new List<(IReadOnlyList<string> StreamTypes, string? Tenant)>();
    var store = new StreamStore(new() {
      [_keyStream] = [_envelope(_laterCommitId, "b", localCommitSequence: 11), _envelope(_earlierCommitId, "a", localCommitSequence: 10)],
    });
    var applier = new CollectiveReplayApplier(
      [_entry()], new ServiceCollection().AddSingleton<FlipHandler>().BuildServiceProvider(), store, new RecordQuery([]),
      [new FlipExecutor()],
      archivedStreams: (streamTypes, tenant, _) => {
        asked.Add((streamTypes, tenant));
        return Task.FromResult<IReadOnlyList<Guid>>([_keyStream]);
      });

    var merged = await _interleaveAsync(applier, _perStream(), choice: RebuildArchivedData.IncludeAll);

    await Assert.That(asked).Count().IsEqualTo(1);
    await Assert.That(asked[0].Tenant).IsEqualTo(_scope.TenantId).Because("the replayed stream's tenant scopes the lookup");
    await Assert.That(asked[0].StreamTypes).IsEquivalentTo([typeof(FlipCollectiveEvent).FullName!])
      .Because("a stream's type in the ledger is its first event's type name, without the assembly");
    await Assert.That(merged.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [_perStreamId, _earlierCommitId, _laterCommitId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the archived events' own commit sequences put the key's collectives in commit order");
  }

  // #3028 D12: a collective stream archived whole is small, and a rebuild that left it out dropped its collectives and
  // reported success (#3031), so every rebuild lists it, whatever it chose for the rows' own archived data.
  [Test]
  [Arguments(RebuildArchivedData.Skip)]
  [Arguments(RebuildArchivedData.IncludeWhileLive)]
  [Arguments(RebuildArchivedData.IncludeAll)]
  public async Task Interleave_InARebuild_ListsTheCollectiveStreamsArchivedWhole_WhateverItChoseForArchivedDataAsync(
      RebuildArchivedData choice) {
    var (applier, asked) = _applierListing(_keyStream);

    var merged = await _interleaveAsync(applier, _perStream(), ProcessingMode.Rebuild, choice);

    await Assert.That(asked).Count().IsEqualTo(1);
    await Assert.That(merged.Any(e => e.Payload is ICollectiveEvent)).IsTrue()
      .Because("the archived collective folds whatever the rebuild chose for archived data");
  }

  [Test]
  public async Task Interleave_InAReplay_ListsTheCollectiveStreamsArchivedWhole_WhateverARebuildWouldChooseAsync() {
    var (applier, asked) = _applierListing(_keyStream);

    var merged = await _interleaveAsync(applier, _perStream(), ProcessingMode.Replay, RebuildArchivedData.Skip);

    await Assert.That(asked).Count().IsEqualTo(1).Because("rewinds are unchanged: a replay reads through the archive");
    await Assert.That(merged.Any(e => e.Payload is ICollectiveEvent)).IsTrue();
  }

  private static (CollectiveReplayApplier Applier, List<string?> Asked) _applierListing(Guid archivedStream) {
    var asked = new List<string?>();
    var store = new StreamStore(new() { [archivedStream] = [_envelope(_laterCommitId, "b", localCommitSequence: 11)] });
    var applier = new CollectiveReplayApplier(
      [_entry()], new ServiceCollection().AddSingleton<FlipHandler>().BuildServiceProvider(), store, new RecordQuery([]),
      [new FlipExecutor()],
      archivedStreams: (_, tenant, _) => {
        asked.Add(tenant);
        return Task.FromResult<IReadOnlyList<Guid>>([archivedStream]);
      });
    return (applier, asked);
  }

  // ── Fixtures ────────────────────────────────────────────────────────────────────────────────

  // A stream event of the tenant, stamped with the commit sequence the event store read carries.
  private static MessageEnvelope<IEvent> _stamped(Guid eventId, long localCommitSequence) {
    var envelope = _perStream()[0];
    return new MessageEnvelope<IEvent>(new MessageId(eventId), envelope.Payload, [.. envelope.Hops]) {
      LocalCommitSequence = localCommitSequence,
    };
  }

  private static async Task<IReadOnlyList<MessageEnvelope<IEvent>>> _interleaveAsync(
      CollectiveReplayApplier applier, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents,
      ProcessingMode mode = ProcessingMode.Rebuild, RebuildArchivedData choice = RebuildArchivedData.Skip) {
    ProcessingModeAccessor.Current = mode;
    RebuildArchivedDataAccessor.Current = choice;
    try {
      return await applier.InterleaveForReplayAsync(typeof(FlipModel), streamEvents, CancellationToken.None);
    } finally {
      ProcessingModeAccessor.Current = null;
      RebuildArchivedDataAccessor.Current = RebuildArchivedData.Skip;
    }
  }

  private static (CollectiveReplayApplier Applier, StreamStore Store) _applier(
      List<EventStoreRecord> records, Dictionary<Guid, List<MessageEnvelope<IEvent>>> streams) {
    var store = new StreamStore(streams);
    var services = new ServiceCollection().AddSingleton<FlipHandler>().BuildServiceProvider();
    var applier = new CollectiveReplayApplier([_entry()], services, store, new RecordQuery(records), [new FlipExecutor()]);
    return (applier, store);
  }

  private static CollectiveApplyEntry _entry() => new(
    ModelType: typeof(FlipModel),
    EventType: typeof(FlipCollectiveEvent),
    HandlerType: typeof(FlipHandler),
    MethodName: "Apply",
    ScopeHandling: default,
    SpecKind: default,
    Invoker: (_, evt, _) => ((FlipCollectiveEvent)evt).Chosen);

  private static EventStoreRecord _record(Guid streamId, Guid eventId, Type eventType, long? commitSequence) => new() {
    Id = eventId,
    StreamId = streamId,
    AggregateId = streamId,
    AggregateType = "collective",
    Version = 1,
    EventType = TypeNameFormatter.Format(eventType),
    EventData = null,
    Metadata = null,
    Scope = new PerspectiveScope { TenantId = _scope.TenantId },
    CommitSequence = commitSequence,
  };

  private static MessageEnvelope<IEvent> _envelope(Guid eventId, string chosen, long? localCommitSequence = null) => new(
    new MessageId(eventId), new FlipCollectiveEvent { Scope = _scope, Chosen = chosen }, []) {
    LocalCommitSequence = localCommitSequence,
  };

  // The row's own event, carrying the tenant the replay scopes its collective lookup to, committed before every
  // collective here (#3192: a replay places a collective among the row's events by commit sequence alone, and an event
  // read without one is unstamped, after every stamped collective).
  private static List<MessageEnvelope<IEvent>> _perStream() => [
    new(new MessageId(_perStreamId), new ProbeEvent(), [
      new MessageHop {
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Type = HopType.Current,
        Timestamp = DateTimeOffset.UtcNow,
        Scope = Whizbang.Core.Security.ScopeDelta.FromSecurityContext(new Whizbang.Core.Observability.SecurityContext { TenantId = _scope.TenantId }),
      },
    ]) { LocalCommitSequence = 1 },
  ];

  private sealed record FlipModel {
    public string Chosen { get; init; } = "";
  }

  private sealed record FlipCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
    public string Chosen { get; init; } = "";
  }

  private sealed record ProbeEvent : IEvent;

  private sealed class FlipHandler;

  // The "spec" the invoker hands back is the choice itself; applying it sets the model to it.
  private sealed class FlipExecutor : ICollectiveInMemoryExecutor {
    public Type ModelType => typeof(FlipModel);
    public object ApplyToRow(object spec, object currentModel, Guid streamId) =>
      (FlipModel)currentModel with { Chosen = (string)spec };
  }

  private sealed class RecordQuery(IReadOnlyList<EventStoreRecord> records) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => records.AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query.Where(r => r.StreamId == streamId);
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query.Where(r => r.EventType == eventType);
  }

  /// <summary>Reads each stream in the order given, as a store that reads by event id would.</summary>
  private sealed class StreamStore(Dictionary<Guid, List<MessageEnvelope<IEvent>>> streams) : IEventStore {
    public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      foreach (var envelope in streams.GetValueOrDefault(streamId) ?? []) {
        yield return envelope;
      }
    }

    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull => Task.CompletedTask;
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<TMessage>>());
    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<IEvent>>());
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(0L);
    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => [];
  }
}
