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
/// Keyed perspectives on PostgreSQL (#3013), through the generated table, EF Core key, keyed store registration, runners
/// and typed lookups: a one-row route creates or updates exactly one row; a many-row route is one statement limited to
/// the event's stream; a batch applies in stream order, flushing its one-row writes before a many-row change.
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives</docs>
/// <tests>src/Whizbang.Data.EFCore.Postgres/EFCorePostgresKeyedPerspectiveStore.cs</tests>
/// <tests>src/Whizbang.Core/Perspectives/KeyedPerspectiveRunnerBase.cs</tests>
[Category("Integration")]
[Category("KeyedPerspectives")]
[Category("Shard1")]
public class KeyedPerspectiveIntegrationTests {
  private const string ASSIGNMENTS = "wh_per_keyed_assignment__store";
  private const string NAME = "Whizbang.Data.EFCore.Postgres.Tests.KeyedAssignments";

  private static readonly Guid _owner = Guid.Parse("0197a000-0000-7000-8000-0000000000a1");
  private static readonly Guid _otherOwner = Guid.Parse("0197a000-0000-7000-8000-0000000000a2");
  private static readonly Guid _item1 = Guid.Parse("0197a000-0000-7000-8000-000000000001");
  private static readonly Guid _item2 = Guid.Parse("0197a000-0000-7000-8000-000000000002");
  private static readonly Guid _level = Guid.Parse("0197a000-0000-7000-8000-000000000010");
  private static readonly Guid _otherLevel = Guid.Parse("0197a000-0000-7000-8000-000000000011");
  private static readonly Guid _criterion = Guid.Parse("0197a000-0000-7000-8000-000000000020");

  static KeyedPerspectiveIntegrationTests() {
    // The keyed runner registers no row time to live; this model's rows expire so the upsert's expiry is exercised.
    PerspectiveTtlRegistry.Register(typeof(KeyedExpiringTag), 3600);
  }

  private string _databaseName = null!;
  private string _connectionString = null!;
  private long _version;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("keyed_persp");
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

