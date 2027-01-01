// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A strongly-typed id outside a perspective document is a <c>uuid</c> column named after its property (#2518). A table
/// an earlier release created holds the id in the column Entity Framework gave the complex id's <c>Value</c>,
/// <c>&lt;column&gt;_Value</c>; <c>migrations add</c> scaffolds the move as a rename, so the values stay.
/// </summary>
/// <docs>fundamentals/identity/whizbang-ids#strong-id-columns</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/WhizbangIdTypeMapping.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/WhizbangIdConvention.cs</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class WhizbangIdEntityColumnTests {
  private const string TABLE = "shipments";
  private static readonly StoreObjectIdentifier _table = StoreObjectIdentifier.Table(TABLE, null);

  private string? _databaseName;
  private string _connectionString = string.Empty;

  public sealed class Depot {
    public string City { get; set; } = string.Empty;
    public TestOrderId DepotId { get; set; }
  }

  public sealed class Shipment {
    public Guid Id { get; set; }
    public Depot Depot { get; set; } = new();
    public TestOrderId OrderId { get; set; }
    public TestOrderId? ParentId { get; set; }
    public TestOrderId Converted { get; set; }
  }

  public sealed class Route {
    public TestOrderId From { get; set; }
    public TestOrderId FromHub { get; set; }
  }

  public sealed class Leg {
    public Guid Id { get; set; }
    public Route Route { get; set; } = new();
  }

  /// <summary>Two ids of the same shape whose names sort in a different order than their columns' old names do.</summary>
  private sealed class EarlierLegContext(DbContextOptions<EarlierLegContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<Leg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route, r => {
          r.ComplexProperty(x => x.From);
          r.ComplexProperty(x => x.FromHub);
        });
      });
  }

  private sealed class CurrentLegContext(DbContextOptions<CurrentLegContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<Leg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
      });
  }

  private sealed class ConventionLegContext(DbContextOptions<ConventionLegContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<Leg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
      });
      WhizbangIdConvention.Apply(modelBuilder, this);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      WhizbangIdConvention.Configure(optionsBuilder);
  }

  public sealed class RequiredFromRoute {
    public TestOrderId From { get; set; }
    public TestOrderId? FromHub { get; set; }
  }

  public sealed class OptionalFromRoute {
    public TestOrderId? From { get; set; }
    public TestOrderId FromHub { get; set; }
  }

  public sealed class RequiredFromLeg {
    public Guid Id { get; set; }
    public RequiredFromRoute Route { get; set; } = new();
  }

  public sealed class OptionalFromLeg {
    public Guid Id { get; set; }
    public OptionalFromRoute Route { get; set; } = new();
  }

  /// <summary>An earlier model whose required id became optional and the other way round.</summary>
  private sealed class EarlierRequiredFromContext(DbContextOptions<EarlierRequiredFromContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<RequiredFromLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route, r => {
          r.ComplexProperty(x => x.From);
          r.ComplexProperty(x => x.FromHub);
        });
      });
  }

  private sealed class CurrentOptionalFromContext(DbContextOptions<CurrentOptionalFromContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<OptionalFromLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
      });
  }

  public sealed class TaRoute {
    public TestOrderId Ta { get; set; }
  }

  public sealed class TaToRoute {
    public TestOrderId Ta { get; set; }
    public TestOrderId To { get; set; }
  }

  public sealed class ToRoute {
    public TestOrderId To { get; set; }
  }

  public sealed class TaLeg {
    public Guid Id { get; set; }
    public TaRoute Route { get; set; } = new();
  }

  public sealed class TaToLeg {
    public Guid Id { get; set; }
    public TaToRoute Route { get; set; } = new();
  }

  public sealed class ToLeg {
    public Guid Id { get; set; }
    public ToRoute Route { get; set; } = new();
  }

  /// <summary>An earlier model with one id, <c>Ta</c>, as a complex type.</summary>
  private sealed class EarlierTaContext(DbContextOptions<EarlierTaContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<TaLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route, r => r.ComplexProperty(x => x.Ta));
      });
  }

  /// <summary>The current model: <c>Ta</c> as before, and a new id of the same type, <c>To</c>.</summary>
  private sealed class CurrentTaToContext(DbContextOptions<CurrentTaToContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<TaToLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
      });
  }

  private sealed class ConventionTaToContext(DbContextOptions<ConventionTaToContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<TaToLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
      });
      WhizbangIdConvention.Apply(modelBuilder, this);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      WhizbangIdConvention.Configure(optionsBuilder);
  }

  /// <summary>The current model with <c>Ta</c> gone and <c>To</c> in its place: <c>Route_Ta_Value</c> has no <c>Route_Ta</c>.</summary>
  private sealed class CurrentToContext(DbContextOptions<CurrentToContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<ToLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
      });
  }

  public sealed class AbRoute {
    public TestOrderId A { get; set; }
    public TestOrderId B { get; set; }
  }

  public sealed class AcRoute {
    public TestOrderId A { get; set; }
    public TestOrderId C { get; set; }
  }

  public sealed class AbLeg {
    public Guid Id { get; set; }
    public AbRoute Route { get; set; } = new();
  }

  public sealed class AcLeg {
    public Guid Id { get; set; }
    public AcRoute Route { get; set; } = new();
  }

  /// <summary>#2717: an earlier model whose id <c>B</c> is in a column the application named, <c>b_ref</c>.</summary>
  private sealed class EarlierNamedColumnContext(DbContextOptions<EarlierNamedColumnContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<AbLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route, r => {
          r.ComplexProperty(x => x.A);
          r.ComplexProperty(x => x.B, b => b.Property(x => x.Value).HasColumnName("b_ref"));
        });
      });
  }

  /// <summary>The current model: <c>B</c> gone, and a new id of the same type, <c>C</c>.</summary>
  private sealed class CurrentAcContext(DbContextOptions<CurrentAcContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<AcLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
      });
  }

  /// <summary><c>To</c> kept in <c>Ta</c>'s column, as the refusal says to do for a member that was renamed.</summary>
  private sealed class CurrentToInTasColumnContext(DbContextOptions<CurrentToInTasColumnContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<ToLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route, r => r.Property(x => x.To).HasColumnName("Route_Ta_Value"));
      });
  }

  /// <summary>A value object stored as a strongly-typed id was, <c>{ Guid Value }</c>, that is not one.</summary>
  public sealed class Marker {
    public Guid Value { get; set; }
  }

  public sealed class MarkedRoute {
    public Marker Ta { get; set; } = new();
  }

  public sealed class MarkedLeg {
    public Guid Id { get; set; }
    public MarkedRoute Route { get; set; } = new();
  }

  private sealed class MarkedContext(DbContextOptions<MarkedContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<MarkedLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route, r => r.ComplexProperty(x => x.Ta));
      });
  }

  public sealed class Note {
    public string Text { get; set; } = string.Empty;
  }

  public sealed class NotedLeg {
    public Guid Id { get; set; }
    public TaRoute Route { get; set; } = new();
    public Note Note { get; set; } = new();
  }

  /// <summary>The current model: <c>Ta</c>, and a new document column, which maps no property of its own.</summary>
  private sealed class CurrentTaAndDocumentContext(DbContextOptions<CurrentTaAndDocumentContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<NotedLeg>(e => {
        e.ToTable("legs");
        e.ComplexProperty(x => x.Route);
        e.ComplexProperty(x => x.Note, n => n.ToJson("note"));
      });
  }

  public class Parcel {
    public Guid Id { get; set; }
  }

  public sealed class AirParcel : Parcel {
    public TaRoute Route { get; set; } = new();
  }

  public sealed class SeaParcel : Parcel {
    public TaRoute Route { get; set; } = new();
  }

  /// <summary>Two entity types in one table, each with its own <c>Route.Ta</c> in a column the application named.</summary>
  private sealed class EarlierParcelContext(DbContextOptions<EarlierParcelContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<Parcel>().ToTable("parcels");
      modelBuilder.Entity<AirParcel>().ComplexProperty(x => x.Route, r => r.ComplexProperty(x => x.Ta, t => t.Property(x => x.Value).HasColumnName("air_ref")));
      modelBuilder.Entity<SeaParcel>().ComplexProperty(x => x.Route, r => r.ComplexProperty(x => x.Ta, t => t.Property(x => x.Value).HasColumnName("sea_ref")));
    }
  }

  private sealed class CurrentParcelContext(DbContextOptions<CurrentParcelContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<Parcel>().ToTable("parcels");
      modelBuilder.Entity<AirParcel>().ComplexProperty(x => x.Route, r => r.Property(x => x.Ta).HasColumnName("sea_id"));
      modelBuilder.Entity<SeaParcel>().ComplexProperty(x => x.Route, r => r.Property(x => x.Ta).HasColumnName("air_id"));
    }
  }

  /// <summary>A value object with a <c>Value</c> member that is not a strongly-typed id.</summary>
  public sealed class Money {
    public decimal Value { get; set; }
    public string Currency { get; set; } = string.Empty;
  }

  public sealed class PricedItem {
    public Guid Id { get; set; }
    public Money Price { get; set; } = new();
  }

  public sealed class CostedItem {
    public Guid Id { get; set; }
    public Money Cost { get; set; } = new();
  }

  private sealed class PriceContext(DbContextOptions<PriceContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PricedItem>(e => {
        e.ToTable("items");
        e.ComplexProperty(x => x.Price);
      });
  }

  /// <summary><c>Price</c> renamed to <c>Cost</c>: Entity Framework scaffolds the columns' renames.</summary>
  private sealed class CostContext(DbContextOptions<CostContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<CostedItem>(e => {
        e.ToTable("items");
        e.ComplexProperty(x => x.Cost);
      });
  }

  /// <summary>An entity whose own columns end in <c>_Value</c>: one held by a property named <c>Value</c>, one by another.</summary>
  public sealed class Tally {
    public Guid Id { get; set; }
    public decimal Value { get; set; }
    public decimal Total { get; set; }
  }

  /// <summary>The tally as an earlier model named its columns.</summary>
  private sealed class EarlierTallyContext(DbContextOptions<EarlierTallyContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<Tally>(e => {
        e.ToTable("tallies");
        e.Property(x => x.Value).HasColumnName("Count_Value");
        e.Property(x => x.Total).HasColumnName("Total_Value");
      });
  }

  /// <summary>The tally with both columns renamed.</summary>
  private sealed class CurrentTallyContext(DbContextOptions<CurrentTallyContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<Tally>(e => {
        e.ToTable("tallies");
        e.Property(x => x.Value).HasColumnName("Amount");
        e.Property(x => x.Total).HasColumnName("Sum");
      });
  }

  /// <summary>A value object of the application's own holding a string <c>Value</c>.</summary>
  public sealed class Code {
    public string Value { get; set; } = string.Empty;
  }

  public sealed class LabelledItem {
    public Guid Id { get; set; }
    public Code Label { get; set; } = new();
  }

  /// <summary>The tagged table with <c>Tag</c> renamed to <c>Label</c>.</summary>
  private sealed class LabelContext(DbContextOptions<LabelContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<LabelledItem>(e => {
        e.ToTable("tagged");
        e.ComplexProperty(x => x.Label);
      });
  }

  /// <summary>The model as an earlier release mapped it: each id a complex type, or a converter of the model's own.</summary>
  private sealed class EarlierContext(DbContextOptions<EarlierContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<Shipment>(e => {
        e.ToTable(TABLE);
        e.ComplexProperty(x => x.Depot);
        e.ComplexProperty(x => x.OrderId);
        e.ComplexProperty(x => x.ParentId);
        e.Property(x => x.Converted).HasConversion(v => v.Value, g => new TestOrderId(g));
      });
  }

  /// <summary>The model on a context with the Whizbang options extension, where the type mapping maps every id.</summary>
  private sealed class CurrentContext(DbContextOptions<CurrentContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<Shipment>(e => {
        e.ToTable(TABLE);
        e.ComplexProperty(x => x.Depot);
        e.Property(x => x.Converted).HasConversion(v => v.Value, g => new TestOrderId(g));
      });
  }

  /// <summary>
  /// A generated context without the extension: <see cref="WhizbangIdConvention.Apply"/> in its model and
  /// <see cref="WhizbangIdConvention.Configure"/> in its options, as the generated context calls them. Without the type
  /// mapping an entity's own id has to be configured, and stays as configured; the convention replaces ids inside a
  /// complex type.
  /// </summary>
  private sealed class ConventionContext(DbContextOptions<ConventionContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<Shipment>(e => {
        e.ToTable(TABLE);
        e.ComplexProperty(x => x.Depot);
        e.ComplexProperty(x => x.OrderId);
        e.ComplexProperty(x => x.ParentId);
        e.Property(x => x.Converted).HasConversion(v => v.Value, g => new TestOrderId(g));
      });
      WhizbangIdConvention.Apply(modelBuilder, this);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      WhizbangIdConvention.Configure(optionsBuilder);
  }

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("id_columns")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
    }.ConnectionString;
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private T _context<T>(bool whizbang) where T : DbContext {
    var options = new DbContextOptionsBuilder<T>()
      .UseNpgsql(_connectionString, npgsql => {
        if (whizbang) {
          npgsql.UseWhizbangFunctions();
        }
      })
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    return (T)Activator.CreateInstance(typeof(T), options)!;
  }

  private static Dictionary<string, string?> _columns(DbContext context) {
    var columns = new Dictionary<string, string?>(StringComparer.Ordinal);
    void collect(ITypeBase type, string prefix) {
      foreach (var property in type.GetDeclaredProperties()) {
        columns[prefix + property.Name] = property.GetColumnName(_table);
      }
      foreach (var complex in type.GetDeclaredComplexProperties()) {
        collect(complex.ComplexType, prefix + complex.Name + ".");
      }
    }
    collect(context.Model.FindEntityType(typeof(Shipment))!, string.Empty);
    return columns;
  }

  /// <summary>What <c>migrations add</c> scaffolds on <paramref name="current"/> from <paramref name="earlier"/>'s model.</summary>
  private static IReadOnlyList<MigrationOperation> _migrationsAdd(DbContext earlier, DbContext current) =>
    current.GetService<IMigrationsModelDiffer>().GetDifferences(
      earlier.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
      current.GetService<IDesignTimeModel>().Model.GetRelationalModel());

  /// <summary>
  /// What <c>dotnet ef migrations add</c> scaffolds on <paramref name="current"/> from a compiled model snapshot: the
  /// snapshot's model, processed as the scaffolder processes it (finalized and initialized at design time), diffed with
  /// the current design-time model. A snapshot maps each complex type as a property bag named after its CLR type, so the
  /// diff cannot read the id's CLR type off it.
  /// </summary>
  private static IReadOnlyList<MigrationOperation> _migrationsAddFromSnapshot(ModelSnapshot snapshot, DbContext current) {
    var model = snapshot.Model is IMutableModel mutable ? mutable.FinalizeModel() : snapshot.Model;
    var initialized = current.GetService<IModelRuntimeInitializer>().Initialize(model, designTime: true, validationLogger: null);
    return current.GetService<IMigrationsModelDiffer>().GetDifferences(
      initialized.GetRelationalModel(), current.GetService<IDesignTimeModel>().Model.GetRelationalModel());
  }

  [Test]
  public async Task AnIdOutsideADocument_IsAColumnNamedAfterItsProperty_OnEitherPathAsync() {
    await using var earlier = _context<EarlierContext>(whizbang: false);
    await using var current = _context<CurrentContext>(whizbang: true);
    await using var convention = _context<ConventionContext>(whizbang: false);

    var (before, after, generated) = (_columns(earlier), _columns(current), _columns(convention));

    await Assert.That(before["Depot.DepotId.Value"]).IsEqualTo("Depot_DepotId_Value");
    await Assert.That(before["OrderId.Value"]).IsEqualTo("OrderId_Value");
    await Assert.That(after["Depot.DepotId"]).IsEqualTo("Depot_DepotId");
    await Assert.That(after["OrderId"]).IsEqualTo("OrderId");
    await Assert.That(after["ParentId"]).IsEqualTo("ParentId");
    await Assert.That(after["Converted"]).IsEqualTo("Converted")
      .Because("an id with a converter of the model's own was a column named after the property before too");
    await Assert.That(generated["Depot.DepotId"]).IsEqualTo("Depot_DepotId");
    await Assert.That(generated["OrderId.Value"]).IsEqualTo("OrderId_Value")
      .Because("an entity's own complex id stays as it was configured");
  }

  /// <summary>
  /// <c>migrations add</c> against a table an earlier release created scaffolds each id's move as a rename, never a drop
  /// and an add, and once applied this release reads the values the earlier release wrote.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromAnEarlierModel_RenamesTheValueColumn_AndKeepsItsDataAsync() {
    var (order, parent, depot, converted) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    var id = Guid.CreateVersion7();
    await using (var earlier = _context<EarlierContext>(whizbang: false)) {
      await earlier.Database.EnsureCreatedAsync();
      earlier.Add(new Shipment {
        Id = id,
        OrderId = order,
        ParentId = parent,
        Converted = converted,
        Depot = new Depot { City = "Oslo", DepotId = depot },
      });
      await earlier.SaveChangesAsync();
    }

    IReadOnlyList<MigrationOperation> operations;
    await using (var earlier = _context<EarlierContext>(whizbang: false))
    await using (var current = _context<CurrentContext>(whizbang: true)) {
      operations = _migrationsAdd(earlier, current);
      var commands = current.GetService<IMigrationsSqlGenerator>().Generate(operations, current.Model);
      foreach (var command in commands) {
        await current.Database.ExecuteSqlRawAsync(command.CommandText);
      }
    }
    Shipment read;
    await using (var current = _context<CurrentContext>(whizbang: true)) {
      read = await current.Set<Shipment>().AsNoTracking().SingleAsync(s => s.Id == id);
    }

    var renames = operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order().ToList();
    await Assert.That(renames).IsEquivalentTo(["Depot_DepotId_Value->Depot_DepotId", "OrderId_Value->OrderId", "ParentId_Value->ParentId"]);
    await Assert.That(operations.OfType<DropColumnOperation>()).IsEmpty().Because("no id's values are dropped");
    await Assert.That(operations.OfType<AddColumnOperation>()).IsEmpty();
    await Assert.That(read.OrderId).IsEqualTo(order);
    await Assert.That(read.ParentId).IsEqualTo(parent);
    await Assert.That(read.Depot.DepotId).IsEqualTo(depot);
    await Assert.That(read.Converted).IsEqualTo(converted);
  }

  /// <summary>A generated context without the extension scaffolds its id's move as a rename too.</summary>
  [Test]
  public async Task MigrationsAdd_OnAContextWithoutTheExtension_RenamesTooAsync() {
    await using var earlier = _context<EarlierContext>(whizbang: false);
    await using var convention = _context<ConventionContext>(whizbang: false);

    var operations = _migrationsAdd(earlier, convention);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").ToList())
      .IsEquivalentTo(["Depot_DepotId_Value->Depot_DepotId"]);
    await Assert.That(operations.OfType<DropColumnOperation>()).IsEmpty();
  }

  /// <summary>
  /// Entity Framework pairs a dropped column with an added one by name, then by property name, then by shape alone, and an
  /// id's old column belongs to a property named <c>Value</c>: two ids of one shape fall through to the shape match and
  /// are paired in name order, which swaps <c>Route_From_Value</c> and <c>Route_FromHub_Value</c>. Whizbang pairs each
  /// <c>&lt;column&gt;_Value</c> with <c>&lt;column&gt;</c> by name, so each id keeps its own value.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task MigrationsAdd_PairsEachValueColumnWithItsOwnId_NeverSwappingTwoOfOneShapeAsync(bool whizbang) {
    var (from, fromHub, id) = (TestOrderId.New(), TestOrderId.New(), Guid.CreateVersion7());
    await using (var earlier = _context<EarlierLegContext>(whizbang: false)) {
      await earlier.Database.EnsureCreatedAsync();
      earlier.Add(new Leg { Id = id, Route = new Route { From = from, FromHub = fromHub } });
      await earlier.SaveChangesAsync();
    }

    IReadOnlyList<MigrationOperation> operations;
    Leg read;
    await using (var earlier = _context<EarlierLegContext>(whizbang: false)) {
      if (whizbang) {
        await using var current = _context<CurrentLegContext>(whizbang: true);
        operations = await _applyAsync(earlier, current);
        read = await current.Set<Leg>().AsNoTracking().SingleAsync(l => l.Id == id);
      } else {
        await using var convention = _context<ConventionLegContext>(whizbang: false);
        operations = await _applyAsync(earlier, convention);
        read = await convention.Set<Leg>().AsNoTracking().SingleAsync(l => l.Id == id);
      }
    }

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order().ToList())
      .IsEquivalentTo(["Route_FromHub_Value->Route_FromHub", "Route_From_Value->Route_From"]);
    await Assert.That(read.Route.From).IsEqualTo(from);
    await Assert.That(read.Route.FromHub).IsEqualTo(fromHub);
  }

  private static async Task<IReadOnlyList<MigrationOperation>> _applyAsync(DbContext earlier, DbContext current) {
    var operations = _migrationsAdd(earlier, current);
    foreach (var command in current.GetService<IMigrationsSqlGenerator>().Generate(operations, current.Model)) {
      await current.Database.ExecuteSqlRawAsync(command.CommandText);
    }
    return operations;
  }

  /// <summary>
  /// A new id of the same type as an existing one: Entity Framework's shape match pairs the existing id's old column,
  /// <c>Route_Ta_Value</c>, with the new id's, <c>Route_To</c>, and adds <c>Route_Ta</c> empty, which moves <c>Ta</c>'s
  /// values to <c>To</c> with no error. Whizbang pairs <c>Route_Ta_Value</c> with <c>Route_Ta</c> before anything else, so
  /// <c>Ta</c> keeps its values and <c>To</c> is added.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task MigrationsAdd_ANewIdOfAnExistingIdsType_IsAdded_AndTheExistingIdKeepsItsValuesAsync(bool whizbang) {
    var (ta, id) = (TestOrderId.New(), Guid.CreateVersion7());
    await using (var earlier = _context<EarlierTaContext>(whizbang: false)) {
      await earlier.Database.EnsureCreatedAsync();
      earlier.Add(new TaLeg { Id = id, Route = new TaRoute { Ta = ta } });
      await earlier.SaveChangesAsync();
    }

    IReadOnlyList<MigrationOperation> operations;
    TaToLeg read;
    await using (var earlier = _context<EarlierTaContext>(whizbang: false)) {
      if (whizbang) {
        await using var current = _context<CurrentTaToContext>(whizbang: true);
        operations = await _applyAsync(earlier, current);
        read = await current.Set<TaToLeg>().AsNoTracking().SingleAsync(l => l.Id == id);
      } else {
        await using var convention = _context<ConventionTaToContext>(whizbang: false);
        operations = await _applyAsync(earlier, convention);
        read = await convention.Set<TaToLeg>().AsNoTracking().SingleAsync(l => l.Id == id);
      }
    }

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").ToList())
      .IsEquivalentTo(["Route_Ta_Value->Route_Ta"]);
    await Assert.That(operations.OfType<AddColumnOperation>().Select(a => a.Name).ToList()).IsEquivalentTo(["Route_To"]);
    await Assert.That(read.Route.Ta).IsEqualTo(ta).Because("the existing id keeps its own values");
    await Assert.That(read.Route.To).IsNotEqualTo(ta).Because("the new id does not take another id's values");
  }

  /// <summary>
  /// A pair whose store type or nullability changed is still paired by name: the rename is followed by the alteration
  /// of the column it goes to, so each id keeps its own values whatever Entity Framework's shape match would pair.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_PairsByNameAcrossANullabilityChange_AndAltersEachColumnAsync() {
    await using var earlier = _context<EarlierRequiredFromContext>(whizbang: false);
    await using var current = _context<CurrentOptionalFromContext>(whizbang: true);

    var operations = _migrationsAdd(earlier, current);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order().ToList())
      .IsEquivalentTo(["Route_FromHub_Value->Route_FromHub", "Route_From_Value->Route_From"]);
    await Assert.That(operations.OfType<AlterColumnOperation>().Select(a => $"{a.Name}:{a.IsNullable}").Order().ToList())
      .IsEquivalentTo(["Route_FromHub:False", "Route_From:True"]);
  }

  /// <summary>
  /// An id's old column with no column of its own name to go to, which Entity Framework's shape match would rename to
  /// another id's column, fails <c>migrations add</c>, naming the column, rather than move one id's values to another.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_RefusesToMoveAnIdsValuesToAnotherIdAsync() {
    await using var earlier = _context<EarlierTaContext>(whizbang: false);
    await using var current = _context<CurrentToContext>(whizbang: true);

    var refused = Assert.Throws<InvalidOperationException>(() => _migrationsAdd(earlier, current));

    await Assert.That(refused.Message).Contains("Route_Ta_Value").And.Contains("Route_To").And.Contains("by hand");
  }

  /// <summary>
  /// Round 9: only a strongly-typed id's earlier column is refused. Renaming a value object with a <c>Value</c> member,
  /// such as <c>Money { Value, Currency }</c>, is Entity Framework's own rename of each of its columns.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task MigrationsAdd_RenamingAValueObjectWithAValueMember_IsARenameOfItsColumnsAsync(bool whizbang) {
    await using var earlier = _context<PriceContext>(whizbang: false);
    await using var current = _context<CostContext>(whizbang);

    var operations = _migrationsAdd(earlier, current);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order().ToList())
      .IsEquivalentTo(["Price_Currency->Cost_Currency", "Price_Value->Cost_Value"]);
  }

  /// <summary>
  /// A column whose name ends in <c>_Value</c> but which no complex type's <c>Value</c> held (an entity's own property
  /// named <c>Value</c>, or one named otherwise) is not a strongly-typed id's earlier column: renaming it is Entity
  /// Framework's own rename, not refused.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_AnEntitysOwnColumnEndingInValue_IsRenamed_NotRefusedAsync() {
    await using var earlier = _context<EarlierTallyContext>(whizbang: false);
    await using var current = _context<CurrentTallyContext>(whizbang: true);

    var operations = _migrationsAdd(earlier, current);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order().ToList())
      .IsEquivalentTo(["Count_Value->Amount", "Total_Value->Sum"]);
  }

  /// <summary>The same rename, diffed from a compiled model snapshot, as <c>dotnet ef migrations add</c> diffs it.</summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_RenamingAValueObjectWithAValueMember_IsARenameOfItsColumnsAsync() {
    await using var current = _context<CostContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new PriceSnapshot(), current);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order().ToList())
      .IsEquivalentTo(["Price_Currency->Cost_Currency", "Price_Value->Cost_Value"]);
  }

  /// <summary>
  /// <c>dotnet ef migrations add</c> diffs against the compiled snapshot, whose complex types are property bags: the
  /// existing id's old column still goes to its own id's column, and the new id is added.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_ANewIdOfAnExistingIdsType_IsAdded_AndTheExistingIdKeepsItsColumnAsync() {
    await using var current = _context<CurrentTaToContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new EarlierTaSnapshot(), current);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").ToList())
      .IsEquivalentTo(["Route_Ta_Value->Route_Ta"]);
    await Assert.That(operations.OfType<AddColumnOperation>().Select(a => a.Name).ToList()).IsEquivalentTo(["Route_To"]);
  }

  /// <summary>From the snapshot too, an id's old column that would go to another id's column is refused.</summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_RefusesToMoveAnIdsValuesToAnotherIdAsync() {
    await using var current = _context<CurrentToContext>(whizbang: true);

    var refused = Assert.Throws<InvalidOperationException>(() => _migrationsAddFromSnapshot(new EarlierTaSnapshot(), current));

    await Assert.That(refused.Message).Contains("Route_Ta_Value").And.Contains("Route_To").And.Contains("by hand");
  }

  /// <summary>The snapshots name each type as Entity Framework names it in the live model they were written from.</summary>
  [Test]
  public async Task TheSnapshots_NameEachComplexType_AsTheLiveModelDoesAsync() {
    await using var ta = _context<EarlierTaContext>(whizbang: false);
    await using var price = _context<PriceContext>(whizbang: false);

    static List<string> names(IModel model) {
      var all = new List<string>();
      void collect(ITypeBase type) {
        foreach (var complex in type.GetComplexProperties()) {
          all.Add(complex.ComplexType.Name);
          collect(complex.ComplexType);
        }
      }
      foreach (var entity in model.GetEntityTypes()) {
        collect(entity);
      }
      return [.. all.Order(StringComparer.Ordinal)];
    }

    await Assert.That(names(new EarlierTaSnapshot().Model)).IsEquivalentTo(names(ta.GetService<IDesignTimeModel>().Model));
    await Assert.That(names(new PriceSnapshot().Model)).IsEquivalentTo(names(price.GetService<IDesignTimeModel>().Model));
  }

  /// <summary>
  /// Round 10: an id whose type was deleted after the snapshot is still an id. <c>Route_Tb_Value</c> has no
  /// <c>Route_Tb</c> to go to, and Entity Framework would rename it to the new id's column, <c>Route_To</c>, moving
  /// <c>Tb</c>'s values to <c>To</c>, so it is refused, as its live-model twin is.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_AnIdWhoseTypeWasDeleted_IsRefused_NotMovedToAnotherIdAsync() {
    await using var current = _context<CurrentTaToContext>(whizbang: true);

    var refused = Assert.Throws<InvalidOperationException>(() => _migrationsAddFromSnapshot(new GoneIdTypeSnapshot(), current));

    await Assert.That(refused.Message).Contains("Route_Tb_Value").And.Contains("Route_To").And.Contains("by hand");
  }

  /// <summary>
  /// Round 10: ids whose type was renamed after the snapshot are paired by name, each with its own column, never swapped by
  /// Entity Framework's shape match.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_IdsWhoseTypeWasRenamed_ArePairedByName_NeverSwappedAsync() {
    await using var current = _context<CurrentLegContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new RenamedIdTypeSnapshot(), current);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order().ToList())
      .IsEquivalentTo(["Route_FromHub_Value->Route_FromHub", "Route_From_Value->Route_From"]);
  }

  /// <summary>
  /// Round 10: a value object holding a string <c>Value</c> is not an id because its short name is an id's. Renaming it is
  /// Entity Framework's rename of its column.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_AValueObjectNamedLikeAnId_IsRenamed_NotRefusedAsync() {
    await using var current = _context<LabelContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new NamesakeValueObjectSnapshot(), current);

    await Assert.That(operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").ToList())
      .IsEquivalentTo(["Tag_Value->Label_Value"]);
  }

  private static List<string> _renames(IReadOnlyList<MigrationOperation> operations) =>
    [.. operations.OfType<RenameColumnOperation>().Select(r => $"{r.Name}->{r.NewName}").Order(StringComparer.Ordinal)];

  /// <summary>
  /// #2717: an id in a column the application named, <c>b_ref</c>, is known by its mapping, not by a <c>_Value</c> suffix:
  /// removing it while adding another id of its type is refused, not scaffolded as a rename of one to the other.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_AnIdInAColumnTheApplicationNamed_IsRefused_NotMovedToAnotherIdAsync() {
    await using var earlier = _context<EarlierNamedColumnContext>(whizbang: false);
    await using var current = _context<CurrentAcContext>(whizbang: true);

    var refused = Assert.Throws<InvalidOperationException>(() => _migrationsAdd(earlier, current));

    await Assert.That(refused.Message).Contains("b_ref").And.Contains("Route_C").And.Contains("by hand");
  }

  /// <summary>#2717: the same from a snapshot, where the id's CLR type is not known.</summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_AnIdInAColumnTheApplicationNamed_IsRefused_NotMovedToAnotherIdAsync() {
    await using var current = _context<CurrentTaToContext>(whizbang: true);

    var refused = Assert.Throws<InvalidOperationException>(
      () => _migrationsAddFromSnapshot(new RouteSnapshot(("Ta", "ta_ref"), ("Tb", "tb_ref")), current));

    await Assert.That(refused.Message).Contains("tb_ref").And.Contains("Route_To").And.Contains("by hand");
  }

  /// <summary>
  /// #2717: an id that stays in the model keeps its values when its column's name changes: its column is paired with the
  /// column of the same member, whatever either is named, and an id added beside it is added.
  /// </summary>
  [Test]
  [Arguments("ta_ref")]
  [Arguments("zz_ref")]
  public async Task MigrationsAdd_FromASnapshot_AnIdInAColumnTheApplicationNamed_GoesToItsOwnMembersColumnAsync(string column) {
    await using var current = _context<CurrentTaToContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new RouteSnapshot(("Ta", column)), current);

    await Assert.That(_renames(operations)).IsEquivalentTo([$"{column}->Route_Ta"]);
    await Assert.That(operations.OfType<AddColumnOperation>().Select(a => a.Name).ToList()).IsEquivalentTo(["Route_To"]);
  }

  /// <summary>#2717: a document column added in the same migration is no id's, and is added.</summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_ADocumentColumnAddedBesideAnId_IsAdded_AndTheIdKeepsItsColumnAsync() {
    await using var current = _context<CurrentTaAndDocumentContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new RouteSnapshot(("Ta", "ta_ref")), current);

    await Assert.That(_renames(operations)).IsEquivalentTo(["ta_ref->Route_Ta"]);
    await Assert.That(operations.OfType<AddColumnOperation>().Select(a => a.Name).ToList()).IsEquivalentTo(["note"]);
  }

  /// <summary>
  /// #2717: a value object stored as an id is, <c>{ Guid Value }</c>, whose column name changes is renamed, not refused:
  /// it is the same member before and after.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_AValueObjectStoredAsAnId_WhoseColumnNameChanges_IsRenamedAsync() {
    await using var current = _context<MarkedContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new RouteSnapshot(("Ta", "marker")), current);

    await Assert.That(_renames(operations)).IsEquivalentTo(["marker->Route_Ta_Value"]);
  }

  /// <summary>
  /// #2717: a snapshot cannot tell a value object holding only <c>{ Guid Value }</c> from an id, so renaming its member is
  /// refused too, and the message says so rather than calling it an id.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_RenamingAValueObjectStoredAsAnId_IsRefused_InWordsThatFitItAsync() {
    await using var current = _context<MarkedContext>(whizbang: true);

    var refused = Assert.Throws<InvalidOperationException>(
      () => _migrationsAddFromSnapshot(new RouteSnapshot(("Mark", "Route_Mark_Value")), current));

    await Assert.That(refused.Message)
      .Contains("holds a strongly-typed id, or a value object stored the same way")
      .And.Contains("Route_Mark_Value").And.Contains("Route_Ta_Value")
      .And.Contains("HasColumnName(\"Route_Mark_Value\")").And.Contains("by hand");
  }

  /// <summary>
  /// #2717: the way forward the refusal names for a renamed member works: with the new member kept in the old column,
  /// <c>migrations add</c> is not refused and moves nothing.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_FromASnapshot_ARenamedMemberKeptInItsOldColumn_IsNotRefused_AndMovesNothingAsync() {
    await using var current = _context<CurrentToInTasColumnContext>(whizbang: true);

    var operations = _migrationsAddFromSnapshot(new EarlierTaSnapshot(), current);

    await Assert.That(operations.Where(o => o is RenameColumnOperation or DropColumnOperation or AddColumnOperation).ToList()).IsEmpty();
  }

  /// <summary>
  /// #2717: two entity types of one table can each have a member of one path. Which column is whose cannot be read off the
  /// path then, so a rename is refused rather than guessed: Entity Framework would swap these two.
  /// </summary>
  [Test]
  public async Task MigrationsAdd_TwoEntityTypesOfOneTableWithTheSameMember_AreRefused_NotSwappedAsync() {
    await using var earlier = _context<EarlierParcelContext>(whizbang: false);
    await using var current = _context<CurrentParcelContext>(whizbang: true);

    var refused = Assert.Throws<InvalidOperationException>(() => _migrationsAdd(earlier, current));

    await Assert.That(refused.Message).Contains("Entity Framework paired parcels.").And.Contains("_ref holds a strongly-typed id").And.Contains("by hand");
  }
}
