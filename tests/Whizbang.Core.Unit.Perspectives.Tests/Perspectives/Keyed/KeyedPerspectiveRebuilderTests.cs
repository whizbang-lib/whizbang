// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using static Whizbang.Core.Tests.Perspectives.Keyed.KeyedPerspectiveRunnerBaseTests;

namespace Whizbang.Core.Tests.Perspectives.Keyed;

/// <summary>
/// The rebuilder with a keyed perspective (#3013): each stream's rows are replaced whole by the keyed runner, in place,
/// never through a shadow table or the set-based batch, which write one row per stream.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRebuilder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/IKeyedPerspectiveRunner.cs</code-under-test>
[Category("Unit")]
[Category("Perspectives")]
public class KeyedPerspectiveRebuilderTests {
  private static readonly string[] _beginThenDelete = ["begin", "delete stream"];
  private const string NAME = "Tests.AssignmentRules";
  private static readonly Guid _stream = Guid.Parse("0197a000-0000-7000-8000-0000000000aa");
  private static readonly Guid _item = Guid.Parse("0197a000-0000-7000-8000-000000000001");
  private static readonly Guid _level = Guid.Parse("0197a000-0000-7000-8000-000000000010");

  [Test]
  public async Task BlueGreen_OfAKeyedPerspective_RebuildsInPlace_StreamByStreamAsync() {
    var swapper = new UnusedSwapper();
    var store = new RecordingStore();
    var rebuilder = await _rebuilderAsync(store, swapper);

    var result = await rebuilder.RebuildBlueGreenAsync(NAME);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(result.StreamsProcessed).IsEqualTo(1);
    await Assert.That(swapper.Used).IsFalse().Because("a keyed stream's rows are replaced in place, never through a shadow table");
    await Assert.That(store.Log[0..2]).IsEquivalentTo(_beginThenDelete, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stream's rows are replaced by the keyed runner, not written through the set-based batch");
    await Assert.That(store.Rows[new KeyedRowKey(_item)].Changes).IsEqualTo(1);
  }

  [Test]
  public async Task InPlaceAndSelectedStreams_OfAKeyedPerspective_ReplaceTheStreamsRowsAsync() {
    var store = new RecordingStore();
    var rebuilder = await _rebuilderAsync(store, swapper: null);
    store.Rows[new KeyedRowKey(Guid.NewGuid())] = new Row { OwnerId = _stream };

    var inPlace = await rebuilder.RebuildInPlaceAsync(NAME);
    var selected = await rebuilder.RebuildStreamsAsync(NAME, [_stream]);

    await Assert.That(inPlace.Success).IsTrue().Because(inPlace.Error ?? "");
    await Assert.That(selected.Success).IsTrue().Because(selected.Error ?? "");
    await Assert.That(store.Rows.Keys).IsEquivalentTo(new[] { new KeyedRowKey(_item) })
      .Because("a row the stream's events no longer produce is gone after the rebuild");
    await Assert.That(store.Log.Count(l => l == "delete stream")).IsEqualTo(2);
  }

  private static async Task<PerspectiveRebuilder> _rebuilderAsync(RecordingStore store, IPerspectiveTableSwapper? swapper) {
    var events = new InMemoryEventStore();
    var envelope = new MessageEnvelope<IEvent> {
      MessageId = MessageId.New(),
      Payload = new Proposed(_item, _level),
      Hops = [new MessageHop { Type = HopType.Current, ServiceInstance = ServiceInstanceInfo.Unknown, Timestamp = DateTimeOffset.UnixEpoch }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    envelope.LocalStreamVersion = 1;
    envelope.LocalCommitSequence = 1;
    await events.AppendAsync(_stream, envelope);

    var services = new ServiceCollection();
    services.AddSingleton<AssignmentRules>();
    services.AddSingleton<IEventStore>(events);
    services.AddSingleton<IKeyedPerspectiveStore<Row>>(store);
    services.AddSingleton<IPerspectiveRunnerRegistry, Registry>();
    services.AddSingleton<IEventStoreQuery>(new ListEventStoreQuery([new EventStoreRecord {
      Id = envelope.MessageId.Value,
      StreamId = _stream,
      AggregateId = _stream,
      AggregateType = "Test",
      Version = 1,
      EventType = "Proposed",
      EventData = System.Text.Json.JsonElement.Parse("{}"),
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
      CreatedAt = DateTime.UnixEpoch,
      CommitSequence = 1,
    }]));
    // A host whose driver writes set-based batches: a keyed perspective must not be written through it.
    services.AddSingleton<IPerspectiveWriteSink, UnusedSink>();
    if (swapper is not null) {
      services.AddSingleton(swapper);
    }
    var provider = services.BuildServiceProvider();
    return new PerspectiveRebuilder(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);
  }

  private sealed class Registry : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) =>
      new Runner(serviceProvider, serviceProvider.GetRequiredService<IEventStore>(), serviceProvider.GetRequiredService<IKeyedPerspectiveStore<Row>>());

    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [new PerspectiveRegistrationInfo(NAME, "Tests.AssignmentRules", "Tests.Row", [])];

    public IReadOnlyList<Type> GetEventTypes() => [];

    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private sealed class ListEventStoreQuery(List<EventStoreRecord> records) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => records.AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query.Where(e => e.StreamId == streamId);
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query.Where(e => e.EventType == eventType);
  }

  private sealed class UnusedSink : IPerspectiveWriteSink {
    public Task<IReadOnlyList<PerspectiveWriteOutcome>> WriteAsync(
        IReadOnlyList<PendingPerspectiveWrite> writes, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException("a keyed stream is never written through the set-based batch");
  }

  private sealed class UnusedSwapper : IPerspectiveTableSwapper {
    public bool Used { get; private set; }

    public Task<string?> FindTableAsync(string modelTypeName, CancellationToken cancellationToken) => _used<string?>();
    public Task<string> CreateShadowAsync(string liveTable, CancellationToken cancellationToken) => _used<string>();
    public Task DeleteRowsAsync(string table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => _used<bool>();

    public Task<string?> SwapAsync(PerspectiveTableSwap swap, Func<CancellationToken, Task> underWriteLock, CancellationToken cancellationToken) =>
      _used<string?>();

    public Task DropAsync(string table, CancellationToken cancellationToken) => _used<bool>();

    private Task<T> _used<T>() {
      Used = true;
      return Task.FromException<T>(new InvalidOperationException("a keyed perspective rebuilds in place"));
    }
  }
}
