// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Keyed perspective row-key parts beyond the scalars (#3013): a strongly typed id stored as the Guid it wraps and an
/// enumeration stored as its number, through the generated table, Entity Framework key, store registration, runner and
/// typed lookups, and many-row changes that filter them.
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#model</docs>
/// <tests>src/Whizbang.Data.EFCore.Postgres/EFCorePostgresKeyedPerspectiveStore.cs</tests>
[Category("Integration")]
[Category("KeyedPerspectives")]
[Category("Shard1")]
public class KeyedPerspectiveKeyTypesIntegrationTests {
  private const string NAME = "Whizbang.Data.EFCore.Postgres.Tests.KeyedSeats";
  private const string SEATS = "wh_per_keyed_seat__store";

  private static readonly Guid _owner = Guid.Parse("0197a000-0000-7000-8000-0000000000c1");
  private static readonly Guid _seat1 = Guid.Parse("0197a000-0000-7000-8000-000000000101");
  private static readonly Guid _seat2 = Guid.Parse("0197a000-0000-7000-8000-000000000102");

  private string _databaseName = null!;
  private string _connectionString = null!;
  private long _version;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("keyed_types");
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
    services.AddSingleton<KeyedSeats>();
    ModelRegistrationRegistry.InvokeRegistration(services, typeof(KeyedPerspectivesDbContext), new PostgresUpsertStrategy());
    return services.BuildServiceProvider();
  }

  private MessageEnvelope<IEvent> _envelope(IEvent payload) {
    var envelope = new MessageEnvelope<IEvent> {
      MessageId = MessageId.New(),
      Payload = payload,
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Timestamp = DateTimeOffset.UnixEpoch.AddDays(1).AddMinutes(_version),
      }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    envelope.LocalStreamVersion = ++_version;
    envelope.LocalCommitSequence = _version;
    return envelope;
  }

  private async Task<T> _withStoreAsync<T>(Func<KeyedSeatsRunner, IKeyedPerspectiveStore<KeyedSeat>, IServiceProvider, Task<T>> work) {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedSeat>>();
    return await work(new KeyedSeatsRunner(scope.ServiceProvider, new InMemoryEventStore(), store), store, scope.ServiceProvider);
  }

  private Task<PerspectiveCursorCompletion> _applyAsync(params IEvent[] events) =>
    _withStoreAsync((runner, _, _) => runner.RunWithEventsAsync(_owner, NAME, null, [.. events.Select(_envelope)]));

  private Task<IReadOnlyList<KeyedSeat>> _rowsAsync() => _withStoreAsync((_, store, _) => store.ListAsync(_owner));

  private async Task<string> _columnTypeAsync(string column) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      $"SELECT data_type FROM information_schema.columns WHERE table_name = '{SEATS}' AND column_name = '{column}'", connection);
    return (string)(await command.ExecuteScalarAsync())!;
  }

  [Test]
  public async Task AStronglyTypedIdAndAnEnumPart_AreStoredAsTheirScalars_AndKeyTheRowAsync() {
    await _applyAsync(
      new KeyedSeatUsed(_owner, _seat1, KeyedSlotKind.Morning),
      new KeyedSeatUsed(_owner, _seat1, KeyedSlotKind.Evening),
      new KeyedSeatUsed(_owner, _seat1, KeyedSlotKind.Morning));

    var rows = await _rowsAsync();

    await Assert.That(await _columnTypeAsync("seat_id")).IsEqualTo("uuid");
    await Assert.That(await _columnTypeAsync("kind")).IsEqualTo("integer");
    await Assert.That(rows.Select(r => (r.SeatId, r.Kind, r.Uses))).IsEquivalentTo(
      new[] { (KeyedSeatId.From(_seat1), KeyedSlotKind.Morning, 2), (KeyedSeatId.From(_seat1), KeyedSlotKind.Evening, 1) },
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the rows are keyed and ordered by the id's Guid, then the slot's number");
  }

  [Test]
  public async Task TheTypedLookups_ReadAStronglyTypedIdAndAnEnumPartAsync() {
    await _applyAsync(new KeyedSeatUsed(_owner, _seat2, KeyedSlotKind.Evening));

    var byStore = await _withStoreAsync((_, store, _) => store.GetAsync(_owner, KeyedSeatId.From(_seat2), KeyedSlotKind.Evening));
    var missing = await _withStoreAsync((_, store, _) => store.GetAsync(_owner, KeyedSeatId.From(_seat2), KeyedSlotKind.Morning));
    await using var context = _context();
    var lens = new EFCorePostgresLensQuery<KeyedSeat>(context, SEATS).Scope(QueryScope.Global);
    var byLens = await lens.GetAsync(_owner, KeyedSeatId.From(_seat2), KeyedSlotKind.Evening);
    var listed = await lens.ListAsync(_owner);

    await Assert.That(byStore!.Uses).IsEqualTo(1);
    await Assert.That(missing).IsNull();
    await Assert.That(byLens!.Uses).IsEqualTo(1);
    await Assert.That(listed.Select(r => r.Kind)).IsEquivalentTo(new[] { KeyedSlotKind.Evening });
  }

  [Test]
  public async Task AManyRowChange_FiltersAnEnumPartAndAStronglyTypedIdPartAsync() {
    await _applyAsync(
      new KeyedSeatUsed(_owner, _seat1, KeyedSlotKind.Morning),
      new KeyedSeatUsed(_owner, _seat1, KeyedSlotKind.Evening),
      new KeyedSeatUsed(_owner, _seat2, KeyedSlotKind.Morning),
      new KeyedSeatUsed(_owner, _seat2, KeyedSlotKind.Evening));

    await _applyAsync(new KeyedSlotReleased(_owner, KeyedSlotKind.Evening));
    var afterSlot = await _rowsAsync();
    await _applyAsync(new KeyedSeatReleased(_owner, _seat1));
    var afterSeat = await _rowsAsync();

    await Assert.That(afterSlot.Select(r => r.Kind).Distinct()).IsEquivalentTo(new[] { KeyedSlotKind.Morning });
    await Assert.That(afterSeat.Select(r => r.SeatId)).IsEquivalentTo(new[] { KeyedSeatId.From(_seat2) });
  }
}
