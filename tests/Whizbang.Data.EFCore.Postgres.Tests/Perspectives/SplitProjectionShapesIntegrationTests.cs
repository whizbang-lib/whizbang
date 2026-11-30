// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2663: a projected-document read (<c>Select(r =&gt; r.Data)</c>) of a Split model, for every kind of promoted column
/// the generated projection reads. The projection used to read the columns as one array of objects, which the provider
/// translates into a database array and cannot type when a column is jsonb: the query failed while it compiled. Each
/// kind gets its own model, read every way the projection is rewritten for (a list, paging, and each element operator),
/// through the lens query an application reads with, against the generated schema and registrations.
/// </summary>
/// <remarks>
/// Each row is written with the promoted fields only in their columns and their document copies empty, so a value that
/// comes back can only have come from the column.
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields#a-projected-document-carries-its-promoted-fields</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/SplitDocumentRegistry.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/SplitDocumentProjectionRewriter.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public partial class SplitProjectionShapesIntegrationTests {
  private const long LOCK_ID = 192837467;
  private const int TIMEOUT_SECONDS = 60;
  private static readonly Guid _artwork = Guid.Parse("0190a3a8-0000-7000-8000-000000000001");
  private static readonly Guid _ref = Guid.Parse("0190a3a8-0000-7000-8000-000000000002");

  private static readonly string[] _oakAsh = ["oak", "ash"];
  private static readonly string[] _xy = ["x", "y"];
  private static readonly string[] _ab = ["a", "b"];
  private static readonly int[] _oneTwoThree = [1, 2, 3];
  private static readonly string[] _oneTwo = ["one", "two"];
  private static readonly string[] _trim = ["trim"];
  private static readonly string[] _brass = ["brass"];

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("split_proj");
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

  private SplitProjectionDbContext _context() {
    // The generated registration an application's AddWhizbang runs: the projected-document registrations among them.
    ModelRegistrationRegistry.InvokeRegistration(new ServiceCollection(), typeof(SplitProjectionDbContext), new PostgresUpsertStrategy());
    return new SplitProjectionDbContext(new DbContextOptionsBuilder<SplitProjectionDbContext>()
      .UseNpgsql(_connectionString)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);
  }

  private static string _table<TModel>(DbContext context) where TModel : class =>
    context.Model.FindEntityType(typeof(PerspectiveRow<TModel>))!.GetTableName()!;

  private async Task<Guid> _writeAsync<TModel>(TModel document, Dictionary<string, object?> columns, bool atomic = true)
      where TModel : class => await _writeAsync(Guid.CreateVersion7(), document, columns, atomic);

  private async Task<Guid> _writeAsync<TModel>(Guid id, TModel document, Dictionary<string, object?> columns, bool atomic = true)
      where TModel : class {
    await using var context = _context();
    var store = new EFCorePostgresPerspectiveStore<TModel>(context, _table<TModel>(context), UpsertWritePath.Strategy(atomic));
    await store.UpsertWithPhysicalFieldsAsync(id, document, columns);
    return id;
  }

  private async Task _executeAsync(string sql) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<string> _scalarAsync(string sql) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    return await command.ExecuteScalarAsync() is { } value and not DBNull ? value.ToString() ?? "<null>" : "<null>";
  }

  /// <summary>
  /// The row read every way the projection is rewritten for, each through a fresh lens query: a list, paging, and each
  /// element operator without a predicate. Each read is named for the assertion that checks it.
  /// </summary>
  private async Task<List<(string Way, TModel Model)>> _readEveryWayAsync<TModel>(Guid id) where TModel : class {
    var reads = new List<(string, TModel)>();
    async Task readAsync(string way, Func<IQueryable<PerspectiveRow<TModel>>, Task<TModel?>> read) {
      await using var context = _context();
      var rows = new EFCorePostgresLensQuery<TModel>(context, _table<TModel>(context))
        .Scope(Core.Lenses.QueryScope.Global).Query.Where(r => r.Id == id);
      var model = await read(rows);
      await Assert.That(model).IsNotNull().Because(way);
      reads.Add((way, model!));
    }

    await readAsync("ToList", async rows => (await rows.Select(r => r.Data).ToListAsync()).Single());
    await readAsync("Skip/Take", async rows => (await rows.OrderBy(r => r.Id).Select(r => r.Data).Skip(0).Take(5).ToListAsync()).Single());
    await readAsync("First", async rows => await rows.Select(r => r.Data).FirstAsync());
    await readAsync("FirstOrDefault", async rows => await rows.Select(r => r.Data).FirstOrDefaultAsync());
    await readAsync("Single", async rows => await rows.Select(r => r.Data).SingleAsync());
    await readAsync("SingleOrDefault", async rows => await rows.Select(r => r.Data).SingleOrDefaultAsync());
    await readAsync("Last", async rows => await rows.OrderBy(r => r.Id).Select(r => r.Data).LastAsync());
    await readAsync("LastOrDefault", async rows => await rows.OrderBy(r => r.Id).Select(r => r.Data).LastOrDefaultAsync());
    return reads;
  }

  // ------------------------------------------------------------------
  // The reported shape
  // ------------------------------------------------------------------

  private static SplitCatalogSelection _selection() => new() {
    Mode = "Narrowed",
    Fixed = new SplitZoneSelection {
      Zones = new() { ["body"] = new SplitMaterial { Code = "oak", Price = 12.5m }, ["trim"] = new SplitMaterial { Code = "brass", Price = 3m } },
      Artwork = new() { ["front"] = _artwork },
    },
    Narrowed = new() { ["body"] = new SplitMaterialConstraint { Allowed = ["oak", "ash"] } },
  };

  private static async Task _assertSelectionAsync(SplitCatalogSelection selection, string because) {
    await Assert.That(selection.Mode).IsEqualTo("Narrowed").Because(because);
    await Assert.That(selection.Fixed!.Zones["body"].Code).IsEqualTo("oak").Because(because);
    await Assert.That(selection.Fixed.Zones["trim"].Price).IsEqualTo(3m).Because(because);
    await Assert.That(selection.Fixed.Artwork["front"]).IsEqualTo(_artwork).Because(because);
    await Assert.That(selection.Narrowed!["body"].Allowed).IsEquivalentTo(_oakAsh).Because(because);
  }

  // The document carries its stream id, as the runner writes it; the promoted member is only in its column.
  private async Task<Guid> _writeCatalogAsync(bool atomic = true) {
    var id = Guid.CreateVersion7();
    return await _writeAsync(id,
      new SplitCatalogView { Id = id, Name = "chair", Revision = 4, Variants = [new SplitVariant { Name = "team", Seats = 5 }] },
      new Dictionary<string, object?> { ["selection"] = _selection() }, atomic);
  }

  [Test]
  public async Task TheReportedShape_ThroughTheScopedLensQuery_CarriesThePromotedDictionariesAsync() {
    var id = await _writeCatalogAsync();
    var services = new ServiceCollection();
    services.AddScoped(_ => _context());
    services.AddScoped<ILensQuery<SplitCatalogView>>(sp => {
      var context = sp.GetRequiredService<SplitProjectionDbContext>();
      return new EFCorePostgresLensQuery<SplitCatalogView>(context, _table<SplitCatalogView>(context));
    });
    services.AddSingleton<IScopedLensQuery<SplitCatalogView>>(sp => new ScopedLensQuery<SplitCatalogView>(sp.GetRequiredService<IServiceScopeFactory>()));
    await using var provider = services.BuildServiceProvider();
    var query = provider.GetRequiredService<IScopedLensQuery<SplitCatalogView>>();

    var models = new List<SplitCatalogView>();
    await foreach (var model in query.QueryAsync(q => q.Scope(Core.Lenses.QueryScope.Global).Query.Select(r => r.Data), CancellationToken.None)) {
      models.Add(model);
    }

    var read = models.Single();
    await Assert.That(read.Id).IsEqualTo(id);
    await _assertSelectionAsync(read.Selection, "the promoted member is read from its column, dictionaries and all");
    await Assert.That(read.Name).IsEqualTo("chair").Because("the document's own fields are kept");
    await Assert.That(read.Revision).IsEqualTo(4);
    await Assert.That(read.Variants.Single().Seats).IsEqualTo(5).Because("the list of records the document keeps is kept");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task TheReportedShape_ReadEveryWay_CarriesThePromotedDictionaries_OnEitherWritePathAsync(bool atomic) {
    var id = await _writeCatalogAsync(atomic);

    foreach (var (way, model) in await _readEveryWayAsync<SplitCatalogView>(id)) {
      await _assertSelectionAsync(model.Selection, way);
      await Assert.That(model.Variants.Single().Name).IsEqualTo("team").Because(way);
    }
  }

  [Test]
  public async Task TheReportedShape_RowsInTheEarlierObjectForm_ReadBeforeAndAfterTheStartupRewriteAsync() {
    var id = await _writeCatalogAsync();
    await using var probe = _context();
    var table = _table<SplitCatalogView>(probe);
    // The form an earlier release wrote: each dictionary a JSON object keyed by its keys.
    var objectForm = """
      {"Mode":"Narrowed","Fixed":{"Zones":{"body":{"Code":"oak","Price":12.5},"trim":{"Code":"brass","Price":3}},"Artwork":{"front":"ARTWORK"}},"Narrowed":{"body":{"Allowed":["oak","ash"]}}}
      """.Replace("ARTWORK", _artwork.ToString(), StringComparison.Ordinal);
    await _executeAsync($"UPDATE {table} SET selection = '{objectForm}'::jsonb WHERE id = '{id}'");

    foreach (var (way, model) in await _readEveryWayAsync<SplitCatalogView>(id)) {
      await _assertSelectionAsync(model.Selection, $"object form, {way}");
    }

    // The startup rewrite's statement for this table, run as the initializer runs it, once the table is unsettled.
    var rewrites = DictionaryPairsRewrite.ForModel(probe.Model, PerspectiveDocumentSerialization.Options, "public")
      .Where(t => t.Table == table).ToList();
    await Assert.That(rewrites.Count).IsEqualTo(1).Because("the promoted column's dictionaries are rewritten at startup");
    await _executeAsync($"DELETE FROM wh_stored_form_migrations WHERE name = '{rewrites[0].Name}'");
    await CanonicalTemporalRewritePhase.ApplyAsync(
      () => new NpgsqlConnection(_connectionString), LOCK_ID, [.. rewrites.Select(t => (t.Name, t.Sql))], TIMEOUT_SECONDS);
    await Assert.That(await _scalarAsync($"SELECT jsonb_typeof(selection -> 'Narrowed') FROM {table} WHERE id = '{id}'"))
      .IsEqualTo("array").Because("the rewrite converted the stored object to pairs");

    foreach (var (way, model) in await _readEveryWayAsync<SplitCatalogView>(id)) {
      await _assertSelectionAsync(model.Selection, $"pairs form after the rewrite, {way}");
    }
  }

  // ------------------------------------------------------------------
  // One model per promoted-column kind
  // ------------------------------------------------------------------

  [Test]
  public async Task AJsonbObjectColumn_AndItsNull_AreReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeJsonbObject { Note = "doc" },
      new() { ["place"] = new SplitPlace { City = "Springfield", Zone = 4 } });
    var nullId = await _writeAsync(new SplitShapeJsonbObject { Note = "doc" }, new() { ["place"] = null });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeJsonbObject>(id)) {
      await Assert.That(model.Place!.City).IsEqualTo("Springfield").Because(way);
      await Assert.That(model.Place.Zone).IsEqualTo(4).Because(way);
      await Assert.That(model.Note).IsEqualTo("doc").Because(way);
    }
    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeJsonbObject>(nullId)) {
      await Assert.That(model.Place).IsNull().Because($"a null column keeps the document's null, {way}");
    }
  }

  [Test]
  public async Task AJsonbListOfRecordsColumn_IsReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeJsonbRecordList { Note = "doc" },
      new() { ["labels"] = new List<SplitLabel> { new("color", "red"), new("size", "L") } });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeJsonbRecordList>(id)) {
      await Assert.That(model.Labels).IsEquivalentTo(new[] { new SplitLabel("color", "red"), new SplitLabel("size", "L") }).Because(way);
    }
  }

  [Test]
  public async Task AJsonbDictionaryColumn_IsReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeJsonbMap { Note = "doc" },
      new() { ["by_key"] = new Dictionary<string, SplitLabel> { ["a"] = new("color", "red") } });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeJsonbMap>(id)) {
      await Assert.That(model.ByKey["a"]).IsEqualTo(new SplitLabel("color", "red")).Because(way);
    }
  }

  [Test]
  public async Task AJsonbNestedDictionaryColumn_IsReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeJsonbNestedMap { Note = "doc" },
      new() { ["nested"] = new Dictionary<string, Dictionary<string, int>> { ["outer"] = new() { ["inner"] = 7 } } });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeJsonbNestedMap>(id)) {
      await Assert.That(model.Nested["outer"]["inner"]).IsEqualTo(7).Because(way);
    }
  }

  [Test]
  public async Task AJsonbStructColumn_IsReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeJsonbStruct { Note = "doc" }, new() { ["point"] = new SplitPoint(3, 9) });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeJsonbStruct>(id)) {
      await Assert.That(model.Point).IsEqualTo(new SplitPoint(3, 9)).Because(way);
    }
  }

  [Test]
  public async Task PrimitiveListAndArrayColumns_AreReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapePrimitiveCollections { Note = "doc" }, new() {
      ["tags"] = new List<string> { "a", "b" },
      ["codes"] = _xy,
      ["refs"] = new[] { _ref },
      ["counts"] = new List<int> { 1, 2, 3 },
    });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapePrimitiveCollections>(id)) {
      await Assert.That(model.Tags).IsEquivalentTo(_ab).Because(way);
      await Assert.That(model.Codes).IsEquivalentTo(_xy).Because(way);
      await Assert.That(model.Refs).IsEquivalentTo(new[] { _ref }).Because(way);
      await Assert.That(model.Counts).IsEquivalentTo(_oneTwoThree).Because(way);
    }
  }

  [Test]
  public async Task DeclaredNativeArrayColumns_AreReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeDeclaredArrays { Note = "doc" }, new() {
      ["words"] = _oneTwo,
      ["keys"] = new[] { _ref, _artwork },
    });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeDeclaredArrays>(id)) {
      await Assert.That(model.Words).IsEquivalentTo(_oneTwo).Because(way);
      await Assert.That(model.Keys).IsEquivalentTo(new[] { _ref, _artwork }).Because(way);
    }
  }

  [Test]
  public async Task EnumColumns_AndANullOne_AreReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeEnums { Note = "doc" }, new() { ["tier"] = SplitTier.Gold, ["maybe_tier"] = SplitTier.Silver });
    var nullId = await _writeAsync(new SplitShapeEnums { Note = "doc" }, new() { ["tier"] = SplitTier.Bronze, ["maybe_tier"] = null });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeEnums>(id)) {
      await Assert.That(model.Tier).IsEqualTo(SplitTier.Gold).Because(way);
      await Assert.That(model.MaybeTier).IsEqualTo(SplitTier.Silver).Because(way);
    }
    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeEnums>(nullId)) {
      await Assert.That(model.Tier).IsEqualTo(SplitTier.Bronze).Because(way);
      await Assert.That(model.MaybeTier).IsNull().Because(way);
    }
  }

  [Test]
  public async Task StrongIdColumns_AreReadEveryWayAsync() {
    var orderId = TestOrderId.From(_ref);
    var id = await _writeAsync(new SplitShapeStrongIds { Note = "doc" }, new() { ["order_id"] = orderId, ["maybe_order_id"] = orderId });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeStrongIds>(id)) {
      await Assert.That(model.OrderId).IsEqualTo(orderId).Because(way);
      await Assert.That(model.MaybeOrderId).IsEqualTo(orderId).Because(way);
    }
  }

  [Test]
  public async Task NullableValueColumns_SetAndNull_AreReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeNullableValues { Note = "doc" },
      new() { ["size"] = 3, ["flag"] = true, ["amount"] = 9.75m, ["maybe_ref"] = _ref, ["big"] = 5_000_000_000L });
    var nullId = await _writeAsync(new SplitShapeNullableValues { Note = "doc" },
      new() { ["size"] = null, ["flag"] = null, ["amount"] = null, ["maybe_ref"] = null, ["big"] = null });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeNullableValues>(id)) {
      await Assert.That(model.Size).IsEqualTo(3).Because(way);
      await Assert.That(model.Flag == true).IsTrue().Because(way);
      await Assert.That(model.Amount).IsEqualTo(9.75m).Because(way);
      await Assert.That(model.MaybeRef).IsEqualTo(_ref).Because(way);
      await Assert.That(model.Big).IsEqualTo(5_000_000_000L).Because(way);
    }
    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeNullableValues>(nullId)) {
      await Assert.That(model.Size).IsNull().Because(way);
      await Assert.That(model.Flag).IsNull().Because(way);
      await Assert.That(model.Amount).IsNull().Because(way);
      await Assert.That(model.MaybeRef).IsNull().Because(way);
      await Assert.That(model.Big).IsNull().Because(way);
    }
  }

  [Test]
  public async Task TemporalColumns_AreReadEveryWayAsync() {
    var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
    var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    var id = await _writeAsync(new SplitShapeTemporal { Note = "doc" }, new() {
      ["at"] = at,
      ["maybe_at"] = at,
      ["stamp"] = stamp,
      ["day"] = new DateOnly(2026, 5, 6),
      ["time"] = new TimeOnly(7, 8, 9),
    });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeTemporal>(id)) {
      await Assert.That(model.At).IsEqualTo(at).Because(way);
      await Assert.That(model.MaybeAt).IsEqualTo(at).Because(way);
      await Assert.That(model.Stamp).IsEqualTo(stamp).Because(way);
      await Assert.That(model.Day).IsEqualTo(new DateOnly(2026, 5, 6)).Because(way);
      await Assert.That(model.Time).IsEqualTo(new TimeOnly(7, 8, 9)).Because(way);
    }
  }

  [Test]
  public async Task ScalarAndGuidColumns_AreReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeScalars { Note = "doc" },
      new() { ["ref"] = _ref, ["name"] = "named", ["maybe_name"] = null, ["count"] = 11, ["ratio"] = 0.25, ["active"] = true });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeScalars>(id)) {
      await Assert.That(model.Ref).IsEqualTo(_ref).Because(way);
      await Assert.That(model.Name).IsEqualTo("named").Because(way);
      await Assert.That(model.MaybeName).IsNull().Because(way);
      await Assert.That(model.Count).IsEqualTo(11).Because(way);
      await Assert.That(model.Ratio).IsEqualTo(0.25).Because(way);
      await Assert.That(model.Active).IsTrue().Because(way);
    }
  }

  [Test]
  public async Task JsonbColumnsBesideScalarColumns_AreReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeMixed { Note = "doc" }, new() {
      ["status"] = "open",
      ["totals"] = new Dictionary<string, int> { ["tax"] = 2 },
      ["priority"] = 5,
      ["labels"] = new List<SplitLabel> { new("k", "v") },
    });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeMixed>(id)) {
      await Assert.That(model.Status).IsEqualTo("open").Because(way);
      await Assert.That(model.Totals["tax"]).IsEqualTo(2).Because(way);
      await Assert.That(model.Priority).IsEqualTo(5).Because(way);
      await Assert.That(model.Labels!.Single()).IsEqualTo(new SplitLabel("k", "v")).Because(way);
      await Assert.That(model.Note).IsEqualTo("doc").Because(way);
    }
  }

  [Test]
  public async Task ASinglePromotedColumn_IsReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeSingle { Note = "doc" }, new() { ["sole"] = new Dictionary<string, string> { ["k"] = "v" } });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeSingle>(id)) {
      await Assert.That(model.Sole["k"]).IsEqualTo("v").Because(way);
    }
  }

  [Test]
  public async Task ManyPromotedColumnsOfEveryKind_AreReadEveryWayAsync() {
    var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
    var orderId = TestOrderId.From(_ref);
    var id = await _writeAsync(new SplitShapeMany { Note = "doc" }, new() {
      ["c01"] = "one",
      ["c02"] = 2,
      ["c03"] = new Dictionary<string, int> { ["three"] = 3 },
      ["c04"] = _ref,
      ["c05"] = new List<SplitLabel> { new("five", "5") },
      ["c06"] = SplitTier.Silver,
      ["c07"] = at,
      ["c08"] = new SplitPlace { City = "eight", Zone = 8 },
      ["c09"] = 9.5m,
      ["c10"] = orderId,
      ["c11"] = new List<string> { "eleven" },
      ["c12"] = true,
    });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeMany>(id)) {
      await Assert.That(model.C01).IsEqualTo("one").Because(way);
      await Assert.That(model.C02).IsEqualTo(2).Because(way);
      await Assert.That(model.C03["three"]).IsEqualTo(3).Because(way);
      await Assert.That(model.C04).IsEqualTo(_ref).Because(way);
      await Assert.That(model.C05.Single().Key).IsEqualTo("five").Because(way);
      await Assert.That(model.C06).IsEqualTo(SplitTier.Silver).Because(way);
      await Assert.That(model.C07).IsEqualTo(at).Because(way);
      await Assert.That(model.C08!.City).IsEqualTo("eight").Because(way);
      await Assert.That(model.C09).IsEqualTo(9.5m).Because(way);
      await Assert.That(model.C10).IsEqualTo(orderId).Because(way);
      await Assert.That(model.C11.Single()).IsEqualTo("eleven").Because(way);
      await Assert.That(model.C12).IsTrue().Because(way);
    }
  }

  [Test]
  public async Task AClassAssignedInPlace_WithAPromotedDictionary_IsReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeSettableClass { Note = "doc" },
      new() { ["by_key"] = new Dictionary<string, SplitLabel> { ["a"] = new("x", "y") }, ["priority"] = 6 });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeSettableClass>(id)) {
      await Assert.That(model.ByKey["a"]).IsEqualTo(new SplitLabel("x", "y")).Because(way);
      await Assert.That(model.Priority).IsEqualTo(6).Because(way);
      await Assert.That(model.Note).IsEqualTo("doc").Because(way);
    }
  }

  [Test]
  public async Task AClassWithAnInitOnlyPromotedDictionary_IsReadEveryWayAsync() {
    var id = await _writeAsync(new SplitShapeInitOnlyClass { Note = "doc" },
      new() { ["by_key"] = new Dictionary<string, SplitLabel> { ["a"] = new("x", "y") } });

    foreach (var (way, model) in await _readEveryWayAsync<SplitShapeInitOnlyClass>(id)) {
      await Assert.That(model.ByKey["a"]).IsEqualTo(new SplitLabel("x", "y")).Because(way);
      await Assert.That(model.Note).IsEqualTo("doc").Because(way);
    }
  }
}
