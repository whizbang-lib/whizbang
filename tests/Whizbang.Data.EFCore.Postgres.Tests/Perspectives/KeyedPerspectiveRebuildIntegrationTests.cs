// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Rebuild, rewind and exactly-once of keyed perspectives on PostgreSQL (#3013): rebuilding or rewinding a stream deletes
/// its rows and replays it from its start, which reproduces exactly what live application wrote, with one-row and
/// many-row events interleaved; a batch replayed after a crash changes no row twice; a batch under a moved cursor writes
/// nothing.
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#rebuild-and-rewind</docs>
/// <tests>src/Whizbang.Data.EFCore.Postgres/EFCorePostgresKeyedPerspectiveStore.cs</tests>
/// <tests>src/Whizbang.Core/Perspectives/KeyedPerspectiveRunnerBase.cs</tests>
[Category("Integration")]
[Category("KeyedPerspectives")]
[Category("Shard1")]
public class KeyedPerspectiveRebuildIntegrationTests {
  private const string NAME = "Whizbang.Data.EFCore.Postgres.Tests.KeyedAssignments";

  private static readonly Guid _owner = Guid.Parse("0197a000-0000-7000-8000-0000000000b1");
  private static readonly Guid _twin = Guid.Parse("0197a000-0000-7000-8000-0000000000b2");
  private static readonly Guid _other = Guid.Parse("0197a000-0000-7000-8000-0000000000b3");
  private static readonly Guid _item1 = Guid.Parse("0197a000-0000-7000-8000-000000000001");
  private static readonly Guid _item2 = Guid.Parse("0197a000-0000-7000-8000-000000000002");
  private static readonly Guid _item3 = Guid.Parse("0197a000-0000-7000-8000-000000000003");
  private static readonly Guid _level = Guid.Parse("0197a000-0000-7000-8000-000000000010");
  private static readonly Guid _otherLevel = Guid.Parse("0197a000-0000-7000-8000-000000000011");

