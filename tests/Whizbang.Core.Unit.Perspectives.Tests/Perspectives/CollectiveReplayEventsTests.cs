// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1859 // a handler returns the spec interface, as a generated invoker expects

using System.Diagnostics.Metrics;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// What the replays of one process hold of their tenant's collectives: one copy of each payload and its hops between them,
/// however many replays hold them at once, read a few replays and a batch of streams at a time. The store hands back new
/// instances on every read, as a store that deserializes them does.
/// </summary>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveReplayEvents.cs</tests>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</tests>
/// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveReplayEventsTests {
  private const string TENANT = "tenant-a";

  internal sealed class Ticket {
    public string Name { get; set; } = string.Empty;
    public List<string>? Tags { get; set; }
  }

  internal sealed class Board {
    public List<string>? Tags { get; set; }
  }

  /// <summary>A collective setting a string: its payload can be shared.</summary>
  internal sealed record Rename(string Name) : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  /// <summary>A collective setting a list, which a later apply of one row could change in place.</summary>
  internal sealed record Retag(List<string> Tags) : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  private sealed record Spec<TModel>(Expression<Action<ICollectiveSetters<TModel>>> Setters) : ICollectiveSpec<TModel>
      where TModel : class {
    public Expression<Func<PerspectiveRow<TModel>, bool>>? Where => null;
  }

  internal sealed class Handler {
    public int Builds => Asked.Count;
    public List<IEvent> Asked { get; } = [];
    public bool Throws { get; init; }

    public object Rename(Rename e) {
      Asked.Add(e);
      return Throws ? throw new InvalidOperationException("the handler failed") : new Spec<Ticket>(s => s.SetProperty(t => t.Name, e.Name));
    }

    public object Retag(Retag e) {
      Asked.Add(e);
      return new Spec<Ticket>(s => s.SetProperty(t => t.Tags, e.Tags));
    }

    public object NameTheBoard(Rename e) {
      Asked.Add(e);
      return new Spec<Board>(s => s.SetProperty(b => b.Tags, new List<string> { e.Name }));
    }
  }

  private static readonly CollectiveApplyEntry _rename = _entry<Ticket, Rename>(static (h, e) => h.Rename(e));
  private static readonly CollectiveApplyEntry _retag = _entry<Ticket, Retag>(static (h, e) => h.Retag(e));
  private static readonly CollectiveApplyEntry _board = _entry<Board, Rename>(static (h, e) => h.NameTheBoard(e));

  private static CollectiveApplyEntry _entry<TModel, TEvent>(Func<Handler, TEvent, object> build) where TEvent : ICollectiveEvent => new(
    typeof(TModel), typeof(TEvent), typeof(Handler), typeof(TEvent).Name, CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
    (h, e, _) => build((Handler)h, (TEvent)e));

  /// <summary>Reads each collective stream anew, counting the reads and how many run at once; held until released when asked.</summary>
  private sealed class Store(IReadOnlyList<Func<IEvent>> make, bool batches = true) : IEventStore, IEventStoreQuery {
    private readonly Guid[] _ids = [.. make.Select(static (_, i) => Guid.Parse($"01930000-0000-7000-8000-{i + 1:x12}"))];
    private int _reading;

    public TaskCompletionSource? Held { get; init; }
    public List<int> Reads { get; } = [];
    public int MostAtOnce { get; private set; }
    public int ReadingNow => Volatile.Read(ref _reading);
    public IReadOnlyList<Guid> Ids => _ids;
    public long CommitOffset { get; set; }
    public int FirstVersion { get; init; } = 1;
    public bool Lists { get; init; } = true;

    private MessageEnvelope<IEvent> _stored(int i) => new() {
      MessageId = MessageId.From(_ids[i]),
      Payload = make[i](),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [new MessageHop {
        Type = HopType.Current,
        Timestamp = DateTimeOffset.UnixEpoch,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Topic = $"topic-{i}",
      }],
      LocalCommitSequence = CommitOffset + i + 1,
    };

    public IQueryable<EventStoreRecord> Query => _ids.Where(_ => Lists).Select((id, i) => new EventStoreRecord {
      Id = id,
      StreamId = id,
      AggregateId = id,
      AggregateType = "Collective",
      Version = FirstVersion,
      EventType = TypeNameFormatter.Format(make[i]().GetType()),
      EventData = null,
      Metadata = null,
      Scope = new PerspectiveScope { TenantId = TENANT },
      CommitSequence = CommitOffset + i + 1,
    }).AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query;
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query;

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?> ReadPolymorphicManyAsync(
        IReadOnlyList<(Guid StreamId, Guid? FromEventId)> streams, IReadOnlyList<Type> eventTypes,
        CancellationToken cancellationToken = default) {
      if (!batches) {
        return null;
      }
      lock (Reads) {
        Reads.Add(streams.Count);
        MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _reading));
      }
      if (Held is not null) {
        await Held.Task.WaitAsync(cancellationToken);
      }
      Interlocked.Decrement(ref _reading);
      return streams.ToDictionary(
        static s => s.StreamId, s => (IReadOnlyList<MessageEnvelope<IEvent>>)[_stored(Array.IndexOf(_ids, s.StreamId))]);
    }

    public IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      new[] { _stored(Array.IndexOf(_ids, streamId)) }.ToAsyncEnumerable();

    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull =>
      throw new NotSupportedException();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(
        Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
        Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) =>
      throw new NotSupportedException();
  }

  /// <summary>An executor that is not the framework's, which cannot say whether a spec's values may be shared.</summary>
  private sealed class PlainExecutor : ICollectiveInMemoryExecutor {
    public Type ModelType => typeof(Ticket);
    public object ApplyToRow(object spec, object currentModel, Guid streamId) => currentModel;
  }

  private static ServiceProvider _host(CollectiveDefaults? defaults = null, Handler? handler = null, bool shares = true,
      Action<IServiceCollection>? configure = null) {
    var services = new ServiceCollection().AddSingleton(defaults ?? new CollectiveDefaults()).AddSingleton(handler ?? new Handler());
    if (shares) {
      services.AddSingleton<CollectiveReplayEvents>();
    }
    configure?.Invoke(services);
    return services.BuildServiceProvider();
  }

  // A scope's applier: each replay of a worker has its own, and all of a host's share its singletons.
  private static CollectiveReplayApplier _applier(IServiceProvider host, Store store, CollectiveApplyEntry[] entries,
      ICollectiveInMemoryExecutor? executor = null, CollectiveReplayApplier.ReplaySources? sources = null) =>
    new(entries, host, store, store, [executor ?? new CollectiveInMemoryExecutor<Ticket>(), new CollectiveInMemoryExecutor<Board>()],
      sources ?? new CollectiveReplayApplier.ReplaySources(ArchivedStreams: null, Reach: null, FanOuts: []));

  private static Task<IReadOnlyList<MessageEnvelope<IEvent>>> _replayAsync<TModel>(CollectiveReplayApplier applier) =>
    applier.InterleaveAfterAsync(typeof(TModel), [], new CollectiveReplayStart(TENANT) { RowId = _row, StampMark = 0 }, CancellationToken.None);

  private static readonly Guid _row = Guid.Parse("01937000-0000-7000-8000-0000000000aa");

  // ===== one copy =====

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ReplaysHeldTogether_HoldOneCopyOfEachCollective_AndEnvelopesOfTheirOwnAsync(bool batches) {
    var store = new Store([static () => new Rename("a"), static () => new Rename("b")], batches);
    await using var host = _host();

    var held = new List<IReadOnlyList<MessageEnvelope<IEvent>>>();
    for (var i = 0; i < 10; i++) {
      held.Add(await _replayAsync<Ticket>(_applier(host, store, [_rename])));
    }

    var all = held.SelectMany(static r => r).ToList();
    await Assert.That(all.Count).IsEqualTo(20).Because("the control: every replay folds both collectives");
    await Assert.That(all.Select(static e => e.Payload).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(2)
      .Because("ten replays held together hold one copy of each payload, not ten");
    await Assert.That(all.SelectMany(static e => e.Hops).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(2)
      .Because("and one copy of its hops, most of what a collective weighs");
    await Assert.That(held.Select(static r => string.Join(',', r.Select(e => ((Rename)e.Payload).Name + e.Hops[0].Topic + e.LocalCommitSequence))).Distinct())
      .IsEquivalentTo(["atopic-01,btopic-12"]).Because("each replay folds the same collectives in the same order as before");
    held[0][0].AddHop(held[0][1].Hops[0]);
    held[0][0].GetOrCreateReceptorInvocations().Clear();
    await Assert.That(held[1][0].Hops.Count).IsEqualTo(1).Because("the hop list is the replay's own: another's additions never reach it");
    await Assert.That(held[1][0].ReceptorInvocations).IsNull().Because("a receptor recorded on one row's envelope is not recorded on another's");
  }

  [Test]
  public async Task APayloadARowCouldChange_StaysEachReplaysOwn_AndItsHopsAreSharedAsync() {
    var store = new Store([static () => new Retag(["x"])]);
    var handler = new Handler();
    await using var host = _host(handler: handler);

    var held = new List<MessageEnvelope<IEvent>>();
    for (var i = 0; i < 4; i++) {
      held.Add((await _replayAsync<Ticket>(_applier(host, store, [_retag])))[0]);
    }

    await Assert.That(held.Select(static e => e.Payload).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(4)
      .Because("the list the collective carries is written into the row, so a row must not hold another row's list (#3055)");
    await Assert.That(held.SelectMany(static e => e.Hops).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(1);
    await Assert.That(handler.Builds).IsEqualTo(1).Because("whether a collective's values may be shared is asked once, not per replay");
  }

  [Test]
  public async Task AnotherModelsReplays_KeepACopyOfTheirOwn_SinceItsSettersMayWriteWhatThisOnesDoNotAsync() {
    var store = new Store([static () => new Rename("a")]);
    await using var host = _host();
    var applier = _applier(host, store, [_rename, _board]);

    var ticket = (await _replayAsync<Ticket>(applier))[0];
    var again = (await _replayAsync<Ticket>(applier))[0];
    var board = (await _replayAsync<Board>(applier))[0];

    await Assert.That(again.Payload).IsSameReferenceAs(ticket.Payload);
    await Assert.That(board.Payload).IsNotSameReferenceAs(ticket.Payload);
  }

  [Test]
  public async Task AnExecutorThatCannotSay_OrAHostWithoutTheSharedCopies_KeepsEachReplayItsOwnAsync() {
    var store = new Store([static () => new Rename("a")]);
    await using var host = _host();
    await using var alone = _host(shares: false);

    var plain = new[] {
      (await _replayAsync<Ticket>(_applier(host, store, [_rename], new PlainExecutor())))[0],
      (await _replayAsync<Ticket>(_applier(host, store, [_rename], new PlainExecutor())))[0],
    };
    var unshared = new[] {
      (await _replayAsync<Ticket>(_applier(alone, store, [_rename])))[0], (await _replayAsync<Ticket>(_applier(alone, store, [_rename])))[0],
    };

    await Assert.That(plain[1].Payload).IsNotSameReferenceAs(plain[0].Payload);
    await Assert.That(unshared[1].Payload).IsNotSameReferenceAs(unshared[0].Payload);
    await Assert.That(unshared[1].Hops[0]).IsNotSameReferenceAs(unshared[0].Hops[0]);
  }

  // A stamp folds the collective it names, which a replay reads by the same path as those it merges.
  [Test]
  public async Task AStampedCollective_IsFoldedFromTheOneCopyTooAsync() {
    var store = new Store([static () => new Rename("a")]);
    var handler = new Handler();
    await using var host = _host(handler: handler);
    var sources = new CollectiveReplayApplier.ReplaySources(ArchivedStreams: null, Reach: null, FanOuts: []) {
      Stamps = (_, _) => Task.FromResult(new CollectiveStampRead(
        [new CollectiveStampFold(1, store.Ids[0], _rename.EntryKey, 1, null, null, TENANT)],
        new HashSet<(Guid, string)> { (store.Ids[0], _rename.EntryKey) }, StampingInForce: true)),
    };

    var names = new List<string>();
    var held = new List<object>();
    for (var i = 0; i < 3; i++) {
      var applier = _applier(host, store, [_rename], sources: sources);
      var merged = await _replayAsync<Ticket>(applier);
      names.Add(((Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket(), _row, merged.Single().Payload)).Name);
      held.Add(merged);
    }

    await Assert.That(names).IsEquivalentTo(["a", "a", "a"]);
    await Assert.That(handler.Asked.Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(1)
      .Because("each replay's handler built its spec from the one copy");
    GC.KeepAlive(held);
  }

  // A handler that throws fails the fold of a row it reaches, as before, never the read of every row it does not.
  [Test]
  public async Task AHandlerThatThrows_LeavesTheCollectiveEachReplaysOwn_LogsIt_AndFailsOnlyTheFoldAsync() {
    var log = new LogLines();
    var store = new Store([static () => new Rename("a")]);
    await using var host = _host(handler: new Handler { Throws = true },
      configure: s => s.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(log)));
    var applier = _applier(host, store, [_rename]);

    var first = (await _replayAsync<Ticket>(applier))[0];
    var second = (await _replayAsync<Ticket>(applier))[0];

    await Assert.That(second.Payload).IsNotSameReferenceAs(first.Payload);
    await Assert.That(log.Lines.Count(l => l.Contains(first.MessageId.Value.ToString(), StringComparison.Ordinal))).IsEqualTo(1);
    await Assert.That(() => applier.ApplyInMemory(typeof(Ticket), new Ticket(), _row, first.Payload)).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task TheCopiesNoReplayHolds_AreLetGo_AndTheirEntriesSweptAsync() {
    var events = new CollectiveReplayEvents(new CollectiveDefaults());
    var kept = _envelope(new Rename("kept"));
    events.Share(typeof(Ticket), kept, static _ => true);
    _shareAndDrop(events, CollectiveReplayEvents.SWEEP_AT - 1);
    await Assert.That(events.Count).IsEqualTo(CollectiveReplayEvents.SWEEP_AT).Because("the control: every collective has an entry");

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    events.Share(typeof(Ticket), _envelope(new Rename("one more")), static _ => true);

    await Assert.That(events.Count).IsLessThanOrEqualTo(8)
      .Because("the entries of copies no replay holds go at the next sweep; a frame can keep a few alive");
    var again = new MessageEnvelope<IEvent>(kept.MessageId, new Rename("kept"), []);
    events.Share(typeof(Ticket), again, static _ => true);
    await Assert.That(again.Payload).IsSameReferenceAs(kept.Payload).Because("a copy a replay still holds stays");
    GC.KeepAlive(kept);
  }

  [Test]
  public async Task TwoReplaysThatReadACollectiveTogether_HoldTheFirstCopyKeptAsync() {
    var events = new CollectiveReplayEvents(new CollectiveDefaults());
    var one = _envelope(new Rename("a"));
    var other = new MessageEnvelope<IEvent>(one.MessageId, new Rename("a"), []);

    // The second replay keeps its copy while the first is still asking whether the values may be shared.
    var shared = events.Share(typeof(Ticket), one, _ => !events.Share(typeof(Ticket), other, static _ => true));

    await Assert.That(shared).IsTrue();
    await Assert.That(one.Payload).IsSameReferenceAs(other.Payload);
  }

  [Test]
  public async Task ACollectiveReadAgainAfterItsCopyWasLetGo_IsKeptAgain_WithoutAskingItsHandlersAgainAsync() {
    var events = new CollectiveReplayEvents(new CollectiveDefaults());
    var id = MessageId.New();
    _shareAndDrop(events, 1, id);
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    var first = new MessageEnvelope<IEvent>(id, new Rename("read again"), []);
    var second = new MessageEnvelope<IEvent>(id, new Rename("read again"), []);
    var firstShared = events.Share(typeof(Ticket), first, static _ => throw new InvalidOperationException("asked again"));
    var secondShared = events.Share(typeof(Ticket), second, static _ => throw new InvalidOperationException("asked again"));

    await Assert.That((firstShared, secondShared)).IsEqualTo((false, true)).Because("the copy no replay held is gone, so the next read is the copy");
    await Assert.That(second.Payload).IsSameReferenceAs(first.Payload);
    await Assert.That(events.Count).IsEqualTo(1);
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static void _shareAndDrop(CollectiveReplayEvents events, int count, MessageId? id = null) {
    for (var i = 0; i < count; i++) {
      events.Share(typeof(Ticket), new MessageEnvelope<IEvent>(id ?? MessageId.New(), new Rename("dropped"), []), static _ => true);
    }
  }

  private static MessageEnvelope<IEvent> _envelope(IEvent payload) => new(MessageId.New(), payload, []);

  // ===== what one row's replay read never follows a shared copy into another's =====

  [Test]
  public async Task WhatOneReplayReadOfACollective_IsReadAgainForTheNext_ThoughBothHoldOneCopyAsync() {
    var store = new Store([static () => new Rename("a")]);
    await using var host = _host();
    var id = store.Ids[0];
    var queued = true;
    var stamped = true;
    var applier = _applier(host, store, [_rename, _entry<Ticket, Rename>(static (h, e) => h.Rename(e)) with { MethodName = "Second" }],
      sources: new CollectiveReplayApplier.ReplaySources(
        ArchivedStreams: null,
        Reach: (_, _) => Task.FromResult<IReadOnlyDictionary<Guid, CollectiveApplyReach>>(
          CollectiveApplyReach.From(queued ? [(id, null, null, false, false, true)] : [])),
        FanOuts: []) {
        Stamps = (_, _) => Task.FromResult(new CollectiveStampRead(
          [], stamped ? new HashSet<(Guid, string)> { (id, _rename.EntryKey) } : [], StampingInForce: stamped)),
      });

    var first = (await _replayAsync<Ticket>(applier))[0];
    var firstName = ((Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket(), _row, first.Payload)).Name;
    var firstInFlight = applier.IsInFlight(first.Payload);
    stamped = false;
    var second = (await _replayAsync<Ticket>(applier))[0];
    var secondInFlight = applier.IsInFlight(second.Payload);
    queued = false;
    var third = (await _replayAsync<Ticket>(applier))[0];
    var thirdName = ((Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket(), _row, third.Payload)).Name;

    await Assert.That(second.Payload).IsSameReferenceAs(first.Payload).Because("the control: both replays hold one copy");
    await Assert.That(third.Payload).IsSameReferenceAs(first.Payload);
    await Assert.That((firstName, firstInFlight)).IsEqualTo(("", false))
      .Because("one handler is stamped, and the other is still queued and will stamp, so nothing folds and nothing is in flight");
    await Assert.That(secondInFlight).IsTrue().Because("the second read says no apply stamps, so the queued collective is in flight");
    await Assert.That(applier.IsInFlight(third.Payload)).IsFalse().Because("the third read says it is no longer queued");
    await Assert.That(thirdName).IsEqualTo("a").Because("and that no handler is stamped and it reached every row, so it folds");
  }

  // ===== bounded reads =====

  [Test]
  public async Task ReplaysStartedTogether_ReadCollectives_AtMostTheBoundAtATimeAsync() {
    var store = new Store([static () => new Rename("a")]) { Held = new TaskCompletionSource() };
    await using var host = _host(new CollectiveDefaults { MaxConcurrentReplayCollectiveReads = 2 });

    // Every step before the read completes at once, so each replay is at its read, or waiting for its turn, on return.
    var replays = Enumerable.Range(0, 8).Select(_ => _replayAsync<Ticket>(_applier(host, store, [_rename]))).ToList();
    var reading = store.ReadingNow;
    store.Held.SetResult();
    var held = await Task.WhenAll(replays);

    await Assert.That(reading).IsEqualTo(2).Because("eight replays started together, and only two read; the rest hold nothing yet");
    await Assert.That(store.MostAtOnce).IsEqualTo(2);
    await Assert.That(held.Select(static r => r[0].Payload).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(1);
  }

  [Test]
  public async Task ABoundOfZero_LetsEveryReplayReadAtOnceAsync() {
    var store = new Store([static () => new Rename("a")]) { Held = new TaskCompletionSource() };
    await using var host = _host(new CollectiveDefaults { MaxConcurrentReplayCollectiveReads = 0 });

    var replays = Enumerable.Range(0, 8).Select(_ => _replayAsync<Ticket>(_applier(host, store, [_rename]))).ToList();
    var reading = store.ReadingNow;
    store.Held.SetResult();
    await Task.WhenAll(replays);

    await Assert.That(reading).IsEqualTo(8);
  }

  [Test]
  public async Task AReplayCanceledWhileItWaitsOrReads_GivesItsTurnBackAsync() {
    var store = new Store([static () => new Rename("a")]) { Held = new TaskCompletionSource() };
    await using var host = _host(new CollectiveDefaults { MaxConcurrentReplayCollectiveReads = 1 });
    using var cancel = new CancellationTokenSource();
    Task<IReadOnlyList<MessageEnvelope<IEvent>>> start() => _applier(host, store, [_rename])
      .InterleaveAfterAsync(typeof(Ticket), [], new CollectiveReplayStart(TENANT), cancel.Token);
    var (reading, waiting) = (start(), start());

    await cancel.CancelAsync();
    await Assert.That(async () => await reading).Throws<OperationCanceledException>();
    await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
    store.Held.SetResult();

    await Assert.That((await _replayAsync<Ticket>(_applier(host, store, [_rename]))).Count).IsEqualTo(1)
      .Because("a turn a canceled replay kept would stop every replay after it");
  }

  [Test]
  public async Task AReplay_ReadsItsCollectiveStreams_ABatchAtATime_InTheSameOrderAsync() {
    var store = new Store([.. Enumerable.Range(0, 5).Select(static i => (Func<IEvent>)(() => new Rename($"n{i}")))]);
    await using var host = _host(new CollectiveDefaults { ReplayCollectiveReadBatchSize = 2 });

    var folded = await _replayAsync<Ticket>(_applier(host, store, [_rename]));

    await Assert.That(store.Reads).IsEquivalentTo([2, 2, 1], CollectionOrdering.Matching);
    await Assert.That(folded.Select(static e => ((Rename)e.Payload).Name)).IsEquivalentTo(["n0", "n1", "n2", "n3", "n4"], CollectionOrdering.Matching);
  }

  // ===== one read for the rows of a rebuild batch =====

  [Test]
  public async Task TheRowsOfOneBatch_ReadEachCollectiveStreamOnceAsync() {
    var store = new Store([static () => new Rename("a"), static () => new Rename("b")]);
    await using var host = _host();
    var applier = _applier(host, store, [_rename]);

    List<IReadOnlyList<MessageEnvelope<IEvent>>> rows = [];
    using (CollectiveReplayBatch.Begin()) {
      for (var i = 0; i < 5; i++) {
        rows.Add(await _replayAsync<Ticket>(applier));
      }
    }
    var readForTheBatch = store.Reads.Count;
    _ = await _replayAsync<Ticket>(applier);

    await Assert.That(readForTheBatch).IsEqualTo(1).Because("five rows of a batch fold the same collectives from one read");
    await Assert.That(store.Reads.Count).IsEqualTo(2).Because("the batch over, nothing it kept is used");
    await Assert.That(rows.Select(static r => string.Join(',', r.Select(static e => e.LocalCommitSequence + ((Rename)e.Payload).Name + e.Hops[0].Topic))).Distinct())
      .IsEquivalentTo(["1atopic-0,2btopic-1"]);
    await Assert.That(rows.SelectMany(static r => r).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(10)
      .Because("each row's envelopes are its own");
    await Assert.That(rows.SelectMany(static r => r).Select(static e => e.Hops).Distinct(ReferenceEqualityComparer.Instance).Count()).IsEqualTo(10);
  }

  // What the store lists decides, afresh for every row: a stream stamped since, or listed from past its first version (an
  // archived prefix), is read, as is one whose payload each row must hold its own copy of, or that the bound leaves out.
  [Test]
  public async Task ARowOfABatch_ReadsAStreamAgain_WhenItIsListedOtherwise_OrMayNotBeKeptAsync() {
    async Task<int> readsAsync(Func<IEvent> make, CollectiveApplyEntry entry, int most, Action<Store>? between = null, int version = 1, bool shares = true) {
      var store = new Store([make]) { FirstVersion = version };
      await using var host = _host(new CollectiveDefaults { MaxReplayCollectivesKept = most }, shares: shares);
      var applier = _applier(host, store, [entry]);
      using var batch = CollectiveReplayBatch.Begin();
      _ = await _replayAsync<Ticket>(applier);
      between?.Invoke(store);
      _ = await _replayAsync<Ticket>(applier);
      _ = await _replayAsync<Ticket>(applier);
      return store.Reads.Count;
    }
    static Rename rename() => new("a");

    await Assert.That(await readsAsync(rename, _rename, most: 1)).IsEqualTo(1).Because("the control: one collective, a bound of one");
    await Assert.That(await readsAsync(rename, _rename, most: 1, between: static s => s.CommitOffset = 100)).IsEqualTo(2)
      .Because("the store lists another commit sequence, so the second row reads it again, and the third folds that read");
    await Assert.That(await readsAsync(rename, _rename, most: 0)).IsEqualTo(3);
    await Assert.That(await readsAsync(rename, _rename, most: 1, version: 2)).IsEqualTo(3);
    await Assert.That(await readsAsync(static () => new Retag(["x"]), _retag, most: 1)).IsEqualTo(3);
    await Assert.That(await readsAsync(rename, _rename, most: 1, shares: false)).IsEqualTo(3);
  }

  // A key's stream another tenant or type also writes to is listed in part, so what was read of it is not what is listed.
  [Test]
  public async Task AStreamThePositionsListInPart_IsNotKeptAsync() {
    var kept = new CollectiveReplayKept(10);
    var (listed, unlisted) = (_envelope(new Rename("a")), _envelope(new Rename("b")));
    var stream = Guid.CreateVersion7();
    var at = new List<CollectiveReplayApplier.CollectivePosition> { new(stream, listed.MessageId.Value, null) { Version = 1 } };

    kept.Keep(typeof(Ticket), stream, at, [listed, unlisted]);
    await Assert.That(kept.Take(typeof(Ticket), stream, at)).IsNull();
    kept.Keep(typeof(Ticket), stream, at, [listed]);
    await Assert.That(kept.Take(typeof(Ticket), stream, at)!.Single().MessageId).IsEqualTo(listed.MessageId);
    await Assert.That(kept.Take(typeof(Board), stream, at)).IsNull();
  }

  [Test]
  public async Task AnArchivedStream_WhichNoPositionLists_IsReadForEveryRowOfABatchAsync() {
    var store = new Store([static () => new Rename("a")]) { Lists = false };
    await using var host = _host();
    var applier = _applier(host, store, [_rename], sources: new CollectiveReplayApplier.ReplaySources(
      ArchivedStreams: (_, _, _) => Task.FromResult<IReadOnlyList<Guid>>(store.Ids), Reach: null, FanOuts: []));

    using var batch = CollectiveReplayBatch.Begin();
    var first = await _replayAsync<Ticket>(applier);
    var second = await _replayAsync<Ticket>(applier);

    await Assert.That((first.Count, second.Count, store.Reads.Count)).IsEqualTo((1, 1, 2));
  }

  // A row folds its tenant's collectives in one order, so a cache smaller than that many evicts each spec before the next
  // row asks for it. A rebuild batch's rows are known to fold the same ones, so the cache grows to hold them, to the bound.
  [Test]
  [Arguments(true, 25_000, 3)]
  [Arguments(true, 2, 9)]
  [Arguments(false, 25_000, 9)]
  public async Task ABatchWhoseRowsFoldMoreCollectivesThanTheSpecCacheHolds_CompilesEachOnceAsync(bool batch, int kept, int compiles) {
    var store = new Store([static () => new Rename("a"), static () => new Rename("b"), static () => new Rename("c")]);
    var handler = new Handler();
    await using var host = _host(new CollectiveDefaults { ReplaySpecCacheCapacity = 1, MaxReplayCollectivesKept = kept }, handler);
    var applier = _applier(host, store, [_rename]);
    const int ASKED = 3;

    using (batch ? CollectiveReplayBatch.Begin() : null) {
      List<object> held = [];
      for (var i = 0; i < 3; i++) {
        var merged = await _replayAsync<Ticket>(applier);
        held.Add(merged);
        var row = merged.Aggregate((object)new Ticket(), (model, e) => applier.ApplyInMemory(typeof(Ticket), model, _row, e.Payload));
        await Assert.That(((Ticket)row).Name).IsEqualTo("c");
      }
    }

    await Assert.That(handler.Builds - ASKED).IsEqualTo(compiles)
      .Because("the handler builds a spec for each compile, and once for each collective to say whether it may be shared");
  }

  // ===== defaults and the counter =====

  [Test]
  public async Task TheDefaults_BoundTheReads_AndWhatABatchKeepsAsync() {
    var defaults = new CollectiveDefaults();

    await Assert.That((defaults.ReplayCollectiveReadBatchSize, defaults.MaxConcurrentReplayCollectiveReads, defaults.MaxReplayCollectivesKept))
      .IsEqualTo((1000, 4, 25_000));
    await Assert.That(() => new CollectiveReplayEvents(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheCounter_TellsCopiesReadFromCopiesSharedAsync() {
    var store = new Store([static () => new Rename("a"), static () => new Retag(["x"])]);
    await using var host = _host(configure: _withMetrics);
    using var counts = new Counts(host);

    var held = new[] {
      await _replayAsync<Ticket>(_applier(host, store, [_rename, _retag])),
      await _replayAsync<Ticket>(_applier(host, store, [_rename, _retag])),
      await _replayAsync<Ticket>(_applier(host, store, [_rename, _retag])),
    };

    await Assert.That(counts.Read()).IsEqualTo((4L, 2L))
      .Because("the first replay's two and each later one's retag are its own; the rename is shared twice");
    GC.KeepAlive(held);
  }

  [Test]
  public async Task TheCounter_CountsWhatABatchFoldsFromItsOneRead_AsShared_ThoughItKeepsNoSpecsAsync() {
    var store = new Store([static () => new Rename("a")]);
    await using var host = _host(new CollectiveDefaults { ReplaySpecCacheCapacity = 0 }, configure: _withMetrics);
    using var counts = new Counts(host);
    var applier = _applier(host, store, [_rename]);

    using var batch = CollectiveReplayBatch.Begin();
    _ = await _replayAsync<Ticket>(applier);
    _ = await _replayAsync<Ticket>(applier);

    await Assert.That((counts.Read(), store.Reads.Count)).IsEqualTo(((1L, 1L), 1));
  }

  private static void _withMetrics(IServiceCollection services) =>
    services.AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>();

  /// <summary>Reads one host's counter of the collectives its replays read.</summary>
  private sealed class Counts : IDisposable {
    private readonly Dictionary<string, long> _byResult = [];
    private readonly MeterListener _listener = new();

    public Counts(IServiceProvider host) {
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        // A passive counter also reports its untagged total.
        if (tags.Length > 0) {
          _byResult[(string)tags[0].Value!] = value;
        }
      });
      _listener.EnableMeasurementEvents(host.GetRequiredService<PerspectiveMetrics>().CollectiveReplayEvents.Instrument);
    }

    public (long Own, long Shared) Read() {
      _listener.RecordObservableInstruments();
      return (_byResult["own"], _byResult["shared"]);
    }

    public void Dispose() => _listener.Dispose();
  }

  private sealed class LogLines : ILoggerProvider, ILogger {
    public List<string> Lines { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Lines.Add(formatter(state, exception));
    public void Dispose() { }
  }
}
