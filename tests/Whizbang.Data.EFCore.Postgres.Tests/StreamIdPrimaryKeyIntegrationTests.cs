// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Runs stream-id filters against PostgreSQL (#2302): the projected point read finds its row, and the added
/// primary-key test never returns a row the original filter would not.
/// </summary>
/// <docs>fundamentals/perspectives/physical-fields#stream-id-filters</docs>
[Category("Integration")]
[Category("Shard1")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "#1954: the [After(Test)] hook disposes them, the fixture's one teardown; a disposable fixture would be disposed by TUnit a second time.")]
public class StreamIdPrimaryKeyIntegrationTests {
  private const string TABLE = "wh_per_stream_id_pk_test";
  private const string DRAFT_TABLE = "wh_per_stream_id_pk_draft_test";

  private static readonly Guid _matchingId = new("018f2a6e-0000-7000-8000-000000000001");
  private static readonly Guid _otherRowId = new("018f2a6e-0000-7000-8000-000000000002");
  private static readonly Guid _otherDocumentId = new("018f2a6e-0000-7000-8000-000000000003");
  private static readonly Guid _objectFormId = new("018f2a6e-0000-7000-8000-000000000004");

  static StreamIdPrimaryKeyIntegrationTests() {
    AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
  }

  private const string TYPED_TABLE = "wh_per_stream_id_pk_typed_test";
  private const string TYPED_DRAFT_TABLE = "wh_per_stream_id_pk_typed_draft_test";

  private string? _testDatabaseName;
  private NpgsqlDataSource? _dataSource;
  private OrderDbContext? _context;
  private TypedOrderDbContext? _typedContext;

  /// <summary>A model whose stream id is registered.</summary>
  [SuppressIndexAdvisory("test fixture; its table is created by the test")]
  public class OrderModel {
    [StreamId]
    public Guid OrderId { get; init; }

    public string Title { get; init; } = string.Empty;
  }

  /// <summary>A model whose registered stream id is nullable, so a document can hold none.</summary>
  [SuppressIndexAdvisory("test fixture; its table is created by the test")]
  public class DraftModel {
    [StreamId]
    public Guid? DraftId { get; init; }

    public string Title { get; init; } = string.Empty;
  }

  private sealed class OrderDbContext(DbContextOptions<OrderDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<OrderModel>>(entity => _mapRow(entity, TABLE));
      modelBuilder.Entity<PerspectiveRow<DraftModel>>(entity => _mapRow(entity, DRAFT_TABLE));
    }

