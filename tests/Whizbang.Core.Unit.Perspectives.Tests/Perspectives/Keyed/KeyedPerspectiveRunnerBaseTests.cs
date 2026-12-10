// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.Keyed;

/// <summary>
/// The keyed runner (#3013): one stream's events applied in stream order, each to the one row its route names or, as one
/// statement, to the rows its change matches; pending one-row writes are flushed before a many-row change runs.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/KeyedPerspectiveRunnerBase.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/KeyedRoute.cs</code-under-test>
public class KeyedPerspectiveRunnerBaseTests {
  private const string NAME = "Tests.AssignmentRules";
  private static readonly Guid _stream = Guid.Parse("0197a000-0000-7000-8000-0000000000aa");
  private static readonly Guid _item1 = Guid.Parse("0197a000-0000-7000-8000-000000000001");
  private static readonly Guid _item2 = Guid.Parse("0197a000-0000-7000-8000-000000000002");
  private static readonly string[] _onlyTheChange = ["begin", "change Update", "commit"];
  private static readonly Guid _level = Guid.Parse("0197a000-0000-7000-8000-000000000010");

  internal sealed record Row {
    public Guid OwnerId { get; init; }
    public Guid ItemId { get; init; }
    public Guid? LevelId { get; init; }
    public int Changes { get; init; }
  }

  internal sealed record Proposed(Guid ItemId, Guid LevelId) : IEvent;
  internal sealed record LevelRemoved(Guid LevelId) : IEvent;
  internal sealed record Ignored : IEvent;

  /// <summary>The perspective's rules, as a generated runner calls them.</summary>
  internal sealed class AssignmentRules {
    public Row Apply(Row current, Proposed e) => current with { LevelId = e.LevelId, Changes = current.Changes + 1 };

    public static RowsChange<Row> Change(LevelRemoved e) =>
      RowsChange.Update<Row>(r => r.LevelId == e.LevelId, s => s.SetProperty(r => r.LevelId, (Guid?)null));
  }

  /// <summary>What the generator emits for the rules above.</summary>
  internal sealed class Runner(IServiceProvider services, IEventStore events, IKeyedPerspectiveStore<Row> store, IPerspectiveApplyCoordinator? coordinator = null)
      : KeyedPerspectiveRunnerBase<AssignmentRules, Row>(services, events, store, [typeof(Proposed), typeof(LevelRemoved)], coordinator) {
    public bool ReturnsNull { get; set; }

    protected override KeyedRoute<Row> Route(AssignmentRules perspective, IEvent eventData) => eventData switch {
      Proposed e => KeyedRoute.One<Row>(new KeyedRowKey(e.ItemId), current => ReturnsNull ? null! : perspective.Apply(current, e)),
      LevelRemoved e => KeyedRoute.Many<Row>(AssignmentRules.Change(e)),
      _ => throw new InvalidOperationException("not routed"),
    };

    protected override Row NewRow(Guid streamId, KeyedRowKey key) => new() { OwnerId = streamId, ItemId = (Guid)key[0] };

    // The key fields as the framework writes them: a row an Apply changed them on is put back.
    protected override Row WithKey(Row row, Guid streamId, KeyedRowKey key) => row with { OwnerId = streamId, ItemId = (Guid)key[0] };
  }

  /// <summary>Records each call in order; holds the rows it was given.</summary>
  internal sealed class RecordingStore : IKeyedPerspectiveStore<Row> {
    public List<string> Log { get; } = [];
    public Dictionary<KeyedRowKey, Row> Rows { get; } = [];
    public Dictionary<KeyedRowKey, string?> Tenants { get; } = [];

    public Task<Row?> GetAsync(Guid streamId, KeyedRowKey key, CancellationToken cancellationToken = default) {
      Log.Add($"get {key}");
      return Task.FromResult(Rows.TryGetValue(key, out var row) ? row : null);
    }