  private string _databaseName = null!;
  private string _connectionString = null!;
  private long _sequence;
  private readonly Dictionary<Guid, long> _versions = [];
  private readonly InMemoryEventStore _events = new();

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("keyed_rebuild");
    _databaseName = database.Name;
    _connectionString = database.ConnectionString;
    await using var context = _context();
    await context.EnsureWhizbangDatabaseInitializedAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private KeyedPerspectivesDbContext _context() => new(
    new DbContextOptionsBuilder<KeyedPerspectivesDbContext>()
      .UseNpgsql(_connectionString)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private ServiceProvider _services() {
    var services = new ServiceCollection();
    services.AddScoped(_ => _context());
    services.AddSingleton<KeyedAssignments>();
    services.AddSingleton<KeyedLevelCells>();
    services.AddSingleton<KeyedExpiringTags>();
    ModelRegistrationRegistry.InvokeRegistration(services, typeof(KeyedPerspectivesDbContext), new PostgresUpsertStrategy());
    return services.BuildServiceProvider();
  }

  // An event stored on the owner's stream, in stream order, with a commit sequence, as the event store stamps it.
  private async Task<MessageEnvelope<IEvent>> _storeAsync(Guid owner, IEvent payload) {
    var version = _versions[owner] = _versions.GetValueOrDefault(owner) + 1;
    var envelope = new MessageEnvelope<IEvent> {
      MessageId = MessageId.New(),
      Payload = payload,
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Timestamp = DateTimeOffset.UnixEpoch.AddDays(1).AddMinutes(++_sequence),
      }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    envelope.LocalStreamVersion = version;
    envelope.LocalCommitSequence = _sequence;
    await _events.AppendAsync(owner, envelope);
    return envelope;
  }

  private async Task<T> _withRunnerAsync<T>(Func<KeyedAssignmentsRunner, IKeyedPerspectiveStore<KeyedAssignment>, Task<T>> work) {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedAssignment>>();
    return await work(new KeyedAssignmentsRunner(scope.ServiceProvider, _events, store), store);
  }

  private Task<PerspectiveCursorCompletion> _liveAsync(Guid owner, Guid? cursor, params MessageEnvelope<IEvent>[] batch) =>
    _withRunnerAsync((runner, _) => runner.RunWithEventsAsync(owner, NAME, cursor, batch));

  private Task<IReadOnlyList<KeyedAssignment>> _rowsAsync(Guid owner) =>
    _withRunnerAsync((_, store) => store.ListAsync(owner));

  // The interleaved history every rebuild test replays: one-row events, a many-row update and a many-row delete.
  private async Task<MessageEnvelope<IEvent>[]> _historyAsync(Guid owner) => [
    await _storeAsync(owner, new KeyedAssignmentProposed(owner, _item1, _level)),
    await _storeAsync(owner, new KeyedAssignmentProposed(owner, _item2, _level)),
    await _storeAsync(owner, new KeyedAssignmentApproved(owner, _item2)),
    await _storeAsync(owner, new KeyedLevelRemoved(owner, _level)),
    await _storeAsync(owner, new KeyedAssignmentProposed(owner, _item1, _otherLevel)),
    await _storeAsync(owner, new KeyedAssignmentProposed(owner, _item3, _level)),
    await _storeAsync(owner, new KeyedAssignmentsReset(owner, Approved: true)),
    await _storeAsync(owner, new KeyedAssignmentApproved(owner, _item3)),
  ];

  [Test]
  public async Task RebuildingOneStream_ReproducesTheLiveRows_AndLeavesOtherStreamsAloneAsync() {
    var history = await _historyAsync(_owner);
    // Live: three batches, each from the cursor the last one reported.
    var cursor = (await _liveAsync(_owner, null, history[..3])).LastEventId;
    cursor = (await _liveAsync(_owner, cursor, history[3..6])).LastEventId;
    await _liveAsync(_owner, cursor, history[6..]);
    await _liveAsync(_other, null, await _storeAsync(_other, new KeyedAssignmentProposed(_other, _item1, _level)));
    var live = await _rowsAsync(_owner);
    var other = await _rowsAsync(_other);

    var rebuilt = await _withRunnerAsync((runner, _) => runner.RunRebuildAsync(_owner, NAME));

    await Assert.That(live.Select(r => r.ItemId)).IsEquivalentTo(new[] { _item1, _item3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("item-2 was approved, so the reset of approved rows deleted it");
    await Assert.That(await _rowsAsync(_owner)).IsEquivalentTo(live, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(await _rowsAsync(_other)).IsEquivalentTo(other);
    await Assert.That(rebuilt[0].EventsProcessed).IsEqualTo(history.Length);
    await Assert.That(rebuilt[0].LastEventId).IsEqualTo(history[^1].MessageId.Value);
  }

  [Test]
  public async Task ALateEvent_Rewinds_AndTheRowsMatchALiveApplyInStreamOrderAsync() {
    // The twin is applied in stream order, as the rows should end.
    foreach (var envelope in await _historyAsync(_twin)) {
      await _liveAsync(_twin, null, envelope);
    }
    var history = await _historyAsync(_owner);
    // The owner's fourth and fifth events (the many-row update and a one-row event) arrived late: the rows were written without them.
    var cursor = (await _liveAsync(_owner, null, history[..3])).LastEventId;
    await _liveAsync(_owner, cursor, history[5..]);
    var beforeRewind = await _rowsAsync(_owner);

    var completion = await _withRunnerAsync((runner, _) => runner.RewindAndRunAsync(_owner, NAME, history[3].MessageId.Value));

    var expected = (await _rowsAsync(_twin)).Select(r => r with { OwnerId = _owner }).ToList();
    await Assert.That(beforeRewind).IsNotEquivalentTo(expected);
    await Assert.That(await _rowsAsync(_owner)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(completion.LastEventId).IsEqualTo(history[^1].MessageId.Value);
  }

  [Test]
  public async Task ABatchReplayedAfterACrash_ChangesNoRowTwiceAsync() {
    var proposed = await _storeAsync(_owner, new KeyedAssignmentProposed(_owner, _item1, _level));
    var reset = await _storeAsync(_owner, new KeyedAssignmentsReset(_owner, Approved: true));
    var approved = await _storeAsync(_owner, new KeyedAssignmentApproved(_owner, _item1));
    var cursor = (await _liveAsync(_owner, null, proposed)).LastEventId;
    await _liveAsync(_owner, cursor, reset, approved);
    var committed = await _rowsAsync(_owner);

    // The rows committed and the cursor did not: the same batch is claimed again. The reset must not delete item-1, which
    // it did not delete the first time (it was approved later), nor the approval count again.
    await _liveAsync(_owner, cursor, reset, approved);

    await Assert.That(await _rowsAsync(_owner)).IsEquivalentTo(committed, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(committed.Single().Changes).IsEqualTo(2);
    await Assert.That(committed.Single().ProposedLevelId).IsEqualTo(_level);
  }

  [Test]
  public async Task ReadForApplyAsync_ReturnsTheRowAndTheEventThatLastChangedItAsync() {
    var proposed = await _storeAsync(_owner, new KeyedAssignmentProposed(_owner, _item1, _level));
    await _liveAsync(_owner, null, proposed);

    var stored = await _withRunnerAsync((_, store) => store.ReadForApplyAsync(_owner, new KeyedRowKey(_item1)));
    var missing = await _withRunnerAsync((_, store) => store.ReadForApplyAsync(_owner, new KeyedRowKey(_item2)));

    await Assert.That(stored!.Model.ProposedLevelId).IsEqualTo(_level);
    await Assert.That(stored.Metadata!.EventId).IsEqualTo(proposed.MessageId.Value.ToString("D"));
    await Assert.That(stored.Metadata.CommitSequence).IsEqualTo(proposed.LocalCommitSequence);
    await Assert.That(missing).IsNull();
  }

  [Test]
  public async Task ABatchUnderAMovedCursor_WritesNothingAsync() {
    var proposed = await _storeAsync(_owner, new KeyedAssignmentProposed(_owner, _item1, _level));

    // The worker read generation 5; the stream's cursor is at none, so the generation moved on (#2788).
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(_owner, NAME, Generation: 5))) {
      await Assert.That(async () => await _liveAsync(_owner, null, proposed)).Throws<PerspectiveCursorMovedException>();
    }

    await Assert.That(await _rowsAsync(_owner)).IsEmpty();
  }
}