  /// <summary>The services an application's AddWhizbang builds for the context: the generated keyed store registrations.</summary>
  private ServiceProvider _services() {
    var services = new ServiceCollection();
    services.AddScoped(_ => _context());
    services.AddSingleton<KeyedAssignments>();
    services.AddSingleton<KeyedLevelCells>();
    services.AddSingleton<KeyedExpiringTags>();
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
      LocalStreamVersion = ++_version
    };
    return envelope;
  }

  private async Task<PerspectiveCursorCompletion> _applyAsync(Guid owner, params IEvent[] events) {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var runner = new KeyedAssignmentsRunner(
      scope.ServiceProvider, new InMemoryEventStore(), scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedAssignment>>());
    return await runner.RunWithEventsAsync(owner, NAME, null, [.. events.Select(_envelope)]);
  }

  private async Task<IReadOnlyList<KeyedAssignment>> _rowsAsync(Guid owner) {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    return await scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedAssignment>>().ListAsync(owner);
  }

  private async Task<long> _scalarAsync(string sql) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  [Test]
  public async Task TheTable_IsKeyedByTheStreamThenTheRowKeyPartsAsync() {
    var key = await _scalarAsync("""
      SELECT count(*) FROM pg_constraint
      WHERE conrelid = 'wh_per_keyed_level_cell__store'::regclass AND contype = 'p'
        AND pg_get_constraintdef(oid) = 'PRIMARY KEY (id, level_id, criterion_id)'
      """);

    await Assert.That(key).IsEqualTo(1);
  }

  [Test]
  public async Task ARouteOneEvent_CreatesThenUpdatesExactlyOneRowAsync() {
    await _applyAsync(_owner, new KeyedAssignmentProposed(Guid.Empty, _item1, _level));
    await _applyAsync(_owner, new KeyedAssignmentApproved(Guid.Empty, _item1));

    var rows = await _rowsAsync(_owner);
    await Assert.That(rows).IsEquivalentTo([
      new KeyedAssignment { OwnerId = _owner, ItemId = _item1, ProposedLevelId = _level, IsApproved = true, Changes = 2 },
    ]);
    await Assert.That(await _scalarAsync($"SELECT version FROM {ASSIGNMENTS}")).IsEqualTo(2)
      .Because("the second event updated the row the first created");
  }

  [Test]
  public async Task ARouteManyUpdate_ChangesTheMatchingRowsOfItsStreamOnlyAsync() {
    await _applyAsync(_owner, new KeyedAssignmentProposed(Guid.Empty, _item1, _level), new KeyedAssignmentProposed(Guid.Empty, _item2, _otherLevel));
    await _applyAsync(_otherOwner, new KeyedAssignmentProposed(Guid.Empty, _item1, _level));

    var completion = await _applyAsync(_owner, new KeyedLevelRemoved(Guid.Empty, _level));

    await Assert.That(completion.RowChanged).IsTrue();
    var mine = await _rowsAsync(_owner);
    await Assert.That(mine.Single(r => r.ItemId == _item1).ProposedLevelId).IsNull();
    await Assert.That(mine.Single(r => r.ItemId == _item2).ProposedLevelId).IsEqualTo(_otherLevel)
      .Because("the predicate narrows the stream's rows");
    await Assert.That((await _rowsAsync(_otherOwner)).Single().ProposedLevelId).IsEqualTo(_level)
      .Because("the statement is limited to the event's stream");
  }

  [Test]
  public async Task ARouteManyDelete_RemovesTheMatchingRowsOfItsStreamOnlyAsync() {
    await _applyAsync(_owner, new KeyedAssignmentProposed(Guid.Empty, _item1, _level), new KeyedAssignmentProposed(Guid.Empty, _item2, _level),
      new KeyedAssignmentApproved(Guid.Empty, _item2));
    await _applyAsync(_otherOwner, new KeyedAssignmentProposed(Guid.Empty, _item1, _level));

    await _applyAsync(_owner, new KeyedAssignmentsReset(Guid.Empty, Approved: false));

    await Assert.That((await _rowsAsync(_owner)).Select(r => r.ItemId)).IsEquivalentTo([_item2]);
    await Assert.That(await _rowsAsync(_otherOwner)).Count().IsEqualTo(1);
  }

  [Test]
  public async Task OneRowThenManyRowThenOneRow_InOneBatch_ApplyInStreamOrderAsync() {
    var completion = await _applyAsync(_owner,
      new KeyedAssignmentProposed(Guid.Empty, _item1, _level),
      new KeyedLevelRemoved(Guid.Empty, _level),
      new KeyedAssignmentProposed(Guid.Empty, _item2, _level),
      new KeyedAssignmentApproved(Guid.Empty, _item1));

    var rows = await _rowsAsync(_owner);
    await Assert.That(rows.Single(r => r.ItemId == _item1)).IsEqualTo(
      new KeyedAssignment { OwnerId = _owner, ItemId = _item1, ProposedLevelId = null, IsApproved = true, Changes = 2 })
      .Because("the removal saw item-1's pending proposal, and the approval read the row back after the removal");
    await Assert.That(rows.Single(r => r.ItemId == _item2).ProposedLevelId).IsEqualTo(_level)
      .Because("item-2 was proposed after the removal");
    await Assert.That(completion.EventsProcessed).IsEqualTo(4);
  }

  [Test]
  public async Task ABatchThatFails_WritesNoneOfItsRowsAsync() {
    await Assert.That(async () => await _applyAsync(_owner,
        new KeyedAssignmentProposed(Guid.Empty, _item1, _level),
        new KeyedLevelRemoved(Guid.Empty, _otherLevel),
        new KeyedAssignmentRefused(Guid.Empty, _item1)))
      .Throws<InvalidOperationException>();

    await Assert.That(await _rowsAsync(_owner)).IsEmpty().Because("the batch's writes are one transaction");
  }

  [Test]
  public async Task ABatchInTheCallersTransaction_JoinsItAsync() {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<KeyedPerspectivesDbContext>();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedAssignment>>();
    var runner = new KeyedAssignmentsRunner(scope.ServiceProvider, new InMemoryEventStore(), store);

    await using (var transaction = await context.Database.BeginTransactionAsync()) {
      await runner.RunWithEventsAsync(_owner, NAME, null, [_envelope(new KeyedAssignmentProposed(Guid.Empty, _item1, _level))]);
      await transaction.RollbackAsync();
    }

    await Assert.That(await _rowsAsync(_owner)).IsEmpty().Because("the caller rolled its transaction back");
  }

  [Test]
  public async Task ATwoPartKey_IsReadBackByTheFullKeyAsync() {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedLevelCell>>();
    var runner = new KeyedLevelCellsRunner(scope.ServiceProvider, new InMemoryEventStore(), store);

    await runner.RunWithEventsAsync(_owner, "cells", null, [
      _envelope(new KeyedCellWritten(Guid.Empty, _level, _criterion, "first")),
      _envelope(new KeyedCellWritten(Guid.Empty, _otherLevel, _criterion, "other")),
      _envelope(new KeyedCellWritten(Guid.Empty, _level, _criterion, "second")),
    ]);

    await Assert.That(await store.GetAsync(_owner, _level, _criterion))
      .IsEqualTo(new KeyedLevelCell { OwnerId = _owner, LevelId = _level, CriterionId = _criterion, Content = "second" });
    await Assert.That(await store.GetAsync(_otherOwner, _level, _criterion)).IsNull();
    await Assert.That(await store.ListAsync(_owner)).Count().IsEqualTo(2);
  }

  [Test]
  public async Task TheTypedLookups_ReadByStreamAndByFullKeyAsync() {
    await _applyAsync(_owner, new KeyedAssignmentProposed(Guid.Empty, _item2, _level), new KeyedAssignmentProposed(Guid.Empty, _item1, _otherLevel));
    await _applyAsync(_otherOwner, new KeyedAssignmentProposed(Guid.Empty, _item1, _level));
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedAssignment>>();
    await using var context = _context();
    var lens = new EFCorePostgresLensQuery<KeyedAssignment>(context, ASSIGNMENTS).Scope(QueryScope.Global);

    await Assert.That((await store.GetAsync(_owner, _item1))!.ProposedLevelId).IsEqualTo(_otherLevel);
    await Assert.That(await store.GetAsync(_owner, Guid.NewGuid())).IsNull();
    await Assert.That((await store.ListAsync(_owner)).Select(r => r.ItemId))
      .IsEquivalentTo([_item1, _item2], TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("listed in key order");
    await Assert.That((await lens.GetAsync(_owner, _item1))!.ProposedLevelId).IsEqualTo(_otherLevel);
    await Assert.That(await lens.GetAsync(_owner, Guid.NewGuid())).IsNull();
    await Assert.That((await lens.ListAsync(_owner)).Select(r => r.ItemId)).IsEquivalentTo([_item1, _item2]);
    await Assert.That(await store.ListAsync(Guid.NewGuid())).IsEmpty();
  }

  [Test]
  public async Task ARowOfAModelWithARowTimeToLive_IsWrittenWithItsExpiryAsync() {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedExpiringTag>>();
    var runner = new KeyedExpiringTagsRunner(scope.ServiceProvider, new InMemoryEventStore(), store);

    await runner.RunWithEventsAsync(_owner, "tags", null, [_envelope(new KeyedTagUsed(Guid.Empty, "a")), _envelope(new KeyedTagUsed(Guid.Empty, "a"))]);

    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_per_keyed_expiring_tag__store WHERE expires_at IS NOT NULL")).IsEqualTo(1);
    await Assert.That((await store.GetAsync(_owner, "a"))!.Name).IsEqualTo("a");
  }

  [Test]
  public async Task GetAsync_WithTheWrongNumberOfParts_IsRefusedAsync() {
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedLevelCell>>();

    await Assert.That(async () => await store.GetAsync(_owner, new KeyedRowKey(_level))).Throws<ArgumentException>();
    await Assert.That(async () => await store.GetAsync(_owner, null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.UpsertAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.ApplyChangeAsync(_owner, null!, new PerspectiveMetadata())).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.ApplyChangeAsync(_owner, RowsChange.Delete<KeyedLevelCell>(r => true), null!))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await store.RunInTransactionAsync(_owner, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task New_RefusesWhatItCannotWriteWithAsync() {
    await using var context = _context();

    await Assert.That(() => new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(null!, ASSIGNMENTS, ["item_id"]))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(context, " ", ["item_id"]))
      .Throws<ArgumentException>();
    await Assert.That(() => new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(context, ASSIGNMENTS, null!))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(context, ASSIGNMENTS, []))
      .Throws<ArgumentException>();
    await Assert.That(() => new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(context, ASSIGNMENTS, ["item_id"], null, [typeof(Guid), typeof(Guid)]))
      .Throws<ArgumentException>().Because("a key type names one entry per column");
    await Assert.That(() => new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(context, ASSIGNMENTS, ["item_id"], null, null, [null, null]))
      .Throws<ArgumentException>().Because("a conversion names one entry per column");
    var store = new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(context, ASSIGNMENTS, ["item_id"]);
    await Assert.That(await store.ListAsync(_owner)).IsEmpty().Because("with no strategy given, the Postgres one prepares its rows");
  }

  [Test]
  public async Task ARouteManyChange_WithANullValueInItsPredicate_BindsItAsNullAsync() {
    await _applyAsync(_owner, new KeyedAssignmentProposed(Guid.Empty, _item1, _level));
    await using var services = _services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IKeyedPerspectiveStore<KeyedAssignment>>();
    int? cap = null;

    // An equality with null compiles to IS NULL; an ordering comparison binds the null as a parameter.
    var changed = await store.ApplyChangeAsync(_owner,
      RowsChange.Delete<KeyedAssignment>(r => r.Changes < cap), new PerspectiveMetadata { EventId = Guid.NewGuid().ToString("D") });

    await Assert.That(changed).IsEqualTo(0).Because("an ordering comparison with a null parameter matches no row, as in C#");
    await Assert.That(await _rowsAsync(_owner)).Count().IsEqualTo(1);
  }

  [Test]
  public async Task UpsertAsync_OnAProviderOtherThanNpgsql_IsRefusedAsync() {
    var options = new DbContextOptionsBuilder<InMemoryKeyedContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    await using var context = new InMemoryKeyedContext(options);
    var store = new EFCorePostgresKeyedPerspectiveStore<KeyedAssignment>(context, ASSIGNMENTS, ["item_id"], new PostgresUpsertStrategy());
    var row = new KeyedRowWrite<KeyedAssignment>(
      _owner, new KeyedRowKey(_item1), new KeyedAssignment { OwnerId = _owner, ItemId = _item1 }, new PerspectiveScope(), new PerspectiveMetadata());

    Exception? refused = null;
    try {
      await store.UpsertAsync(row);
    } catch (InvalidOperationException ex) {
      refused = ex;
    }

    await Assert.That(refused?.ToString()).Contains("PostgreSQL atomic upsert");
  }

  /// <summary>A context on a provider other than Npgsql, mapping only the keyed rows.</summary>
  private sealed class InMemoryKeyedContext(DbContextOptions<InMemoryKeyedContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<KeyedAssignment>>(entity => {
        entity.ToTable(ASSIGNMENTS);
        entity.HasKey(e => e.Id);
        entity.OwnsOne(e => e.Data, data => data.WithOwner());
        entity.OwnsOne(e => e.Metadata, metadata => metadata.WithOwner());
        entity.OwnsOne(e => e.Scope, scope => {
          scope.WithOwner();
          scope.Ignore(p => p.Extensions);
          scope.Ignore(p => p.AllowedPrincipals);
        });
      });
    }
  }
}