    public Task<IReadOnlyList<Row>> ListAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<Row>>([.. Rows.Values]);

    public Task UpsertAsync(KeyedRowWrite<Row> row, CancellationToken cancellationToken = default) {
      Log.Add($"upsert {row.Key} level={row.Model.LevelId} changes={row.Model.Changes} event={row.Metadata.EventType}");
      Rows[row.Key] = row.Model;
      Tenants[row.Key] = row.Scope.TenantId;
      return Task.CompletedTask;
    }

    public Task<int> ApplyChangeAsync(Guid streamId, RowsChange<Row> change, PerspectiveMetadata metadata, CancellationToken cancellationToken = default) {
      Log.Add($"change {change.Kind}");
      var matches = change.Where.Compile();
      var hit = Rows.Where(r => matches(r.Value)).Select(r => r.Key).ToList();
      foreach (var key in hit) {
        Rows[key] = Rows[key] with { LevelId = null };
      }
      return Task.FromResult(hit.Count);
    }

    public async Task RunInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken cancellationToken = default) {
      Log.Add("begin");
      await work(cancellationToken);
      Log.Add("commit");
    }
  }

  private sealed class CountingCoordinator : IPerspectiveApplyCoordinator {
    public int Acquired { get; private set; }

    public Task<IAsyncDisposable> AcquireAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) {
      Acquired++;
      return Task.FromResult<IAsyncDisposable>(new Released());
    }

    private sealed class Released : IAsyncDisposable {
      public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
  }

  private static ServiceProvider _services() => new ServiceCollection().AddSingleton<AssignmentRules>().BuildServiceProvider();

  private static MessageEnvelope<IEvent> _envelope(IEvent payload, long version, string? tenant = null) {
    var envelope = new MessageEnvelope<IEvent> {
      MessageId = MessageId.New(),
      Payload = payload,
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(version),
        Scope = tenant is null ? null : ScopeDelta.FromPerspectiveScope(new PerspectiveScope { TenantId = tenant }),
      }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    envelope.LocalStreamVersion = version;
    envelope.LocalCommitSequence = version;
    return envelope;
  }

  [Test]
  public async Task RunWithEventsAsync_NoEvents_WritesNothing_AndKeepsTheCursorAsync() {
    await using var services = _services();
    var store = new RecordingStore();
    var cursor = Guid.NewGuid();
    var runner = new Runner(services, new InMemoryEventStore(), store);

    var completion = await runner.RunWithEventsAsync(_stream, NAME, cursor, []);

    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.None);
    await Assert.That(completion.LastEventId).IsEqualTo(cursor);
    await Assert.That(completion.RowChanged).IsFalse();
    await Assert.That(store.Log).IsEmpty();
    var fromStart = await runner.RunWithEventsAsync(_stream, NAME, null, []);
    await Assert.That(fromStart.LastEventId).IsEqualTo(Guid.Empty);
  }

  [Test]
  public async Task RunWithEventsAsync_OneRowEvents_FoldIntoOneWritePerRow_InStreamOrderAsync() {
    await using var services = _services();
    var store = new RecordingStore();
    var coordinator = new CountingCoordinator();
    var runner = new Runner(services, new InMemoryEventStore(), store, coordinator);
    // Handed out of order: the runner applies them by stream version.
    var second = _envelope(new Proposed(_item1, _level), 2);
    var first = _envelope(new Proposed(_item1, Guid.NewGuid()), 1, tenant: "tenant-a");
    var third = _envelope(new Proposed(_item2, _level), 3);

    var completion = await runner.RunWithEventsAsync(_stream, NAME, null, [second, first, third]);

    await Assert.That(store.Log).IsEquivalentTo(new[] {
      "begin",
      $"get ({_item1})",
      $"get ({_item2})",
      $"upsert ({_item1}) level={_level} changes=2 event={PerspectiveRunnerTypeNames.Recorded(typeof(Proposed))}",
      $"upsert ({_item2}) level={_level} changes=1 event={PerspectiveRunnerTypeNames.Recorded(typeof(Proposed))}",
      "commit",
    }, TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("the second event of item-1 starts from the pending row, which is read once and written once");
    await Assert.That(store.Rows[new KeyedRowKey(_item1)]).IsEqualTo(new Row { OwnerId = _stream, ItemId = _item1, LevelId = _level, Changes = 2 });
    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(completion.LastEventId).IsEqualTo(third.MessageId.Value);
    await Assert.That(completion.LastCommitSequence).IsEqualTo(3);
    await Assert.That(completion.EventsProcessed).IsEqualTo(3);
    await Assert.That(completion.RowChanged).IsTrue();
    await Assert.That(completion.PerspectiveType).IsEqualTo(typeof(AssignmentRules));
    await Assert.That(completion.ProcessedEventIds).IsEquivalentTo(
      new[] { first.MessageId.Value, second.MessageId.Value, third.MessageId.Value }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(coordinator.Acquired).IsEqualTo(1);
    await Assert.That(store.Tenants[new KeyedRowKey(_item1)]).IsEqualTo("tenant-a")
      .Because("a row keeps the scope of the event that created it");
    await Assert.That(store.Tenants[new KeyedRowKey(_item2)]).IsNull().Because("an event with no scope writes an empty one");
  }

  [Test]
  public async Task RunWithEventsAsync_AManyRowEvent_FlushesThePendingRowsFirst_ThenALaterEventReadsTheRowBackAsync() {
    await using var services = _services();
    var store = new RecordingStore();
    var runner = new Runner(services, new InMemoryEventStore(), store);
    var recorded = PerspectiveRunnerTypeNames.Recorded(typeof(Proposed));

    await runner.RunWithEventsAsync(_stream, NAME, null, [
      _envelope(new Proposed(_item1, _level), 1),
      _envelope(new LevelRemoved(_level), 2),
      _envelope(new Proposed(_item1, _level), 3),
    ]);

    await Assert.That(store.Log).IsEquivalentTo(new[] {
      "begin",
      $"get ({_item1})",
      $"upsert ({_item1}) level={_level} changes=1 event={recorded}",
      "change Update",
      $"get ({_item1})",
      $"upsert ({_item1}) level={_level} changes=2 event={recorded}",
      "commit",
    }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task RunWithEventsAsync_OnlyAManyRowEvent_ReportsTheRowsChangedAsync() {
    await using var services = _services();
    var store = new RecordingStore();
    var runner = new Runner(services, new InMemoryEventStore(), store);

    var completion = await runner.RunWithEventsAsync(_stream, NAME, null, [_envelope(new LevelRemoved(_level), 1)]);

    await Assert.That(completion.RowChanged).IsTrue();
    await Assert.That(store.Log).IsEquivalentTo(_onlyTheChange, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task RunWithEventsAsync_AnApplyThatReturnsNull_IsRefused_NamingThePerspectiveAsync() {
    await using var services = _services();
    var runner = new Runner(services, new InMemoryEventStore(), new RecordingStore()) { ReturnsNull = true };

    await Assert.That(async () => await runner.RunWithEventsAsync(_stream, NAME, null, [_envelope(new Proposed(_item1, _level), 1)]))
      .Throws<InvalidOperationException>().WithMessageContaining("AssignmentRules");
  }

  [Test]
  public async Task RunAsync_ReadsTheStreamAfterTheCursor_AndAppliesItAsync() {
    await using var services = _services();
    var events = new InMemoryEventStore();
    var first = _envelope(new Proposed(_item1, Guid.NewGuid()), 1);
    var second = _envelope(new Proposed(_item1, _level), 2);
    await events.AppendAsync(_stream, first);
    await events.AppendAsync(_stream, second);
    var store = new RecordingStore();
    var runner = new Runner(services, events, store);

    var completion = await runner.RunAsync(_stream, NAME, first.MessageId.Value);

    await Assert.That(completion.EventsProcessed).IsEqualTo(1).Because("the event the cursor names was applied already");
    await Assert.That(store.Rows[new KeyedRowKey(_item1)].LevelId).IsEqualTo(_level);
  }

  [Test]
  public async Task SelectEvents_KeepsTheTypesThePerspectiveRoutes_InOrderAsync() {
    await using var services = _services();
    var runner = new Runner(services, new InMemoryEventStore(), new RecordingStore());
    var routed = _envelope(new Proposed(_item1, _level), 1);
    var many = _envelope(new LevelRemoved(_level), 3);

    var selected = runner.SelectEvents([routed, _envelope(new Ignored(), 2), many]);

    await Assert.That(selected).IsEquivalentTo(new[] { routed, many }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(runner.PerspectiveType).IsEqualTo(typeof(AssignmentRules));
  }

  [Test]
  public async Task RewindAndRunAsync_IsRefused_NamingThePerspectiveAsync() {
    await using var services = _services();
    var runner = new Runner(services, new InMemoryEventStore(), new RecordingStore());

    await Assert.That(async () => await runner.RewindAndRunAsync(_stream, NAME, Guid.NewGuid()))
      .Throws<NotSupportedException>().WithMessageContaining("AssignmentRules");
  }

  [Test]
  public async Task BootstrapSnapshotAsync_DoesNothingAsync() {
    await using var services = _services();
    var store = new RecordingStore();
    var runner = new Runner(services, new InMemoryEventStore(), store);

    await runner.BootstrapSnapshotAsync(_stream, NAME, Guid.NewGuid());

    await Assert.That(store.Log).IsEmpty();
  }

  [Test]
  public async Task New_WithAMissingDependency_ThrowsAsync() {
    await using var services = _services();
    var events = new InMemoryEventStore();
    var store = new RecordingStore();

    await Assert.That(() => new Runner(null!, events, store)).Throws<ArgumentNullException>();
    await Assert.That(() => new Runner(services, null!, store)).Throws<ArgumentNullException>();
    await Assert.That(() => new Runner(services, events, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new NullTypesRunner(services, events, store)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Route_OneAndMany_RequireWhatTheyCarryAsync() {
    var one = KeyedRoute.One<Row>(new KeyedRowKey(_item1), r => r);
    var many = KeyedRoute.Many<Row>(RowsChange.Delete<Row>(r => true));

    await Assert.That(one.Key).IsEqualTo(new KeyedRowKey(_item1));
    await Assert.That(one.Change).IsNull();
    await Assert.That(many.Key).IsNull();
    await Assert.That(many.Apply).IsNull();
    await Assert.That(many.Change?.Kind).IsEqualTo(RowsChangeKind.Delete);
    await Assert.That(() => KeyedRoute.One<Row>(null!, r => r)).Throws<ArgumentNullException>();
    await Assert.That(() => KeyedRoute.One<Row>(new KeyedRowKey(_item1), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => KeyedRoute.Many<Row>(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Arguments_AreCheckedAsync() {
    await using var services = _services();
    var runner = new Runner(services, new InMemoryEventStore(), new RecordingStore());

    await Assert.That(() => runner.SelectEvents(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await runner.RunWithEventsAsync(_stream, NAME, null, null!)).Throws<ArgumentNullException>();
  }

  private sealed class NullTypesRunner(IServiceProvider services, IEventStore events, IKeyedPerspectiveStore<Row> store)
      : KeyedPerspectiveRunnerBase<AssignmentRules, Row>(services, events, store, null!) {
    protected override KeyedRoute<Row> Route(AssignmentRules perspective, IEvent eventData) => throw new NotSupportedException();
    protected override Row NewRow(Guid streamId, KeyedRowKey key) => throw new NotSupportedException();
    protected override Row WithKey(Row row, Guid streamId, KeyedRowKey key) => throw new NotSupportedException();
  }
}