    private static void _mapRow<TModel>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PerspectiveRow<TModel>> entity, string table)
        where TModel : class {
      entity.ToTable(table);
      entity.HasKey(e => e.Id);
      entity.Property(e => e.Id).HasColumnName("id");
      entity.Property(e => e.CreatedAt).HasColumnName("created_at");
      entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
      entity.Property(e => e.Version).HasColumnName("version");
      entity.Property(e => e.Data).HasColumnName("data").HasColumnType("jsonb");
      entity.Property(e => e.Metadata).HasColumnName("metadata").HasColumnType("jsonb");
      entity.Property(e => e.Scope).HasColumnName("scope").HasColumnType("jsonb");
    }
  }

  /// <summary>A model whose registered stream id is a strongly-typed id (#3097).</summary>
  [SuppressIndexAdvisory("test fixture; its table is created by the test")]
  public class TypedOrderModel {
    [StreamId]
    public TestOrderId OrderId { get; init; }

    public string Title { get; init; } = string.Empty;
  }

  /// <summary>A model whose registered strongly-typed stream id is nullable, so a document can hold none.</summary>
  [SuppressIndexAdvisory("test fixture; its table is created by the test")]
  public class TypedDraftModel {
    [StreamId]
    public TestOrderId? DraftId { get; init; }

    public string Title { get; init; } = string.Empty;
  }

  /// <summary>The strongly-typed models mapped as a generated context maps them: the ids are uuid scalars (#2518).</summary>
  private sealed class TypedOrderDbContext(DbContextOptions<TypedOrderDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<TypedOrderModel>>(entity => _mapRow(entity, TYPED_TABLE));
      modelBuilder.Entity<PerspectiveRow<TypedDraftModel>>(entity => _mapRow(entity, TYPED_DRAFT_TABLE));
      global::Whizbang.Data.EFCore.Postgres.Perspectives.WhizbangIdConvention.Apply(modelBuilder, this);
    }

    private static void _mapRow<TModel>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PerspectiveRow<TModel>> entity, string table)
        where TModel : class {
      entity.ToTable(table);
      entity.HasKey(e => e.Id);
      entity.Property(e => e.Id).HasColumnName("id");
      entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
      entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
      entity.ComplexProperty(e => e.Scope, s => {
        s.ToJson("scope");
        s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
      });
      entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
      entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
      entity.Property(e => e.Version).HasColumnName("version").IsRequired();
    }
  }

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _testDatabaseName = (await PerTestDatabaseFactory.CreateAsync("stream_id_pk")).Name;

    var connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _testDatabaseName,
      Timezone = "UTC",
      IncludeErrorDetail = true
    }.ConnectionString;

    var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
    dataSourceBuilder.EnableDynamicJson();
    _dataSource = dataSourceBuilder.Build();

    // This class's own model only: the registry is keyed by model type, so this touches nothing another test reads.
    StreamIdRegistry.Register<OrderModel>(nameof(OrderModel.OrderId));
    StreamIdRegistry.Register<DraftModel>(nameof(DraftModel.DraftId));
    StreamIdRegistry.Register<TypedOrderModel>(nameof(TypedOrderModel.OrderId));
    StreamIdRegistry.Register<TypedDraftModel>(nameof(TypedDraftModel.DraftId));

    _context = new OrderDbContext(new DbContextOptionsBuilder<OrderDbContext>()
      .UseNpgsql(_dataSource)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    // UseWhizbangFunctions, as every generated context: it registers the strong-id mapping and its rewrites.
    _typedContext = new TypedOrderDbContext(new DbContextOptionsBuilder<TypedOrderDbContext>()
      .UseNpgsql(_dataSource, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    foreach (var table in new[] { TABLE, DRAFT_TABLE, TYPED_TABLE, TYPED_DRAFT_TABLE }) {
      await _createTableAsync(connection, table);
    }

    // One row that keeps the [StreamId] contract, and one whose document names a different id than its row.
    await _seedAsync(TABLE, _matchingId, new OrderModel { OrderId = _matchingId, Title = "matching" });
    await _seedAsync(TABLE, _otherRowId, new OrderModel { OrderId = _otherDocumentId, Title = "mismatched" });

    // One draft with a stream id, and one whose document holds none.
    await _seedAsync(DRAFT_TABLE, _matchingId, new DraftModel { DraftId = _matchingId, Title = "assigned" });
    await _seedAsync(DRAFT_TABLE, _otherRowId, new DraftModel { DraftId = null, Title = "unassigned" });

    // Strongly-typed ids in both stored forms (#2518): the UUID string, and the object an earlier release wrote. One row
    // keeps the [StreamId] contract in each form, and one names a different id than its row.
    await connection.ExecuteAsync($$"""
      INSERT INTO {{TYPED_TABLE}} (id, data, metadata, scope, created_at, updated_at, version) VALUES
        ('{{_matchingId}}', '{"OrderId": "{{_matchingId}}", "Title": "string form"}', '{}', '{}', now(), now(), 1),
        ('{{_objectFormId}}', '{"OrderId": {"Value": "{{_objectFormId}}"}, "Title": "object form"}', '{}', '{}', now(), now(), 1),
        ('{{_otherRowId}}', '{"OrderId": "{{_otherDocumentId}}", "Title": "mismatched"}', '{}', '{}', now(), now(), 1);
      INSERT INTO {{TYPED_DRAFT_TABLE}} (id, data, metadata, scope, created_at, updated_at, version) VALUES
        ('{{_matchingId}}', '{"DraftId": "{{_matchingId}}", "Title": "assigned"}', '{}', '{}', now(), now(), 1),
        ('{{_objectFormId}}', '{"DraftId": {"Value": "{{_objectFormId}}"}, "Title": "assigned in the object form"}', '{}', '{}', now(), now(), 1),
        ('{{_otherRowId}}', '{"DraftId": null, "Title": "unassigned"}', '{}', '{}', now(), now(), 1);
      """);
  }

  private static async Task _createTableAsync(NpgsqlConnection connection, string table) =>
    await connection.ExecuteAsync($"""
      CREATE TABLE {table} (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ,
        sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL
      );
      """);

  private async Task _seedAsync<TModel>(string table, Guid rowId, TModel model) where TModel : class {
    var metadata = new PerspectiveMetadata { EventType = "OrderCreated", EventId = rowId.ToString(), Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
    await new PostgresUpsertStrategy().UpsertPerspectiveRowWithPhysicalFieldsAsync(
      _context!, table, rowId, model, metadata, new PerspectiveScope(), new Dictionary<string, object?>());
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_typedContext != null) {
      await _typedContext.DisposeAsync();
      _typedContext = null;
    }

    if (_context != null) {
      await _context.DisposeAsync();
      _context = null;
    }

    if (_dataSource != null) {
      await _dataSource.DisposeAsync();
      _dataSource = null;
    }

    if (_testDatabaseName != null) {
      await PerTestDatabaseFactory.DropAsync(_testDatabaseName);
      _testDatabaseName = null;
    }
  }

  private IQueryable<OrderModel> _models() =>
    _context!.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data).OrderBy(x => x.OrderId);

  [Test]
  public async Task ProjectedPointRead_FindsTheRowAsync() {
    var id = _matchingId;
    var found = await _models().Where(x => x.OrderId == id).ToListAsync();

    await Assert.That(found.Count).IsEqualTo(1);
    await Assert.That(found[0].Title).IsEqualTo("matching");
  }

  [Test]
  public async Task ProjectedSetRead_FindsEachRowAsync() {
    var ids = new List<Guid> { _matchingId, Guid.Empty };
    var found = await _models().Where(x => ids.Contains(x.OrderId)).ToListAsync();

    await Assert.That(found.Count).IsEqualTo(1);
    await Assert.That(found[0].Title).IsEqualTo("matching");
  }

  /// <summary>
  /// The primary key is never null, so a null comparison, whether written as null or held in a variable or a
  /// set, still finds the document with no stream id, as it did before the key was added.
  /// </summary>
  [Test]
  public async Task NullComparison_StillFindsTheDocumentWithNoStreamIdAsync() {
    Guid? nothing = null;
    var withNull = new List<Guid?> { null };
    var drafts = _context!.Set<PerspectiveRow<DraftModel>>().Select(r => r.Data);

    var byLiteral = await drafts.Where(x => x.DraftId == null).ToListAsync();
    var byVariable = await drafts.Where(x => x.DraftId == nothing).ToListAsync();
    var bySet = await drafts.Where(x => withNull.Contains(x.DraftId)).ToListAsync();
    Guid? assigned = _matchingId;
    var byValue = await drafts.Where(x => x.DraftId == assigned).ToListAsync();

    await Assert.That(byLiteral.Select(d => d.Title)).IsEquivalentTo(["unassigned"]);
    await Assert.That(byVariable.Select(d => d.Title)).IsEquivalentTo(["unassigned"]);
    await Assert.That(bySet.Select(d => d.Title)).IsEquivalentTo(["unassigned"]);
    await Assert.That(byValue.Select(d => d.Title)).IsEquivalentTo(["assigned"]);
  }

  /// <summary>
  /// A row whose document stream id disagrees with its row id is found by neither: the row id fails the
  /// document test, which is kept, and the document id fails the primary-key test. No other row is returned.
  /// </summary>
  [Test]
  public async Task RowBreakingTheContract_IsNotReturnedForEitherIdAsync() {
    var rowId = _otherRowId;
    var documentId = _otherDocumentId;

    var byRowId = await _models().Where(x => x.OrderId == rowId).ToListAsync();
    var byDocumentId = await _models().Where(x => x.OrderId == documentId).ToListAsync();

    await Assert.That(byRowId).IsEmpty();
    await Assert.That(byDocumentId).IsEmpty();
  }

  /// <summary>
  /// A read of the stream id reads the row's id (#2423): a row whose document names a different id is read back with
  /// its row id, the value the runner keys it by.
  /// </summary>
  [Test]
  public async Task ProjectedStreamIdRead_ReadsTheRowIdAsync() {
    var read = await _models().Select(x => new { x.OrderId, x.Title }).ToListAsync();

    await Assert.That(read.Single(r => r.Title == "matching").OrderId).IsEqualTo(_matchingId);
    await Assert.That(read.Single(r => r.Title == "mismatched").OrderId).IsEqualTo(_otherRowId);
  }

  /// <summary>
  /// A query that reads and sorts only the stream id plans no read of the document (#2423): the plan's output and sort
  /// key name the row's id alone.
  /// </summary>
  [Test]
  public async Task ProjectedStreamIdOnly_PlanReadsNoDocumentAsync() {
    var sql = _models().Select(x => x.OrderId).ToQueryString();

    await using var connection = _dataSource!.CreateConnection();
    await connection.OpenAsync();
    await using var explain = new NpgsqlCommand($"EXPLAIN VERBOSE {sql}", connection);
    var lines = new List<string>();
    await using (var reader = await explain.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }
    var plan = string.Join('\n', lines);

    await Assert.That(plan).Contains("Output: ");
    await Assert.That(plan).DoesNotContain("data");
  }

  // ========================================
  // A strongly-typed stream id (#3097)
  // ========================================

  private IQueryable<TypedOrderModel> _typedModels() =>
    _typedContext!.Set<PerspectiveRow<TypedOrderModel>>().Select(r => r.Data).OrderBy(x => x.OrderId);

  /// <summary>
  /// A point read on a strongly-typed stream id finds its row whichever form the document stores the id in: the key is
  /// added beside the document test, which reads both.
  /// </summary>
  [Test]
  public async Task StrongId_ProjectedPointRead_FindsTheRowInEitherStoredFormAsync() {
    var stringForm = TestOrderId.From(_matchingId);
    var objectForm = TestOrderId.From(_objectFormId);

    var byString = await _typedModels().Where(x => x.OrderId == stringForm).ToListAsync();
    var byObject = await _typedModels().Where(x => x.OrderId == objectForm).ToListAsync();

    await Assert.That(byString.Select(m => m.Title)).IsEquivalentTo(["string form"]);
    await Assert.That(byObject.Select(m => m.Title)).IsEquivalentTo(["object form"]);
  }

  [Test]
  public async Task StrongId_ProjectedSetRead_FindsEachRowAsync() {
    var ids = new List<TestOrderId> { TestOrderId.From(_matchingId), TestOrderId.From(_objectFormId), TestOrderId.From(_otherDocumentId) };
    var found = await _typedModels().Where(x => ids.Contains(x.OrderId)).ToListAsync();

    await Assert.That(found.Select(m => m.Title)).IsEquivalentTo(["string form", "object form"]);
  }

  /// <summary>A row whose document names a different id than its row is found by neither, as for a Guid stream id.</summary>
  [Test]
  public async Task StrongId_RowBreakingTheContract_IsNotReturnedForEitherIdAsync() {
    var rowId = TestOrderId.From(_otherRowId);
    var documentId = TestOrderId.From(_otherDocumentId);

    var byRowId = await _typedModels().Where(x => x.OrderId == rowId).ToListAsync();
    var byDocumentId = await _typedModels().Where(x => x.OrderId == documentId).ToListAsync();

    await Assert.That(byRowId).IsEmpty();
    await Assert.That(byDocumentId).IsEmpty();
  }

  /// <summary>
  /// The primary key is never null, so a null comparison on a nullable strongly-typed stream id, written as null or held
  /// in a variable or a set, still finds the document with no stream id; a value finds its row in either stored form.
  /// </summary>
  [Test]
  public async Task StrongId_NullComparison_StillFindsTheDocumentWithNoStreamIdAsync() {
    TestOrderId? nothing = null;
    var withNull = new List<TestOrderId?> { null };
    var drafts = _typedContext!.Set<PerspectiveRow<TypedDraftModel>>().Select(r => r.Data);

    var byLiteral = await drafts.Where(x => x.DraftId == null).ToListAsync();
    var byVariable = await drafts.Where(x => x.DraftId == nothing).ToListAsync();
    var bySet = await drafts.Where(x => withNull.Contains(x.DraftId)).ToListAsync();
    TestOrderId? assigned = TestOrderId.From(_matchingId);
    TestOrderId? assignedInTheObjectForm = TestOrderId.From(_objectFormId);
    var byValue = await drafts.Where(x => x.DraftId == assigned).ToListAsync();
    var byObjectFormValue = await drafts.Where(x => x.DraftId == assignedInTheObjectForm).ToListAsync();

    await Assert.That(byLiteral.Select(d => d.Title)).IsEquivalentTo(["unassigned"]);
    await Assert.That(byVariable.Select(d => d.Title)).IsEquivalentTo(["unassigned"]);
    await Assert.That(bySet.Select(d => d.Title)).IsEquivalentTo(["unassigned"]);
    await Assert.That(byValue.Select(d => d.Title)).IsEquivalentTo(["assigned"]);
    await Assert.That(byObjectFormValue.Select(d => d.Title)).IsEquivalentTo(["assigned in the object form"]);
  }

  /// <summary>A read of a strongly-typed stream id reads the row's id, as the id type (#2423, #3097).</summary>
  [Test]
  public async Task StrongId_ProjectedStreamIdRead_ReadsTheRowIdAsync() {
    var read = await _typedModels().Select(x => new { x.OrderId, x.Title }).ToListAsync();

    await Assert.That(read.Single(r => r.Title == "string form").OrderId).IsEqualTo(TestOrderId.From(_matchingId));
    await Assert.That(read.Single(r => r.Title == "object form").OrderId).IsEqualTo(TestOrderId.From(_objectFormId));
    await Assert.That(read.Single(r => r.Title == "mismatched").OrderId).IsEqualTo(TestOrderId.From(_otherRowId));
  }

  /// <summary>
  /// The shape a GraphQL list field with filtering produces, over a strongly-typed stream id, is planned on the primary
  /// key (#3097): before, the plan scanned every row the other filters allowed and sorted by the document.
  /// </summary>
  [Test]
  public async Task StrongId_ProjectedPointRead_PlansOnThePrimaryKeyAsync() {
    var guid = _matchingId;
    var command = _typedModels().Where(x => x.OrderId == TestOrderId.From(guid)).CreateDbCommand();

    var plan = await _explainAsync(command.CommandText, command.Parameters, verbose: false, seqScanOff: true);

    await Assert.That(plan).Contains($"{TYPED_TABLE}_pkey");
    await Assert.That(plan).Contains("Index Cond: (id = ");
  }

  /// <summary>A set read over strongly-typed stream ids is planned on the primary key too.</summary>
  [Test]
  public async Task StrongId_ProjectedSetRead_PlansOnThePrimaryKeyAsync() {
    var ids = new[] { TestOrderId.From(_matchingId), TestOrderId.From(_objectFormId) };
    var command = _typedModels().Where(x => ids.Contains(x.OrderId)).CreateDbCommand();

    var plan = await _explainAsync(command.CommandText, command.Parameters, verbose: false, seqScanOff: true);

    await Assert.That(plan).Contains($"{TYPED_TABLE}_pkey");
    await Assert.That(plan).Contains("Index Cond: (id = ANY ");
  }

  /// <summary>A query that reads and sorts only a strongly-typed stream id plans no read of the document.</summary>
  [Test]
  public async Task StrongId_ProjectedStreamIdOnly_PlanReadsNoDocumentAsync() {
    var command = _typedModels().Select(x => x.OrderId).CreateDbCommand();

    var plan = await _explainAsync(command.CommandText, command.Parameters, verbose: true, seqScanOff: false);

    await Assert.That(plan).Contains("Output: ");
    await Assert.That(plan).DoesNotContain("data");
  }

  /// <summary>
  /// The plan of a command, on its own connection, with its parameters. With sequential scans off, a table of three rows
  /// is planned as a large one would be, by an index whenever one can answer the filter.
  /// </summary>
  private async Task<string> _explainAsync(string sql, System.Data.Common.DbParameterCollection parameters, bool verbose, bool seqScanOff) {
    await using var connection = _dataSource!.CreateConnection();
    await connection.OpenAsync();
    if (seqScanOff) {
      await connection.ExecuteAsync("SET enable_seqscan = off");
    }

    await using var explain = new NpgsqlCommand($"EXPLAIN {(verbose ? "VERBOSE " : "")}{sql}", connection);
    foreach (NpgsqlParameter parameter in parameters) {
      explain.Parameters.Add(parameter.Clone());
    }

    var lines = new List<string>();
    await using (var reader = await explain.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }

    return string.Join('\n', lines);
  }
}
