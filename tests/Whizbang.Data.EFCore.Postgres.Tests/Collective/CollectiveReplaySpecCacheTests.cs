// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1859 // a handler returns the spec interface, as a generated invoker expects

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// #3048: a rebuild or rewind compiles each collective's predicate and setters once and reuses them for every row it folds
/// the collective into, rather than compiling them again for every row. Read through the public counter
/// <c>whizbang.perspective.collective_replay.specs</c> (compiled or reused) and through the handler, which a reused
/// predicate no longer has to run for a row outside the cohort. The store hands back new event instances on every read,
/// as a store that deserializes them does, so nothing here relies on two rows sharing one event object.
/// </summary>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</tests>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveReplaySpecCache.cs</tests>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveInMemoryEvaluator.cs</tests>
/// <docs>fundamentals/messaging/collective-events#replay-compiles-each-collective-once</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveReplaySpecCacheTests {
  private const string TENANT = "tenant-a";

  internal sealed class Ticket {
    public string Status { get; set; } = "Open";
    public Guid CustomerId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Counter { get; set; }
    public int Total { get; set; }
    public List<string>? Tags { get; set; }
    public List<Line>? Lines { get; set; }
    public bool Flag { get; set; }
    public Priority Level { get; set; }
    public DateTimeOffset At { get; set; }
    public decimal Price { get; set; }
    public int? Maybe { get; set; }
    public MessageId Ref { get; set; }
  }

  internal enum Priority { Low, High }

  internal sealed class Board {
    public string Title { get; set; } = string.Empty;
  }

  internal sealed record Line(string Key, int Quantity);

  internal sealed record Relabel(string Status, string Name, int Delta, List<string> Tags, Line Line) : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  /// <summary>A collective whose apply refines no rows: every row of the tenant is in its cohort.</summary>
  internal sealed record RenameAll(string Name) : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  internal sealed record Renamed(string Name) : IEvent;

  /// <summary>A collective whose setters write only immutable values (#3055).</summary>
  internal sealed record Stamp(
      string Status, string Name, int Delta, bool Flag, Guid Customer, Priority Level, DateTimeOffset At, decimal Price,
      int? Maybe, MessageId Ref) : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  /// <summary>A collective whose setters write one immutable value and one list (#3055).</summary>
  internal sealed record Retag(string Name, List<string> Tags) : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  private sealed record TicketSpec(
      Expression<Action<ICollectiveSetters<Ticket>>> Setters,
      Expression<Func<PerspectiveRow<Ticket>, bool>>? Where = null) : ICollectiveSpec<Ticket>;

  private sealed record BoardSpec(Expression<Action<ICollectiveSetters<Board>>> Setters) : ICollectiveSpec<Board>;

  /// <summary>The ticket handlers; counts how often each builds a spec.</summary>
  internal sealed class TicketHandler {
    private int _relabels;
    private int _renames;
    private int _stamps;
    private int _retags;
    public int Relabels => _relabels;
    public int Renames => _renames;
    public int Stamps => _stamps;
    public int Retags => _retags;

    public ICollectiveSpec<Ticket> Apply(Relabel e) {
      Interlocked.Increment(ref _relabels);
      return new TicketSpec(
        s => s.SetProperty(t => t.Name, e.Name)
          .SetProperty(t => t.Counter, -e.Delta)
          .SetProperty(t => t.Total, t => t.Total + 10)
          .SetProperty(t => t.Tags, e.Tags)
          .UpsertElement(t => t.Lines, l => l.Key, e.Line),
        r => r.Data.Status == e.Status);
    }

    public ICollectiveSpec<Ticket> Apply(RenameAll e) {
      Interlocked.Increment(ref _renames);
      return new TicketSpec(s => s.SetProperty(t => t.Name, e.Name));
    }

    public ICollectiveSpec<Ticket> Apply(Stamp e) {
      Interlocked.Increment(ref _stamps);
      return new TicketSpec(
        s => s.SetProperty(t => t.Name, e.Name)
          .SetProperty(t => t.Counter, -e.Delta)
          .SetProperty(t => t.Total, t => t.Total + 10)
          .SetProperty(t => t.Flag, e.Flag)
          .SetProperty(t => t.CustomerId, e.Customer)
          .SetProperty(t => t.Level, e.Level)
          .SetProperty(t => t.At, e.At)
          .SetProperty(t => t.Price, e.Price)
          .SetProperty(t => t.Maybe, e.Maybe)
          .SetProperty(t => t.Ref, e.Ref)
          .UpsertElement(t => t.Tags, tag => tag, "stamped-" + e.Name),
        r => r.Data.Status == e.Status);
    }

    public ICollectiveSpec<Ticket> Apply(Retag e) {
      Interlocked.Increment(ref _retags);
      return new TicketSpec(s => s.SetProperty(t => t.Name, e.Name).SetProperty(t => t.Tags, e.Tags));
    }
  }

  internal sealed class BoardHandler {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits.")]
    public ICollectiveSpec<Board> Apply(Relabel e) => new BoardSpec(s => s.SetProperty(b => b.Title, "board " + e.Name));
  }

  /// <summary>
  /// A handler that builds a differently shaped spec on every other call, as no pure handler would. It sets a list, so
  /// each row in the cohort asks it for its own spec (#3055).
  /// </summary>
  internal sealed class ShiftingHandler {
    private int _calls;

    public ICollectiveSpec<Ticket> Apply(RenameAll e) =>
      Interlocked.Increment(ref _calls) % 2 == 1
        ? new TicketSpec(s => s.SetProperty(t => t.Name, e.Name).SetProperty(t => t.Tags, new List<string> { e.Name }))
        : new TicketSpec(s => s.SetProperty(t => t.Name, e.Name).SetProperty(t => t.Tags, new List<string> { e.Name })
          .SetProperty(t => t.Counter, 7));
  }

  internal sealed class RenameProjection {
    private int _calls;
    public int Calls => _calls;

    public ICollectiveSpec<Ticket> Apply(Renamed e) {
      Interlocked.Increment(ref _calls);
      return new TicketSpec(s => s.SetProperty(t => t.Name, e.Name));
    }
  }

  private static readonly CollectiveApplyEntry _relabelTickets = new(
    typeof(Ticket), typeof(Relabel), typeof(TicketHandler), nameof(TicketHandler.Apply),
    CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
    static (h, e, _) => ((TicketHandler)h).Apply((Relabel)e));

  private static readonly CollectiveApplyEntry _renameTickets = new(
    typeof(Ticket), typeof(RenameAll), typeof(TicketHandler), nameof(TicketHandler.Apply),
    CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
    static (h, e, _) => ((TicketHandler)h).Apply((RenameAll)e));

  private static readonly CollectiveApplyEntry _stampTickets = new(
    typeof(Ticket), typeof(Stamp), typeof(TicketHandler), nameof(TicketHandler.Apply),
    CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
    static (h, e, _) => ((TicketHandler)h).Apply((Stamp)e));

  private static readonly CollectiveApplyEntry _retagTickets = new(
    typeof(Ticket), typeof(Retag), typeof(TicketHandler), nameof(TicketHandler.Apply),
    CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
    static (h, e, _) => ((TicketHandler)h).Apply((Retag)e));

  private static readonly CollectiveApplyEntry _relabelBoards = new(
    typeof(Board), typeof(Relabel), typeof(BoardHandler), nameof(BoardHandler.Apply),
    CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
    static (h, e, _) => ((BoardHandler)h).Apply((Relabel)e));

  private static readonly CollectiveApplyEntry _shiftingRename = new(
    typeof(Ticket), typeof(RenameAll), typeof(ShiftingHandler), nameof(ShiftingHandler.Apply),
    CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
    static (h, e, _) => ((ShiftingHandler)h).Apply((RenameAll)e));

  /// <summary>
  /// Reads every collective stream it is asked for, building each event anew on each read as a deserializing store does.
  /// </summary>
  private sealed class FreshReadStore(IReadOnlyList<(Guid Id, long Sequence, Func<IEvent> Make)> collectives) : IEventStore {
    public IReadOnlyList<(Guid Id, long Sequence, Func<IEvent> Make)> Collectives => collectives;

    private static MessageEnvelope<IEvent> _envelope(Guid id, long sequence, IEvent payload, string? tenant = null) => new() {
      MessageId = MessageId.From(id),
      Payload = payload,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = tenant is null ? [] : [new MessageHop {
        Type = HopType.Current,
        Timestamp = DateTimeOffset.UnixEpoch,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = tenant, UserId = "user-a" }),
      }],
      LocalCommitSequence = sequence,
    };

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?> ReadPolymorphicManyAsync(
        IReadOnlyList<(Guid StreamId, Guid? FromEventId)> streams, IReadOnlyList<Type> eventTypes,
        CancellationToken cancellationToken = default) {
      var read = new Dictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>();
      foreach (var (stream, _) in streams) {
        read[stream] = [.. collectives.Where(c => c.Id == stream).Select(c => _envelope(c.Id, c.Sequence, c.Make()))];
      }
      return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?>(read);
    }

    public IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      collectives.Where(c => c.Id == streamId).Select(c => _envelope(c.Id, c.Sequence, c.Make(), TENANT)).ToAsyncEnumerable();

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

  /// <summary>Where each collective sits, for the read that finds a tenant's collectives.</summary>
  private sealed class PositionQuery(FreshReadStore store) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => store.Collectives.Select(c => new EventStoreRecord {
      Id = c.Id,
      StreamId = c.Id,
      AggregateId = c.Id,
      AggregateType = "Collective",
      Version = 1,
      EventType = TypeNameFormatter.Format(c.Make().GetType()),
      EventData = null,
      Metadata = null,
      Scope = new PerspectiveScope { TenantId = TENANT },
      CommitSequence = c.Sequence,
    }).AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query;
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query;
  }

  /// <summary>One replay's applier, its handlers and its counter.</summary>
  private sealed class Replay : IDisposable {
    private readonly ServiceProvider _provider;
    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<string, long> _specs = new();

    public Replay(
        IReadOnlyList<CollectiveApplyEntry> entries,
        IReadOnlyList<(Guid Id, long Sequence, Func<IEvent> Make)> collectives,
        CollectiveApplyOptions? options = null,
        IReadOnlyList<PerspectiveFanOutEntry>? fanOuts = null,
        bool withMetrics = true) {
      var services = new ServiceCollection()
        .AddSingleton(Tickets)
        .AddSingleton(new BoardHandler())
        .AddSingleton(new ShiftingHandler())
        .AddSingleton(Projection);
      if (options is not null) {
        services.AddSingleton(options);
      }
      if (withMetrics) {
        services.AddMetrics();
        services.AddSingleton<WhizbangMetrics>();
        services.AddSingleton<PerspectiveMetrics>();
      }
      _provider = services.BuildServiceProvider();
      Store = new FreshReadStore(collectives);
      Applier = new CollectiveReplayApplier(
        entries, _provider, Store, new PositionQuery(Store),
        [new CollectiveInMemoryExecutor<Ticket>(), new CollectiveInMemoryExecutor<Board>()],
        new CollectiveReplayApplier.ReplaySources(ArchivedStreams: null, Reach: null, FanOuts: fanOuts ?? []));
      if (withMetrics) {
        // Only this replay's meter: other tests' metrics publish an instrument of the same name.
        var counter = _provider.GetRequiredService<PerspectiveMetrics>().CollectiveReplaySpecs.Instrument;
        _listener.InstrumentPublished = (instrument, listener) => {
          if (ReferenceEquals(instrument, counter)) {
            listener.EnableMeasurementEvents(instrument);
          }
        };
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
          foreach (var tag in tags) {
            if (tag.Key == "result") {
              // A passive counter is observed: each observation is its cumulative value for the tag.
              _specs[(string)tag.Value!] = value;
            }
          }
        });
        _listener.Start();
      }
    }

    public TicketHandler Tickets { get; } = new();
    public RenameProjection Projection { get; } = new();
    public FreshReadStore Store { get; }
    public CollectiveReplayApplier Applier { get; }

    /// <summary>
    /// How many folds compiled their collective's spec, and how many reused an earlier row's, building their own values.
    /// </summary>
    public (long Compiled, long Reused) Specs {
      get {
        _listener.RecordObservableInstruments();
        return (_specs.GetValueOrDefault("compiled"), _specs.GetValueOrDefault("reused"));
      }
    }

    /// <summary>How many folds reused an earlier row's spec with its values: immutable ones, which no row rebuilds (#3055).</summary>
    public long Shared {
      get {
        _listener.RecordObservableInstruments();
        return _specs.GetValueOrDefault("shared");
      }
    }

    /// <summary>Replays one row: reads the tenant's collectives as a rewind does, and folds each into the row.</summary>
    public async Task<TModel> RowAsync<TModel>(TModel row) where TModel : class {
      var collectives = await Applier.InterleaveAfterAsync(typeof(TModel), [], new CollectiveReplayStart(TENANT), CancellationToken.None);
      var rowId = Guid.CreateVersion7();
      object model = row;
      foreach (var collective in collectives) {
        model = Applier.ApplyInMemory(typeof(TModel), model, rowId, collective.Payload);
      }
      return (TModel)model;
    }

    /// <summary>The tenant's collectives, read once, in fold order.</summary>
    public async Task<IReadOnlyList<IEvent>> ReadAsync<TModel>() =>
      [.. (await Applier.InterleaveAfterAsync(typeof(TModel), [], new CollectiveReplayStart(TENANT), CancellationToken.None)).Select(e => e.Payload)];

    public void Dispose() {
      _listener.Dispose();
      _provider.Dispose();
    }
  }

  // Collectives of separate streams fold in the order of their ids' text (#2449), and two ids minted in one millisecond
  // can fall either way, so each collective takes a version 7 id that sorts after every one made before it.
  private static long _ids;

  private static Guid _nextId() => Guid.Parse($"01930000-0000-7000-8000-{Interlocked.Increment(ref _ids):x12}");

  private static (Guid Id, long Sequence, Func<IEvent> Make) _relabel(long sequence, string status, string name) =>
    (_nextId(), sequence, () => new Relabel(status, name, 3, ["tag-" + name], new Line("line", 1)));

  private static (Guid Id, long Sequence, Func<IEvent> Make) _renameAll(long sequence, string name) =>
    (_nextId(), sequence, () => new RenameAll(name));

  private static readonly Guid _customer = Guid.Parse("01930000-0000-7000-8000-0000000c0ffe");
  private static readonly MessageId _ref = MessageId.From(Guid.Parse("01930000-0000-7000-8000-0000000000ef"));

  private static (Guid Id, long Sequence, Func<IEvent> Make) _stamp(long sequence, string status, string name) =>
    (_nextId(), sequence, () => new Stamp(
      status, name, 4, true, _customer, Priority.High, DateTimeOffset.UnixEpoch.AddDays(3), 12.5m, null, _ref));

  private static (Guid Id, long Sequence, Func<IEvent> Make) _retag(long sequence, string name) =>
    (_nextId(), sequence, () => new Retag(name, ["tag-" + name]));

  // Everything a fold can change on a ticket, to compare a cached replay's rows with a replay that caches nothing.
  private static string _folded(Ticket t) =>
    string.Join('|', t.Status, t.Name, t.Counter, t.Total, t.Flag, t.CustomerId, t.Level, t.At, t.Price, t.Maybe, t.Ref,
      string.Join(',', t.Tags ?? []), string.Join(',', t.Lines ?? []));

  // Folds the same rows through a replay that keeps nothing, so every row builds and compiles its own spec, as before #3048.
  private static async Task<List<string>> _foldedWithoutCacheAsync(
      CollectiveApplyEntry entry, (Guid Id, long Sequence, Func<IEvent> Make) collective, IEnumerable<Func<Ticket>> rows) {
    using var replay = new Replay([entry], [collective], new CollectiveApplyOptions { ReplaySpecCacheCapacity = 0 });
    var folded = new List<string>();
    foreach (var row in rows) {
      folded.Add(_folded(await replay.RowAsync(row())));
    }
    return folded;
  }

  // ===== the compile happens once per collective, not once per row =====

  [Test]
  public async Task AReplay_CompilesEachCollectiveOnce_AndReusesIt_ForEveryRowAfterTheFirstAsync() {
    using var replay = new Replay([_relabelTickets, _renameTickets], [_relabel(10, "Open", "relabeled"), _renameAll(20, "renamed")]);

    var rows = new List<Ticket>();
    for (var i = 0; i < 3; i++) {
      rows.Add(await replay.RowAsync(new Ticket { Status = "Open" }));
    }

    await Assert.That(replay.Specs).IsEqualTo((2L, 2L))
      .Because("each of the two collectives is compiled for the first row and reused for the two rows after it");
    await Assert.That(replay.Shared).IsEqualTo(2L)
      .Because("the rename sets only a string, so its two later rows reuse its values too (#3055); the relabel sets a list");
    foreach (var row in rows) {
      await Assert.That((row.Name, row.Counter, row.Total)).IsEqualTo(("renamed", -3, 10))
        .Because("a reused spec folds each row exactly as a freshly compiled one would");
      await Assert.That(row.Tags).IsEquivalentTo(["tag-relabeled"]);
      await Assert.That(row.Lines).IsEquivalentTo([new Line("line", 1)]);
    }
  }

  [Test]
  public async Task ARowOutsideTheCohort_IsCheckedByTheCompiledPredicate_WithoutBuildingTheSpecAgainAsync() {
    using var replay = new Replay([_relabelTickets], [_relabel(10, "Open", "a"), _relabel(20, "Open", "b")]);

    for (var i = 0; i < 4; i++) {
      var row = await replay.RowAsync(new Ticket { Status = "Closed", Name = "kept" });
      await Assert.That(row.Name).IsEqualTo("kept").Because("a closed ticket is outside both collectives' cohorts");
    }

    await Assert.That(replay.Tickets.Relabels).IsEqualTo(2)
      .Because("the handler builds each collective's spec once; later rows are checked by the predicate compiled from it");
    await Assert.That(replay.Specs).IsEqualTo((2L, 6L));
  }

  [Test]
  public async Task ADifferentCollective_OrADifferentModel_NeverReusesAnothersCompiledSpecAsync() {
    using var replay = new Replay(
      [_relabelTickets, _relabelBoards], [_relabel(10, "Open", "for-open"), _relabel(20, "Closed", "for-closed")]);

    var open = await replay.RowAsync(new Ticket { Status = "Open" });
    var closed = await replay.RowAsync(new Ticket { Status = "Closed" });
    var board = await replay.RowAsync(new Board());
    var openAgain = await replay.RowAsync(new Ticket { Status = "Open" });
    var closedAgain = await replay.RowAsync(new Ticket { Status = "Closed" });
    var boardAgain = await replay.RowAsync(new Board());

    await Assert.That((open.Name, closed.Name, openAgain.Name, closedAgain.Name))
      .IsEqualTo(("for-open", "for-closed", "for-open", "for-closed"))
      .Because("each collective keeps its own predicate and values, though both are the same handler's");
    await Assert.That((board.Title, boardAgain.Title)).IsEqualTo(("board for-closed", "board for-closed"))
      .Because("the board's apply of the same events is compiled for the board, not taken from the ticket's");
    await Assert.That(replay.Specs).IsEqualTo((4L, 6L))
      .Because("two collectives by two models is four compiled specs, each reused on its model's later rows");
    await Assert.That(replay.Shared).IsEqualTo(2L)
      .Because("the board's apply sets only a string, so the second board reuses its values (#3055)");
  }

  // ===== what a reused spec must not share between rows =====

  [Test]
  public async Task EachRow_GetsItsOwnCopyOfTheEventsValues_NeverOneSharedThroughTheCacheAsync() {
    using var replay = new Replay([_relabelTickets], [_relabel(10, "Open", "x")]);

    var first = await replay.RowAsync(new Ticket());
    var second = await replay.RowAsync(new Ticket());
    var third = await replay.RowAsync(new Ticket());

    await Assert.That(replay.Specs).IsEqualTo((1L, 2L));
    await Assert.That(replay.Shared).IsEqualTo(0L).Because("the relabel sets a list and a record, so nothing is shared (#3055)");
    await Assert.That(replay.Tickets.Relabels).IsEqualTo(3).Because("each row in the cohort builds its own spec");
    await Assert.That(second.Tags).IsNotSameReferenceAs(first.Tags)
      .Because("a value the event carries is read from each row's own event, so mutating one row's list leaves the next");
    await Assert.That(third.Tags).IsNotSameReferenceAs(second.Tags);
    await Assert.That(second.Lines![0]).IsNotSameReferenceAs(first.Lines![0])
      .Because("an upserted element is each row's own event's element too");
  }

  [Test]
  public async Task AHandlerThatBuildsADifferentSpecForTheSameEvent_IsAppliedFromEachRowsOwnSpecAsync() {
    using var replay = new Replay([_shiftingRename], [_renameAll(10, "renamed")]);

    var first = await replay.RowAsync(new Ticket());
    var second = await replay.RowAsync(new Ticket());

    await Assert.That((first.Name, first.Counter)).IsEqualTo(("renamed", 0));
    await Assert.That(replay.Shared).IsEqualTo(0L).Because("the handler sets a list, so each row asks it for its own spec");
    await Assert.That((second.Name, second.Counter)).IsEqualTo(("renamed", 7))
      .Because("setters whose shape differs from the compiled ones are applied as the row's own spec builds them");
  }

  // ===== what a reused spec may share between rows (#3055) =====

  [Test]
  public async Task ACollectiveSettingOnlyImmutableValues_IsBuiltOnce_AndItsValuesFoldEveryRowAsync() {
    var collective = _stamp(10, "Open", "stamped");
    using var replay = new Replay([_stampTickets], [collective]);
    Func<Ticket>[] rows = [() => new Ticket { Status = "Open" }, () => new Ticket { Status = "Closed", Name = "kept" },
      () => new Ticket { Status = "Open", Total = 5 }, () => new Ticket { Status = "Open", Tags = ["own"] }];

    var folded = new List<string>();
    foreach (var row in rows) {
      folded.Add(_folded(await replay.RowAsync(row())));
    }

    await Assert.That(replay.Tickets.Stamps).IsEqualTo(1)
      .Because("every value the stamp sets is immutable, so the rows after the first fold the values of the spec built once");
    await Assert.That((replay.Specs, replay.Shared)).IsEqualTo(((1L, 0L), 3L))
      .Because("the first row compiles it; the three after it, in the cohort or not, reuse it with its values");
    await Assert.That(folded).IsEquivalentTo(await _foldedWithoutCacheAsync(_stampTickets, collective, rows))
      .Because("sharing immutable values folds every row exactly as each row building its own spec does");
    await Assert.That(folded[2]).Contains("|15|").Because("a computed setter still reads each row's own state");
  }

  [Test]
  public async Task ACollectiveMixingAnImmutableAndAMutableValue_StillGivesEachRowItsOwnCopyAsync() {
    var collective = _retag(10, "mixed");
    using var replay = new Replay([_retagTickets], [collective]);
    Func<Ticket>[] rows = [() => new Ticket(), () => new Ticket(), () => new Ticket()];

    var tickets = new List<Ticket>();
    foreach (var row in rows) {
      tickets.Add(await replay.RowAsync(row()));
    }

    await Assert.That(replay.Tickets.Retags).IsEqualTo(3)
      .Because("one mutable value is enough to keep isolation: each row in the cohort builds its own spec");
    await Assert.That((replay.Specs, replay.Shared)).IsEqualTo(((1L, 2L), 0L));
    await Assert.That(tickets[1].Tags).IsNotSameReferenceAs(tickets[0].Tags);
    await Assert.That(tickets[2].Tags).IsNotSameReferenceAs(tickets[1].Tags);
    await Assert.That(tickets.Select(_folded)).IsEquivalentTo(await _foldedWithoutCacheAsync(_retagTickets, collective, rows))
      .Because("the rows fold as they do with no cache at all");
  }

  // ===== the bound =====

  [Test]
  public async Task TheCache_KeepsTheMostRecentlyUsed_UpToItsCapacityAsync() {
    using var replay = new Replay(
      [_renameTickets], [_renameAll(10, "a"), _renameAll(20, "b"), _renameAll(30, "c")],
      new CollectiveApplyOptions { ReplaySpecCacheCapacity = 2 });
    var read = (await replay.ReadAsync<Ticket>()).Cast<RenameAll>().ToList();
    var (a, b, c) = (read.Single(e => e.Name == "a"), read.Single(e => e.Name == "b"), read.Single(e => e.Name == "c"));

    object row = new Ticket();
    foreach (var collective in new[] { a, b, a, c, a, b }) {
      row = replay.Applier.ApplyInMemory(typeof(Ticket), row, Guid.CreateVersion7(), collective);
    }

    await Assert.That(replay.Specs).IsEqualTo((4L, 0L))
      .Because("a, b compile; a is reused; c evicts b, the least recently used; a is reused; b compiles again");
    await Assert.That(replay.Shared).IsEqualTo(2L).Because("both reuses of a take its values too: it sets only a string (#3055)");
    await Assert.That(((Ticket)row).Name).IsEqualTo("b");
  }

  [Test]
  public async Task ACapacityOfZero_CompilesEveryFoldAsync() {
    using var replay = new Replay(
      [_renameTickets], [_renameAll(10, "a")], new CollectiveApplyOptions { ReplaySpecCacheCapacity = 0 });

    for (var i = 0; i < 3; i++) {
      await Assert.That((await replay.RowAsync(new Ticket())).Name).IsEqualTo("a");
    }

    await Assert.That(replay.Specs).IsEqualTo((3L, 0L)).Because("a replay that keeps nothing compiles for every row, as before");
    await Assert.That(replay.Tickets.Renames).IsEqualTo(3);
  }

  [Test]
  public async Task TheDefaultCapacity_Is4096Async() {
    await Assert.That(CollectiveApplyOptions.Default.ReplaySpecCacheCapacity).IsEqualTo(4096)
      .Because("enough for a tenant with thousands of collectives for one model, at about 5.5 KB each: 22 MB at most per replay");
  }

  // ===== folds the cache does not serve =====

  [Test]
  public async Task ACollectiveTheReplayDidNotRead_IsFoldedAndCompiledEachTimeAsync() {
    using var replay = new Replay([_renameTickets], []);

    for (var i = 0; i < 2; i++) {
      var row = (Ticket)replay.Applier.ApplyInMemory(typeof(Ticket), new Ticket(), Guid.CreateVersion7(), new RenameAll("direct"));
      await Assert.That(row.Name).IsEqualTo("direct");
    }

    await Assert.That(replay.Specs).IsEqualTo((2L, 0L))
      .Because("an event this replay never read has no id to key it by, so it is compiled as it is folded");
  }

  [Test]
  public async Task AReplayWithNoMetrics_FoldsAsItWould_CountingNothingAsync() {
    using var replay = new Replay([_renameTickets], [_renameAll(10, "a")], withMetrics: false);

    for (var i = 0; i < 3; i++) {
      await Assert.That((await replay.RowAsync(new Ticket { Status = "Closed" })).Name).IsEqualTo("a");
    }

    await Assert.That(replay.Tickets.Renames).IsEqualTo(1)
      .Because("the rename sets only a string, so every row folds the values of the spec built once (#3055); nothing is counted");
    var direct = (Ticket)replay.Applier.ApplyInMemory(typeof(Ticket), new Ticket(), Guid.CreateVersion7(), new RenameAll("direct"));
    await Assert.That(direct.Name).IsEqualTo("direct").Because("an event the replay did not read folds uncounted too");
  }

  // ===== fan-outs =====

  [Test]
  public async Task AFanOut_IsCompiledOnce_ForEveryRowItsKeyReachesAsync() {
    var fanOut = new PerspectiveFanOutEntry(typeof(RenameProjection), typeof(Ticket), typeof(Renamed), "Key", "key",
      static (p, e) => ((RenameProjection)p).Apply((Renamed)e), (Expression<Func<Ticket, object?>>)(t => t.CustomerId)) {
      CreateInMemoryExecutor = static factory => factory.Create<Ticket>(),
    };
    var foreign = (Id: Guid.CreateVersion7(), Sequence: 10L, Make: (Func<IEvent>)(() => new Renamed("from the customer")));
    using var replay = new Replay([], [foreign], fanOuts: [fanOut]);

    var names = new List<string>();
    for (var i = 0; i < 3; i++) {
      var events = await replay.Applier.InterleaveFanOutsAsync(
        typeof(Ticket), [], foreign.Id, new CollectiveReplayStart(TENANT), CancellationToken.None);
      var row = new Ticket { CustomerId = foreign.Id };
      names.Add(((Ticket)replay.Applier.ApplyInMemory(typeof(Ticket), row, Guid.CreateVersion7(), events[0].Payload)).Name);
    }

    await Assert.That(names).IsEquivalentTo(["from the customer", "from the customer", "from the customer"]);
    await Assert.That(replay.Specs).IsEqualTo((1L, 0L)).Because("one foreign event folded into three rows compiles once");
    await Assert.That(replay.Shared).IsEqualTo(2L).Because("the fan-out sets only a string, so the later rows reuse its values (#3055)");
    await Assert.That(replay.Projection.Calls).IsEqualTo(1).Because("so the projection builds its spec once");
  }
}
