// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A save writes a strongly-typed id as its UUID string only while the gate of every schema it writes into is open, so a
/// context that maps perspectives in two schemas never writes one schema's form into the other's rows (#2518). Driven
/// through the two writers that save what the context tracks: the perspective store's <c>FlushAsync</c> and the upsert's
/// Entity Framework path.
/// </summary>
/// <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/StrongIdDocumentTarget.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePostgresPerspectiveStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/BaseUpsertStrategy.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class StrongIdTrackedSaveFormTests {
  private const string OPEN_TABLE = "wh_per_open_probe";
  private const string HELD_SCHEMA = "strong_id_held";
  private const string HELD_TABLE = "wh_per_held_probe";
  private static readonly DateTime _written = new(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc);

  private string? _databaseName;
  private NpgsqlDataSource? _dataSource;

  public sealed record OpenDocument {
    public TestOrderId OrderId { get; init; }
  }

  public sealed record HeldDocument {
    public TestOrderId OrderId { get; init; }
  }

  private sealed class TwoSchemaContext(DbContextOptions options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<OpenDocument>>(entity => _map(entity, OPEN_TABLE, null));
      modelBuilder.Entity<PerspectiveRow<HeldDocument>>(entity => _map(entity, HELD_TABLE, HELD_SCHEMA));
    }

    private static void _map<TModel>(
        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PerspectiveRow<TModel>> entity, string table,
        string? schema) where TModel : class {
      entity.ToTable(table, schema);
      entity.HasKey(e => e.Id);
      entity.Property(e => e.Id).HasColumnName("id");
      entity.Property(e => e.CreatedAt).HasColumnName("created_at");
      entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
      entity.Property(e => e.Version).HasColumnName("version");
      entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
      entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
      entity.ComplexProperty(e => e.Scope, s => s.ToJson("scope"));
    }
  }

  private sealed class EntityFrameworkOnlyUpsertStrategy : BaseUpsertStrategy {
    protected override bool UsesAtomicUpsert => false;
  }

  [Test]
  public async Task FlushAsync_IntoAnOpenAndAHeldSchema_WritesTheObjectFormIntoBoth_AndAloneTheOpenOneWritesTheUuidStringAsync() {
    var (alone, together, held) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    await using var context = _context();
    var store = new EFCorePostgresPerspectiveStore<OpenDocument>(context, OPEN_TABLE, new EntityFrameworkOnlyUpsertStrategy());

    context.Add(_row(new OpenDocument { OrderId = alone }, alone.Value));
    await store.FlushAsync();
    context.Add(_row(new OpenDocument { OrderId = together }, together.Value));
    context.Add(_row(new HeldDocument { OrderId = held }, held.Value));
    await store.FlushAsync();

    await Assert.That(await _storedAsync(OPEN_TABLE, alone.Value)).Contains($"\"OrderId\": \"{alone.Value}\"")
      .Because("the flush writes into the open schema alone");
    await Assert.That(await _storedAsync(OPEN_TABLE, together.Value)).Contains($"\"OrderId\": {{\"Value\": \"{together.Value}\"}}")
      .Because("the same flush writes into a held schema, so it takes the form every release reads");
    await Assert.That(await _storedAsync($"{HELD_SCHEMA}.{HELD_TABLE}", held.Value))
      .Contains($"\"OrderId\": {{\"Value\": \"{held.Value}\"}}");
  }

  [Test]
  public async Task TheUpsert_SavingAHeldSchemasTrackedRowToo_WritesTheObjectForm_AndAloneTheUuidStringAsync() {
    var (alone, together, held) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    var strategy = new EntityFrameworkOnlyUpsertStrategy();

    await using (var context = _context()) {
      await strategy.UpsertPerspectiveRowAsync(context, OPEN_TABLE, alone.Value, new OpenDocument { OrderId = alone },
        _metadata(), new PerspectiveScope());
    }
    await using (var context = _context()) {
      context.Add(_row(new HeldDocument { OrderId = held }, held.Value));
      await strategy.UpsertPerspectiveRowAsync(context, OPEN_TABLE, together.Value, new OpenDocument { OrderId = together },
        _metadata(), new PerspectiveScope());
    }

    await Assert.That(await _storedAsync(OPEN_TABLE, alone.Value)).Contains($"\"OrderId\": \"{alone.Value}\"");
    await Assert.That(await _storedAsync(OPEN_TABLE, together.Value)).Contains($"\"OrderId\": {{\"Value\": \"{together.Value}\"}}")
      .Because("the upsert's save also writes the held schema's tracked row");
    await Assert.That(await _storedAsync($"{HELD_SCHEMA}.{HELD_TABLE}", held.Value))
      .Contains($"\"OrderId\": {{\"Value\": \"{held.Value}\"}}");
  }

  /// <summary>
  /// The flush reads which schemas it writes into without a change scan of its own, so a row of a held schema whose change
  /// is not detected yet still counts: it is saved by the same flush, and holds the form.
  /// </summary>
  [Test]
  public async Task FlushAsync_ARowOfAHeldSchemaChangedButNotYetDetected_StillHoldsTheFormAsync() {
    var (open, held, changed) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    await using (var seed = _context()) {
      seed.Add(_row(new HeldDocument { OrderId = held }, held.Value));
      await seed.SaveChangesAsync();
    }
    await using var context = _context();
    var store = new EFCorePostgresPerspectiveStore<OpenDocument>(context, OPEN_TABLE, new EntityFrameworkOnlyUpsertStrategy());
    var heldRow = await context.Set<PerspectiveRow<HeldDocument>>().SingleAsync(r => r.Id == held.Value);

    heldRow.Data = new HeldDocument { OrderId = changed };
    context.Add(_row(new OpenDocument { OrderId = open }, open.Value));
    await store.FlushAsync();

    await Assert.That(await _storedAsync(OPEN_TABLE, open.Value)).Contains($"\"OrderId\": {{\"Value\": \"{open.Value}\"}}");
    await Assert.That(await _storedAsync($"{HELD_SCHEMA}.{HELD_TABLE}", held.Value))
      .Contains($"\"OrderId\": {{\"Value\": \"{changed.Value}\"}}").Because("the flush saved the change it had not detected");
  }

  /// <summary>The flush scans the tracked entities for changes once, in its save, not again to name the schemas (#2518).</summary>
  [Test]
  public async Task FlushAsync_ScansForChangesOnceAsync() {
    var id = TestOrderId.New();
    await using var context = _context();
    var store = new EFCorePostgresPerspectiveStore<OpenDocument>(context, OPEN_TABLE, new EntityFrameworkOnlyUpsertStrategy());
    context.Add(_row(new OpenDocument { OrderId = id }, id.Value));
    var scans = 0;
    context.ChangeTracker.DetectedAllChanges += (_, _) => scans++;

    await store.FlushAsync();

    await Assert.That(scans).IsEqualTo(1);
    await Assert.That(context.ChangeTracker.AutoDetectChangesEnabled).IsTrue().Because("the flush restores the setting");
  }

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("strong_id_saved")).Name;
    _dataSource = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
    }.ConnectionString).Build();
    await using var connection = await _dataSource.OpenConnectionAsync();
    const string COLUMNS = "(id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL, scope jsonb NOT NULL, "
      + "created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, version integer NOT NULL)";
    await using var create = new NpgsqlCommand(
      $"CREATE TABLE public.{OPEN_TABLE} {COLUMNS}; CREATE SCHEMA {HELD_SCHEMA}; CREATE TABLE {HELD_SCHEMA}.{HELD_TABLE} {COLUMNS}",
      connection);
    await create.ExecuteNonQueryAsync();
    StrongIdDocumentForms.Open(_databaseName, "public");
    StrongIdDocumentForms.Hold(_databaseName, HELD_SCHEMA);
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_dataSource is not null) {
      await _dataSource.DisposeAsync();
      _dataSource = null;
    }
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
      _databaseName = null;
    }
  }

  private TwoSchemaContext _context() =>
    new(new DbContextOptionsBuilder()
      .UseNpgsql(_dataSource!, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private static PerspectiveMetadata _metadata() =>
    new() { EventType = "Probed", EventId = TestOrderId.New().Value.ToString(), Timestamp = _written };

  private static PerspectiveRow<TModel> _row<TModel>(TModel data, Guid id) where TModel : class =>
    new() {
      Id = id,
      Data = data,
      Metadata = _metadata(),
      Scope = new PerspectiveScope(),
      CreatedAt = _written,
      UpdatedAt = _written,
      Version = 1,
    };

  private async Task<string> _storedAsync(string table, Guid row) {
    await using var connection = await _dataSource!.OpenConnectionAsync();
#pragma warning disable S2077
    await using var select = new NpgsqlCommand($"SELECT data::text FROM {table} WHERE id = @row", connection);
#pragma warning restore S2077
    select.Parameters.AddWithValue(nameof(row), row);
    return (string)(await select.ExecuteScalarAsync())!;
  }

  /// <summary>A context on a provider that is not relational, such as an in-memory store.</summary>
  private sealed class InMemoryTargetContext(DbContextOptions<InMemoryTargetContext> options) : DbContext(options);

  /// <summary>
  /// A context with no relational connection names no database, so a write it makes targets the schema under no
  /// database's name: the UUID string only once that schema's gate is open there, the object form while it is held.
  /// </summary>
  [Test]
  public async Task Of_AContextThatIsNotRelational_TargetsTheSchemaUnderNoDatabaseAsync() {
    var (held, open) = ("in_memory_held_" + Guid.CreateVersion7().ToString("N"), "in_memory_open_" + Guid.CreateVersion7().ToString("N"));
    // Held first, so this process never knows only open schemas because of this test.
    StrongIdDocumentForms.Hold(null, held);
    StrongIdDocumentForms.Open(null, open);
    await using var context = new InMemoryTargetContext(new DbContextOptionsBuilder<InMemoryTargetContext>()
      .UseInMemoryDatabase("strong-id-target-" + Guid.CreateVersion7().ToString("N"))
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    bool writesTo(string schema) {
      using (Whizbang.Data.EFCore.Postgres.Perspectives.StrongIdDocumentTarget.Of(context, schema)) {
        return WhizbangIdDocumentForm.WritesUuidString;
      }
    }

    await Assert.That(writesTo(open)).IsTrue();
    await Assert.That(writesTo(held)).IsFalse();
  }
}
