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
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Testing.Containers;
using Whizbang.Data.EFCore.Postgres.Tests.EntityFrameworkCoreLines;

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

  /// <summary>
  /// A version 4 row id, which <see cref="TestOrderId"/> refuses to construct from: data written before the type took
  /// only version 7, and read through the stored form's unchecked load.
  /// </summary>
  private static readonly Guid _refusedVersionId = new("6f3c1f4e-6a8e-4c63-9d1e-2b7f0f6a1c55");

  private const string SEEDED_AT = "'2026-01-01T00:00:00Z'";
  private const string STRING_FORM = "string form";
  private const string OBJECT_FORM = "object form";
  private const string MISMATCHED = "mismatched";
  private const string REFUSED_VERSION = "refused version";
  private const string ASSIGNED = "assigned";
  private const string UNASSIGNED = "unassigned";
  private const string ASSIGNED_IN_THE_OBJECT_FORM = "assigned in the object form";

  static StreamIdPrimaryKeyIntegrationTests() {
    AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
  }

  private const string TYPED_TABLE = "wh_per_stream_id_pk_typed_test";
  private const string TYPED_DRAFT_TABLE = "wh_per_stream_id_pk_typed_draft_test";
  private const string TYPED_LINK_TABLE = "wh_per_stream_id_pk_typed_link_test";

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

    /// <summary>Another order's id, which is no stream id of this row.</summary>
    public TestOrderId? ParentId { get; init; }
  }

  /// <summary>
  /// A model with a strongly-typed stream id, another strongly-typed id, and a collection of other rows' ids, with rows in
  /// both stored forms (#3100).
  /// </summary>
  [SuppressIndexAdvisory("test fixture; its table is created by the test")]
  public class TypedLinkModel {
    [StreamId]
    public TestOrderId LinkId { get; init; }

    public string Title { get; init; } = string.Empty;

    /// <summary>The row's owner: a strongly-typed id that is no stream id, so no primary key answers a test on it.</summary>
    public TestOrderId OwnerId { get; init; }

    /// <summary>Other rows' ids, which are no stream ids of this row.</summary>
    public List<TestOrderId> Links { get; init; } = [];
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
      modelBuilder.Entity<PerspectiveRow<TypedLinkModel>>(entity => _mapRow(entity, TYPED_LINK_TABLE));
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
    StreamIdRegistry.Register<TypedLinkModel>(nameof(TypedLinkModel.LinkId));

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
    foreach (var table in new[] { TABLE, DRAFT_TABLE, TYPED_TABLE, TYPED_DRAFT_TABLE, TYPED_LINK_TABLE }) {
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
    // Rows written as the stored form writes them, at a fixed time.
    await connection.ExecuteAsync($$"""
      INSERT INTO {{TYPED_TABLE}} (id, data, metadata, scope, created_at, updated_at, version) VALUES
        ('{{_matchingId}}', '{"OrderId": "{{_matchingId}}", "Title": "{{STRING_FORM}}", "ParentId": null}', '{}', '{}',
          {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_objectFormId}}', '{"OrderId": {"Value": "{{_objectFormId}}"}, "Title": "{{OBJECT_FORM}}", "ParentId": {"Value": "{{_matchingId}}"} }',
          '{}', '{}', {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_otherRowId}}', '{"OrderId": "{{_otherDocumentId}}", "Title": "{{MISMATCHED}}", "ParentId": null}', '{}', '{}',
          {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_refusedVersionId}}', '{"OrderId": "{{_refusedVersionId}}", "Title": "{{REFUSED_VERSION}}", "ParentId": null}', '{}', '{}',
          {{SEEDED_AT}}, {{SEEDED_AT}}, 1);
      INSERT INTO {{TYPED_LINK_TABLE}} (id, data, metadata, scope, created_at, updated_at, version) VALUES
        ('{{_matchingId}}', '{"LinkId": "{{_matchingId}}", "OwnerId": "{{_matchingId}}", "Title": "{{STRING_FORM}}",
          "Links": ["{{_objectFormId}}", {"Value": "{{_otherDocumentId}}"}, "{{_refusedVersionId}}"]}', '{}', '{}',
          {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_objectFormId}}', '{"LinkId": {"Value": "{{_objectFormId}}"}, "OwnerId": {"Value": "{{_objectFormId}}"},
          "Title": "{{OBJECT_FORM}}", "Links": []}', '{}', '{}', {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_otherRowId}}', '{"LinkId": "{{_otherDocumentId}}", "OwnerId": "{{_otherDocumentId}}", "Title": "{{MISMATCHED}}",
          "Links": []}', '{}', '{}', {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_refusedVersionId}}', '{"LinkId": "{{_refusedVersionId}}", "OwnerId": "{{_refusedVersionId}}",
          "Title": "{{REFUSED_VERSION}}", "Links": []}', '{}', '{}', {{SEEDED_AT}}, {{SEEDED_AT}}, 1);
      INSERT INTO {{TYPED_DRAFT_TABLE}} (id, data, metadata, scope, created_at, updated_at, version) VALUES
        ('{{_matchingId}}', '{"DraftId": "{{_matchingId}}", "Title": "{{ASSIGNED}}"}', '{}', '{}', {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_objectFormId}}', '{"DraftId": {"Value": "{{_objectFormId}}"}, "Title": "{{ASSIGNED_IN_THE_OBJECT_FORM}}"}', '{}', '{}',
          {{SEEDED_AT}}, {{SEEDED_AT}}, 1),
        ('{{_otherRowId}}', '{"DraftId": null, "Title": "{{UNASSIGNED}}"}', '{}', '{}', {{SEEDED_AT}}, {{SEEDED_AT}}, 1);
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

    await Assert.That(byString.Select(m => m.Title)).IsEquivalentTo([STRING_FORM]);
    await Assert.That(byObject.Select(m => m.Title)).IsEquivalentTo([OBJECT_FORM]);
  }

  [Test]
  public async Task StrongId_ProjectedSetRead_FindsEachRowAsync() {
    var ids = new List<TestOrderId> { TestOrderId.From(_matchingId), TestOrderId.From(_objectFormId), TestOrderId.From(_otherDocumentId) };
    var found = await _typedModels().Where(x => ids.Contains(x.OrderId)).ToListAsync();

    await Assert.That(found.Select(m => m.Title)).IsEquivalentTo([STRING_FORM, OBJECT_FORM]);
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

    await Assert.That(byLiteral.Select(d => d.Title)).IsEquivalentTo([UNASSIGNED]);
    await Assert.That(byVariable.Select(d => d.Title)).IsEquivalentTo([UNASSIGNED]);
    await Assert.That(bySet.Select(d => d.Title)).IsEquivalentTo([UNASSIGNED]);
    await Assert.That(byValue.Select(d => d.Title)).IsEquivalentTo([ASSIGNED]);
    await Assert.That(byObjectFormValue.Select(d => d.Title)).IsEquivalentTo([ASSIGNED_IN_THE_OBJECT_FORM]);
  }

  /// <summary>A set holding null and a value stays a document search, and finds both the document with no id and the value's.</summary>
  [Test]
  public async Task StrongId_NullableSetHoldingNullAndAValue_FindsBothAsync() {
    var ids = new List<TestOrderId?> { null, TestOrderId.From(_objectFormId) };
    var drafts = _typedContext!.Set<PerspectiveRow<TypedDraftModel>>().Select(r => r.Data);

    var found = await drafts.Where(x => ids.Contains(x.DraftId)).Select(x => x.Title).ToListAsync();

    await Assert.That(found).IsEquivalentTo([UNASSIGNED, ASSIGNED_IN_THE_OBJECT_FORM]);
  }

  /// <summary>A read of a strongly-typed stream id reads the row's id, as the id type (#2423, #3097).</summary>
  [Test]
  public async Task StrongId_ProjectedStreamIdRead_ReadsTheRowIdAsync() {
    var read = await _typedModels().Select(x => new { x.OrderId, x.Title }).ToListAsync();

    await Assert.That(read.Single(r => r.Title == STRING_FORM).OrderId).IsEqualTo(TestOrderId.From(_matchingId));
    await Assert.That(read.Single(r => r.Title == OBJECT_FORM).OrderId).IsEqualTo(TestOrderId.From(_objectFormId));
    await Assert.That(read.Single(r => r.Title == MISMATCHED).OrderId).IsEqualTo(TestOrderId.From(_otherRowId));
  }

  // A row id the id type's version rule refuses is read through the stored form's unchecked load, as the document was
  // before (#3097): a read of r.Id converted to the id type must never call the type's checked conversion from Guid.

  private static TestOrderId _refusedVersion => WhizbangIdValues<TestOrderId>.Load(_refusedVersionId);

  [Test]
  public async Task StrongId_RefusedVersion_ProjectedStreamIdRead_LoadsTheIdUncheckedAsync() {
    var ids = await _typedModels().Select(x => x.OrderId).ToListAsync();

    await Assert.That(ids).Contains(_refusedVersion);
    await Assert.That(ids.Count).IsEqualTo(4);
  }

  [Test]
  public async Task StrongId_RefusedVersion_SortOnTheStreamId_OrdersByTheRowIdAsync() {
    var titles = await _typedModels().Select(x => x.Title).ToListAsync();

    await Assert.That(titles).IsEquivalentTo([STRING_FORM, MISMATCHED, OBJECT_FORM, REFUSED_VERSION], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task StrongId_RefusedVersion_AnonymousProjection_LoadsTheIdUncheckedAsync() {
    var read = await _typedModels().Select(x => new { x.OrderId, x.Title }).ToListAsync();

    await Assert.That(read.Single(r => r.Title == REFUSED_VERSION).OrderId).IsEqualTo(_refusedVersion);
  }

  /// <summary>A final projection EF Core evaluates on the client still reads the id through the mapping, in SQL.</summary>
  [Test]
  public async Task StrongId_RefusedVersion_ClientEvaluatedProjection_LoadsTheIdUncheckedAsync() {
    var labels = await _typedModels().Select(x => _label(x.OrderId, x.Title)).ToListAsync();

    await Assert.That(labels).Contains($"{REFUSED_VERSION}:{_refusedVersionId}");
  }

  private static string _label(TestOrderId id, string title) => $"{title}:{id.ToGuid()}";

  [Test]
  public async Task StrongId_RefusedVersion_EqualityAndSet_FindTheRowAsync() {
    var id = _refusedVersion;
    var ids = new List<TestOrderId> { _refusedVersion };

    var byEquality = await _typedModels().Where(x => x.OrderId == id).Select(x => x.Title).ToListAsync();
    var bySet = await _typedModels().Where(x => ids.Contains(x.OrderId)).Select(x => x.Title).ToListAsync();

    await Assert.That(byEquality).IsEquivalentTo([REFUSED_VERSION]);
    await Assert.That(bySet).IsEquivalentTo([REFUSED_VERSION]);
  }

  // Sets and values that are not a captured value

  /// <summary>
  /// A set that is a query of its own is tested for the row's id too: the rows are those both tests find, so a row whose
  /// document names another id than its row (mismatched) is not returned, as for a Guid stream id.
  /// </summary>
  [Test]
  public async Task StrongId_ContainsOverASubquery_FindsTheRowsByBothTestsAsync() {
    var others = _typedContext!.Set<PerspectiveRow<TypedOrderModel>>();
    var query = _typedModels()
      .Where(x => others.Where(o => o.Data.Title == OBJECT_FORM || o.Data.Title == MISMATCHED).Select(o => o.Data.OrderId).Contains(x.OrderId))
      .Select(x => x.Title);

    var titles = await query.ToListAsync();

    await Assert.That(titles).IsEquivalentTo([OBJECT_FORM]);
    await Assert.That(query.ToQueryString()).Contains($"{EntityFrameworkCoreLineExpectations.StrongIdKey("w")} IN (");
  }

  /// <summary>
  /// A set read from another row of the query (a correlated collection) is tested for the row's id too, and finds the
  /// rows whose ids the collection holds: one storing its id in the object form, and a refused version. The row whose
  /// document names an id the collection holds (as an element in the object form), but whose row id it does not, is
  /// found by neither test together, as for a Guid stream id. The document test reads each row's id in either stored
  /// form (#3100).
  /// </summary>
  [Test]
  public async Task StrongId_ContainsOverACorrelatedCollection_FindsTheLinkedRowsAsync() {
    var others = _typedContext!.Set<PerspectiveRow<TypedLinkModel>>();
    var query = _typedContext.Set<PerspectiveRow<TypedLinkModel>>()
      .Where(r => r.Data.Title == STRING_FORM)
      .SelectMany(r => others.Where(o => r.Data.Links.Contains(o.Data.LinkId)).Select(o => o.Data.Title));

    var titles = await query.ToListAsync();

    await Assert.That(titles).IsEquivalentTo([OBJECT_FORM, REFUSED_VERSION]);
    await Assert.That(query.ToQueryString()).Contains($"to_jsonb({EntityFrameworkCoreLineExpectations.StrongIdKey("w0")})");
  }

  /// <summary>
  /// A strongly-typed id that is no stream id, tested against another row's collection, is answered by the document
  /// alone, and reads each row's id in either stored form (#3100): before, the object form failed the query with 22P02.
  /// </summary>
  [Test]
  public async Task StrongId_NonStreamIdInACorrelatedCollection_ReadsEitherStoredFormAsync() {
    var others = _typedContext!.Set<PerspectiveRow<TypedLinkModel>>();
    var query = _typedContext.Set<PerspectiveRow<TypedLinkModel>>()
      .Where(r => r.Data.Title == STRING_FORM)
      .SelectMany(r => others.Where(o => r.Data.Links.Contains(o.Data.OwnerId)).Select(o => o.Data.Title));

    var titles = await query.ToListAsync();

    await Assert.That(titles).IsEquivalentTo([OBJECT_FORM, MISMATCHED, REFUSED_VERSION]);
    var sql = query.ToQueryString();
    await Assert.That(sql).Contains("to_jsonb(uuid(CASE");
    await Assert.That(sql).DoesNotContain("w0.id");
  }

  /// <summary>
  /// A value read from another row of the query (a correlated subquery), here in the object form, is compared with the
  /// key as its Guid, read in SQL, and finds the row it names.
  /// </summary>
  [Test]
  public async Task StrongId_EqualityWithACorrelatedValue_FindsTheRowItNamesAsync() {
    var others = _typedContext!.Set<PerspectiveRow<TypedOrderModel>>();
    var query = _typedContext.Set<PerspectiveRow<TypedOrderModel>>()
      .Where(r => r.Data.Title == OBJECT_FORM)
      .SelectMany(r => others.Where(o => o.Data.OrderId == r.Data.ParentId).Select(o => o.Data.Title));

    var titles = await query.ToListAsync();

    await Assert.That(titles).IsEquivalentTo([STRING_FORM]);
    await Assert.That(query.ToQueryString()).Contains("w0.id = ");
  }

  /// <summary>A sort on a strongly-typed stream id is served by the primary key's order: the plan has no sort of its own.</summary>
  [Test]
  public async Task StrongId_SortOnTheStreamId_PlansOnThePrimaryKeyAsync() {
    var command = _typedModels().Select(x => x.Title).CreateDbCommand();

    var plan = await _explainAsync(command.CommandText, command.Parameters, verbose: false, seqScanOff: true);

    await Assert.That(plan).Contains($"{TYPED_TABLE}_pkey");
    await Assert.That(plan).DoesNotContain("Sort");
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
