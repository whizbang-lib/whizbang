// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A strongly-typed id inside a perspective document is stored as a UUID string on every context that carries the
/// Whizbang options extension (#2518): top level, nullable and inside a complex collection. Id equality translates to
/// a uuid comparison, <c>Contains</c> over ids to <c>= ANY</c>, and a row an earlier release stored in the object form
/// <c>{"Value": ...}</c> still loads.
/// </summary>
/// <remarks>
/// <see cref="StructuralContext"/> is a context without the extension, Entity Framework's own discovery: the object
/// form, used here as the earlier release's writer.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/WhizbangIdTypeMapping.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "#1954: the [After(Test)] hook disposes them.")]
public class WhizbangIdDocumentStorageTests {
  /// <summary>How a query reads <c>OrderId</c>: the UUID string, or the <c>Value</c> of the object an earlier release stored.</summary>
  private const string _EITHER_FORM_ORDER_ID =
    "uuid(CASE\n    WHEN w.data ->> 'OrderId' LIKE '{%' THEN jsonb_extract_path_text(CAST(w.data ->> 'OrderId' AS jsonb), 'Value')\n    ELSE w.data ->> 'OrderId'\nEND)";
  private string? _databaseName;
  private NpgsqlDataSource? _dataSource;

  public sealed class ProbeLine {
    public TestOrderId LineId { get; set; }
    public int Quantity { get; set; }
  }

  public sealed class ProbeCarrier {
    public TestOrderId CarrierId { get; set; }
  }

  public sealed class ProbeShipment {
    public ProbeCarrier Carrier { get; set; } = new();
  }

  public sealed class ProbeDocument {
    public TestOrderId OrderId { get; set; }
    public TestOrderId? ParentId { get; set; }
    public string Name { get; set; } = "";
    public List<ProbeLine> Lines { get; set; } = [];
    public ProbeShipment Shipment { get; set; } = new();
  }

  public sealed class ListDocument {
    public List<TestOrderId> OrderIds { get; set; } = [];
  }

  public sealed class ListRow {
    public Guid Id { get; set; }
    public ListDocument Data { get; set; } = new();
  }

  public sealed class ProbeRow {
    public Guid Id { get; set; }
    public ProbeDocument Data { get; set; } = new();
  }

  /// <summary>A document whose id is a public field rather than a property.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1051:Do not declare visible instance fields", Justification = "The id is a field on purpose: the convention maps a field-backed id too.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1104:Fields should not have public accessibility", Justification = "The id is a field on purpose: the convention maps a field-backed id too.")]
  public sealed class FieldDocument {
    public TestOrderId OrderId;
    public string Name { get; set; } = "";
  }

  public sealed class FieldRow {
    public Guid Id { get; set; }
    public FieldDocument Data { get; set; } = new();
  }

  /// <summary>A hand-written context mapping a document whose id is a field, calling the convention as a generated context does.</summary>
  private sealed class FieldConventionContext(DbContextOptions options) : DbContext(options) {
    public DbSet<FieldRow> Rows => Set<FieldRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<FieldRow>(entity => {
        entity.ToTable("wh_per_probe_field");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexProperty(x => x.OrderId);
        });
      });
      WhizbangIdConvention.Apply(modelBuilder, this);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      WhizbangIdConvention.Configure(optionsBuilder);
  }

  private abstract class ProbeContext(DbContextOptions options) : DbContext(options) {
    public DbSet<ProbeRow> Rows => Set<ProbeRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => _configure(modelBuilder);

    protected static void _configure(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<ProbeRow>(entity => {
        entity.ToTable("wh_per_probe");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          d.ComplexCollection(x => x.Lines);
          d.ComplexProperty(x => x.Shipment, shipment => shipment.ComplexProperty(x => x.Carrier));
        });
      });
  }

  /// <summary>A document holding a collection of ids, on a model of its own.</summary>
  private abstract class ListContext(DbContextOptions options) : DbContext(options) {
    public DbSet<ListRow> Rows => Set<ListRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => _configure(modelBuilder);

    protected static void _configure(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<ListRow>(entity => {
        entity.ToTable("wh_per_probe_list");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
      });
  }

  /// <summary>The list model on a context carrying the Whizbang options extension.</summary>
  private sealed class WhizbangListContext(DbContextOptions options) : ListContext(options);

  /// <summary>The list model on a context without the extension that calls <see cref="WhizbangIdConvention.Apply"/>.</summary>
  private sealed class ConventionListContext(DbContextOptions options) : ListContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _configure(modelBuilder);
      WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  /// <summary>The list model mapped as a scalar <c>jsonb</c> column with <see cref="PerspectiveDocumentSerialization.ConverterFor{T}"/> (#3096).</summary>
  private sealed class PolymorphicListContext(DbContextOptions options) : ListContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<ListRow>(entity => {
        entity.ToTable("wh_per_probe_list");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.Data).HasColumnName("data").HasColumnType("jsonb")
          .HasConversion(PerspectiveDocumentSerialization.ConverterFor<ListDocument>());
      });
  }

  private sealed class StructuralContext(DbContextOptions options) : ProbeContext(options);

  /// <summary>The same model on a context carrying the Whizbang options extension, as every perspective context does.</summary>
  private sealed class WhizbangContext(DbContextOptions options) : ProbeContext(options);

  /// <summary>
  /// The same model mapped as a scalar <c>jsonb</c> column with <see cref="PerspectiveDocumentSerialization.ConverterFor{T}"/>,
  /// the mapping generated for a perspective model with polymorphic members (#3096).
  /// </summary>
  private sealed class PolymorphicWhizbangContext(DbContextOptions options) : ProbeContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<ProbeRow>(entity => {
        entity.ToTable("wh_per_probe");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.Data).HasColumnName("data").HasColumnType("jsonb")
          .HasConversion(PerspectiveDocumentSerialization.ConverterFor<ProbeDocument>());
      });
  }

  /// <summary>
  /// The same model on a context without the extension that calls <see cref="WhizbangIdConvention.Apply"/>, as every
  /// generated context's <c>OnModelCreating</c> does: a pooled factory registered by hand, for example.
  /// </summary>
  private sealed class ConventionContext(DbContextOptions options) : ProbeContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _configure(modelBuilder);
      WhizbangIdConvention.Apply(modelBuilder, this);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      WhizbangIdConvention.Configure(optionsBuilder);
  }

  /// <summary>A context whose provider its own <c>OnConfiguring</c> sets, before the convention's <c>Configure</c>.</summary>
  private sealed class ProviderInOnConfiguringContext(DbContextOptions options, NpgsqlDataSource dataSource) : ProbeContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _configure(modelBuilder);
      WhizbangIdConvention.Apply(modelBuilder, this);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) {
      // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
      optionsBuilder.UseNpgsql(dataSource).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
      WhizbangIdConvention.Configure(optionsBuilder);
    }
  }

  /// <summary>A hand-written context that calls the convention on its model but never <c>Configure</c>.</summary>
  private sealed class UnconfiguredConventionContext(DbContextOptions options) : ProbeContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _configure(modelBuilder);
      WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  /// <summary>A context that calls both, built by a pooled factory, whose options <c>OnConfiguring</c> cannot change.</summary>
  private sealed class PooledConventionContext(DbContextOptions<PooledConventionContext> options) : ProbeContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _configure(modelBuilder);
      WhizbangIdConvention.Apply(modelBuilder, this);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      WhizbangIdConvention.Configure(optionsBuilder);
  }

  [Test]
  public async Task Convention_WithoutTheExtension_WritesScalarsReadsBothFormsAndTranslatesAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var orderId = TestOrderId.New();
    var parentId = TestOrderId.New();
    var lineId = TestOrderId.New();
    var old = _row(orderId, parentId, lineId);
    await using (var write = _context(o => new StructuralContext(o))) {
      write.Rows.Add(old);
      await write.SaveChangesAsync();
    }

    await using var db = _context(o => new ConventionContext(o));
    var loaded = await db.Rows.AsNoTracking().SingleAsync(r => r.Id == old.Id);
    await Assert.That(loaded.Data.OrderId).IsEqualTo(orderId);
    await Assert.That(loaded.Data.ParentId).IsEqualTo(parentId);
    await Assert.That(loaded.Data.Lines[0].LineId).IsEqualTo(lineId);

    var fresh = _row(TestOrderId.New(), null, TestOrderId.New());
    db.Rows.Add(fresh);
    await db.SaveChangesAsync();
    var stored = await _storedTextAsync(fresh.Id);
    await Assert.That(stored).Contains($"\"OrderId\": \"{fresh.Data.OrderId.Value}\"");
    await Assert.That(stored).Contains($"\"LineId\": \"{fresh.Data.Lines[0].LineId.Value}\"");
    await Assert.That(stored).Contains("\"ParentId\": null");

    var wanted = new[] { fresh.Data.OrderId };
    await Assert.That(db.Rows.Where(r => wanted.Contains(r.Data.OrderId)).ToQueryString()).Contains("= ANY (@wanted)");
  }

  [Test]
  public async Task Whizbang_ReadsTheObjectFormAndWritesTheScalarAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var orderId = TestOrderId.New();
    var lineId = TestOrderId.New();
    var parentId = TestOrderId.New();
    var old = _row(orderId, parentId, lineId);
    await using (var write = _context(o => new StructuralContext(o))) {
      write.Rows.Add(old);
      await write.SaveChangesAsync();
    }

    await using var db = _context(o => new WhizbangContext(o));
    var loaded = await db.Rows.SingleAsync(r => r.Id == old.Id);
    await Assert.That(loaded.Data.OrderId).IsEqualTo(orderId);
    await Assert.That(loaded.Data.ParentId).IsEqualTo(parentId);
    await Assert.That(loaded.Data.Lines[0].LineId).IsEqualTo(lineId);

    var fresh = _row(TestOrderId.New(), null, TestOrderId.New());
    db.Rows.Add(fresh);
    await db.SaveChangesAsync();
    var stored = await _storedTextAsync(fresh.Id);
    await Assert.That(stored).DoesNotContain("\"Value\"");

    // A query that compares the id reads it in either form, so the object-form row is found rather than failing the
    // statement (Whizbang_EveryIdQueryFindsARowStillInTheObjectFormAsync covers every query shape).
    var query = db.Rows.AsNoTracking().Where(r => r.Data.OrderId == orderId);
    await Assert.That(await query.CountAsync()).IsEqualTo(1);
  }

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("strong_id_doc")).Name;
    var connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      IncludeErrorDetail = true,
    }.ConnectionString;
    _dataSource = new NpgsqlDataSourceBuilder(connectionString).Build();

    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var create = new NpgsqlCommand(
      "CREATE TABLE wh_per_probe (id uuid PRIMARY KEY, data jsonb NOT NULL); CREATE TABLE wh_per_probe_list (id uuid PRIMARY KEY, data jsonb NOT NULL); "
      + "CREATE TABLE wh_per_probe_field (id uuid PRIMARY KEY, data jsonb NOT NULL)",
      connection);
    await create.ExecuteNonQueryAsync();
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

  private T _context<T>(Func<DbContextOptions, T> create, SqlCapture? capture = null) where T : DbContext {
    var whizbang = typeof(T) == typeof(WhizbangContext)
      || typeof(T) == typeof(WhizbangListContext)
      || typeof(T) == typeof(PolymorphicWhizbangContext)
      || typeof(T) == typeof(PolymorphicListContext);
    var builder = new DbContextOptionsBuilder();
    if (capture is not null) {
      builder.AddInterceptors(capture);
    }
    var options = builder
      .UseNpgsql(_dataSource!, npgsql => {
        if (whizbang) {
          npgsql.UseWhizbangFunctions();
        }
      })
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    return create(options);
  }

  /// <summary>The text of every statement a context runs that returns no rows: an ExecuteUpdate or ExecuteDelete.</summary>
  private sealed class SqlCapture : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor {
    public List<string> Statements { get; } = [];

    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
        System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
        Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) {
      Statements.Add(command.CommandText);
      return ValueTask.FromResult(result);
    }
  }

  private static ProbeRow _row(TestOrderId orderId, TestOrderId? parentId, TestOrderId lineId, TestOrderId? carrierId = null) => new() {
    Id = Guid.CreateVersion7(),
    Data = new ProbeDocument {
      OrderId = orderId,
      ParentId = parentId,
      Name = "probe",
      Lines = [new ProbeLine { LineId = lineId, Quantity = 2 }],
      Shipment = new ProbeShipment { Carrier = new ProbeCarrier { CarrierId = carrierId ?? TestOrderId.New() } },
    },
  };

  private async Task<string> _storedTextAsync(Guid rowId) {
    await using var connection = await _dataSource!.OpenConnectionAsync();
    await using var select = new NpgsqlCommand("SELECT data::text FROM wh_per_probe WHERE id = @id", connection);
    select.Parameters.AddWithValue("id", rowId);
    return (string)(await select.ExecuteScalarAsync())!;
  }

  [Test]
  public async Task Structural_WritesTheObjectFormAsync() {
    await using var db = _context(o => new StructuralContext(o));
    var orderId = TestOrderId.New();
    var row = _row(orderId, null, TestOrderId.New());
    db.Rows.Add(row);
    await db.SaveChangesAsync();

    var stored = await _storedTextAsync(row.Id);

    await Assert.That(stored).Contains($"\"OrderId\": {{\"Value\": \"{orderId.Value}\"}}");
  }

  /// <summary>
  /// What a release before #2518 does with a row in the UUID-string form: its Entity Framework mapping, the object form,
  /// cannot materialize it. So the stored-form rewrite waits while such a release is live
  /// (<c>StrongIdScalarRewriteIntegrationTests.TheRewrite_WaitsWhileAnOlderReleaseIsLive_AndRunsOnceNoneIsAsync</c>).
  /// </summary>
  [Test]
  public async Task Structural_CannotReadARowInTheUuidStringFormAsync() {
    var row = _row(TestOrderId.New(), null, TestOrderId.New());
    using (StrongIdDocumentForms.ScopeTo(uuidString: true))
    await using (var current = _context(o => new WhizbangContext(o))) {
      current.Rows.Add(row);
      await current.SaveChangesAsync();
    }
    await using var earlier = _context(o => new StructuralContext(o));

    await Assert.That(async () => await earlier.Rows.AsNoTracking().Where(r => r.Id == row.Id).ToListAsync())
      .Throws<InvalidOperationException>().WithMessageContaining("Invalid token type: 'String'");
  }

  /// <summary>
  /// While the fleet's gate is closed this release writes the object form, which the earlier release's mapping reads: a
  /// row written during a rolling deploy is readable by every instance (#2518).
  /// </summary>
  [Test]
  public async Task Whizbang_WhileTheGateIsClosed_WritesTheObjectForm_WhichTheEarlierReleaseReadsAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: false);
    var row = _row(TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    await using (var current = _context(o => new WhizbangContext(o))) {
      current.Rows.Add(row);
      await current.SaveChangesAsync();
    }
    await using var earlier = _context(o => new StructuralContext(o));

    var read = await earlier.Rows.AsNoTracking().Where(r => r.Id == row.Id).SingleAsync();

    await Assert.That(await _storedTextAsync(row.Id)).Contains($"\"OrderId\": {{\"Value\": \"{row.Data.OrderId.Value}\"}}");
    await Assert.That(read.Data.OrderId).IsEqualTo(row.Data.OrderId);
    await Assert.That(read.Data.ParentId).IsEqualTo(row.Data.ParentId);
  }

  [Test]
  public async Task Whizbang_WritesEveryIdAsAUuidStringAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    await using var db = _context(o => new WhizbangContext(o));
    var orderId = TestOrderId.New();
    var parentId = TestOrderId.New();
    var lineId = TestOrderId.New();
    var row = _row(orderId, parentId, lineId);
    db.Rows.Add(row);
    await db.SaveChangesAsync();

    var stored = await _storedTextAsync(row.Id);

    await Assert.That(stored).Contains($"\"OrderId\": \"{orderId.Value}\"");
    await Assert.That(stored).Contains($"\"ParentId\": \"{parentId.Value}\"");
    await Assert.That(stored).Contains($"\"LineId\": \"{lineId.Value}\"");
    await Assert.That(stored).DoesNotContain("\"Value\"");
  }

  [Test]
  public async Task Whizbang_RoundTripsIncludingANullIdAsync() {
    var orderId = TestOrderId.New();
    var lineId = TestOrderId.New();
    var row = _row(orderId, null, lineId);
    await using (var write = _context(o => new WhizbangContext(o))) {
      write.Rows.Add(row);
      await write.SaveChangesAsync();
    }

    await using var read = _context(o => new WhizbangContext(o));
    var loaded = await read.Rows.AsNoTracking().SingleAsync(r => r.Id == row.Id);

    await Assert.That(loaded.Data.OrderId).IsEqualTo(orderId);
    await Assert.That(loaded.Data.ParentId).IsNull();
    await Assert.That(loaded.Data.Lines[0].LineId).IsEqualTo(lineId);
  }

  [Test]
  public async Task Whizbang_IdEqualityTranslatesAndMatchesAsync() {
    var orderId = TestOrderId.New();
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.Add(_row(orderId, null, TestOrderId.New()));
    db.Rows.Add(_row(TestOrderId.New(), null, TestOrderId.New()));
    await db.SaveChangesAsync();

    var query = db.Rows.AsNoTracking().Where(r => r.Data.OrderId == orderId);
    var sql = query.ToQueryString();
    var matched = await query.ToListAsync();

    await Assert.That(sql).Contains(_EITHER_FORM_ORDER_ID);

    await Assert.That(matched).Count().IsEqualTo(1);
    await Assert.That(matched[0].Data.OrderId).IsEqualTo(orderId);
  }

  [Test]
  public async Task Whizbang_NullableIdEqualityTranslatesAndMatchesAsync() {
    var parentId = TestOrderId.New();
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.Add(_row(TestOrderId.New(), parentId, TestOrderId.New()));
    db.Rows.Add(_row(TestOrderId.New(), null, TestOrderId.New()));
    await db.SaveChangesAsync();

    var query = db.Rows.AsNoTracking().Where(r => r.Data.ParentId == parentId);

    await Assert.That(await query.CountAsync()).IsEqualTo(1);
  }

  [Test]
  public async Task Whizbang_ContainsOverIdsTranslatesAndMatchesAsync() {
    var first = TestOrderId.New();
    var second = TestOrderId.New();
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.Add(_row(first, null, TestOrderId.New()));
    db.Rows.Add(_row(second, null, TestOrderId.New()));
    db.Rows.Add(_row(TestOrderId.New(), null, TestOrderId.New()));
    await db.SaveChangesAsync();

    var wanted = new[] { first, second };
    var query = db.Rows.AsNoTracking().Where(r => wanted.Contains(r.Data.OrderId));

    await Assert.That(query.ToQueryString()).Contains($"{_EITHER_FORM_ORDER_ID} = ANY (@wanted)");

    await Assert.That(await query.CountAsync()).IsEqualTo(2);
  }

  /// <summary>Entity Framework's own discovery, the object form, cannot translate Contains over ids (#2084).</summary>
  [Test]
  public async Task Structural_ContainsOverIdsDoesNotTranslateAsync() {
    await using var db = _context(o => new StructuralContext(o));
    var wanted = new[] { TestOrderId.New() };

    var query = db.Rows.AsNoTracking().Where(r => wanted.Contains(r.Data.OrderId));

    await Assert.That(() => query.ToQueryString()).Throws<InvalidOperationException>();
  }

  /// <summary>
  /// A query on the id's <c>Value</c> no longer translates: inside a document the id is a scalar, so <c>Value</c> is not
  /// a mapped member. Compare the id itself (#2518, breaking).
  /// </summary>
  [Test]
  public async Task Whizbang_QueryOnTheIdsValueDoesNotTranslateAsync() {
    await using var db = _context(o => new WhizbangContext(o));
    var wanted = TestOrderId.New().Value;

    var query = db.Rows.AsNoTracking().Where(r => r.Data.OrderId.Value == wanted);

    await Assert.That(() => query.ToQueryString()).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task Whizbang_NullableIdComparedWithNullTranslatesAndMatchesAsync() {
    var parentId = TestOrderId.New();
    await using var db = _context(o => new WhizbangContext(o));
    var withParent = _row(TestOrderId.New(), parentId, TestOrderId.New());
    var withoutParent = _row(TestOrderId.New(), null, TestOrderId.New());
    db.Rows.AddRange(withParent, withoutParent);
    await db.SaveChangesAsync();
    TestOrderId? none = null;
    TestOrderId? some = parentId;

    var isNull = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId == null).Select(r => r.Id).ToListAsync();
    var isNotNull = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId != null).Select(r => r.Id).ToListAsync();
    var equalsNullVariable = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId == none).Select(r => r.Id).ToListAsync();
    var equalsVariable = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId == some).Select(r => r.Id).ToListAsync();

    await Assert.That(isNull).IsEquivalentTo([withoutParent.Id]);
    await Assert.That(isNotNull).IsEquivalentTo([withParent.Id]);
    await Assert.That(equalsNullVariable).IsEquivalentTo([withoutParent.Id]);
    await Assert.That(equalsVariable).IsEquivalentTo([withParent.Id]);
  }

  /// <summary>
  /// A context without the extension, mapped by the convention alone, reads and queries a row the atomic upsert wrote,
  /// including an id two levels down, and writes the same document itself.
  /// </summary>
  [Test]
  public async Task Convention_ReadsQueriesAndWritesTheAtomicUpsertsBytesAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var carrierId = TestOrderId.New();
    var row = _row(TestOrderId.New(), TestOrderId.New(), TestOrderId.New(), carrierId);
    var upsertOptions = PerspectiveDocumentSerialization.Options;
    var upsertJson = System.Text.Json.JsonSerializer.Serialize(row.Data, upsertOptions);
    await using (var connection = await _dataSource!.OpenConnectionAsync())
    await using (var insert = new NpgsqlCommand("INSERT INTO wh_per_probe (id, data) VALUES (@id, CAST(@data AS jsonb))", connection)) {
      insert.Parameters.AddWithValue("id", row.Id);
      insert.Parameters.AddWithValue("data", upsertJson);
      await insert.ExecuteNonQueryAsync();
    }

    await using var db = _context(o => new ConventionContext(o));
    var loaded = await db.Rows.AsNoTracking().SingleAsync(r => r.Id == row.Id);
    var query = db.Rows.AsNoTracking().Where(r => r.Data.Shipment.Carrier.CarrierId == carrierId);

    await Assert.That(upsertJson).Contains($"\"CarrierId\":\"{carrierId.Value}\"");
    await Assert.That(loaded.Data.OrderId).IsEqualTo(row.Data.OrderId);
    await Assert.That(loaded.Data.ParentId).IsEqualTo(row.Data.ParentId);
    await Assert.That(loaded.Data.Lines[0].LineId).IsEqualTo(row.Data.Lines[0].LineId);
    await Assert.That(loaded.Data.Shipment.Carrier.CarrierId).IsEqualTo(carrierId);
    await Assert.That(query.ToQueryString()).Contains("uuid(CASE");
    await Assert.That(await query.Select(r => r.Id).ToListAsync()).IsEquivalentTo([row.Id]);

    // Every id set: a null member is the one difference, pinned on its own below.
    var written = _row(TestOrderId.New(), TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    db.Rows.Add(written);
    await db.SaveChangesAsync();
    await using var compare = await _dataSource!.OpenConnectionAsync();
    await using var same = new NpgsqlCommand("SELECT data = CAST(@upsert AS jsonb) FROM wh_per_probe WHERE id = @id", compare);
    same.Parameters.AddWithValue("id", written.Id);
    same.Parameters.AddWithValue("upsert", System.Text.Json.JsonSerializer.Serialize(written.Data, upsertOptions));
    await Assert.That((bool)(await same.ExecuteScalarAsync())!).IsTrue()
      .Because("the convention's writer and the atomic upsert must store the same document");
  }

  /// <summary>
  /// The one difference between the two writers: the atomic upsert leaves a null id out of the document, where Entity
  /// Framework writes the key with <c>null</c>. Both read back as null and both match a null comparison.
  /// </summary>
  [Test]
  public async Task Convention_ANullIdIsLeftOutByTheUpsertAndWrittenAsNullByEntityFrameworkAsync() {
    var byUpsert = _row(TestOrderId.New(), null, TestOrderId.New());
    var upsertJson = System.Text.Json.JsonSerializer.Serialize(byUpsert.Data, PerspectiveDocumentSerialization.Options);
    await using (var connection = await _dataSource!.OpenConnectionAsync())
    await using (var insert = new NpgsqlCommand("INSERT INTO wh_per_probe (id, data) VALUES (@id, CAST(@data AS jsonb))", connection)) {
      insert.Parameters.AddWithValue("id", byUpsert.Id);
      insert.Parameters.AddWithValue("data", upsertJson);
      await insert.ExecuteNonQueryAsync();
    }
    await using var db = _context(o => new ConventionContext(o));
    var byEntityFramework = _row(TestOrderId.New(), null, TestOrderId.New());
    db.Rows.Add(byEntityFramework);
    await db.SaveChangesAsync();

    var loaded = await db.Rows.AsNoTracking().Select(r => new { r.Id, r.Data.ParentId }).ToListAsync();
    var matched = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId == null).Select(r => r.Id).ToListAsync();

    await Assert.That(upsertJson).DoesNotContain("ParentId");
    await Assert.That(await _storedTextAsync(byEntityFramework.Id)).Contains("\"ParentId\": null");
    await Assert.That(loaded.All(r => r.ParentId is null)).IsTrue();
    await Assert.That(matched).IsEquivalentTo([byUpsert.Id, byEntityFramework.Id]);
  }

  /// <summary>
  /// A collection of ids with the extension is a JSON array of UUID strings, and <c>Contains</c> over it translates.
  /// </summary>
  [Test]
  public async Task Whizbang_ListOfIdsIsAnArrayOfUuidStringsAndContainsTranslatesAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var first = TestOrderId.New();
    var second = TestOrderId.New();
    await using var db = _context(o => new WhizbangListContext(o));
    var row = new ListRow { Id = Guid.CreateVersion7(), Data = new ListDocument { OrderIds = [first, second] } };
    db.Rows.Add(row);
    db.Rows.Add(new ListRow { Id = Guid.CreateVersion7(), Data = new ListDocument { OrderIds = [TestOrderId.New()] } });
    await db.SaveChangesAsync();

    await using var connection = await _dataSource!.OpenConnectionAsync();
    await using var select = new NpgsqlCommand("SELECT data::text FROM wh_per_probe_list WHERE id = @id", connection);
    select.Parameters.AddWithValue("id", row.Id);
    var stored = (string)(await select.ExecuteScalarAsync())!;
    var matched = await db.Rows.AsNoTracking().Where(r => r.Data.OrderIds.Contains(second)).Select(r => r.Id).ToListAsync();

    await Assert.That(stored).Contains($"\"OrderIds\": [\"{first.Value}\", \"{second.Value}\"]");
    await Assert.That(matched).IsEquivalentTo([row.Id]);
  }

  /// <summary>
  /// The convention leaves a collection of ids as Entity Framework discovers it, and on a context without the extension
  /// Entity Framework cannot build that model: a collection of ids needs the extension.
  /// </summary>
  [Test]
  public async Task Convention_ListOfIdsCannotBuildTheModelAsync() {
    await using var db = _context(o => new ConventionListContext(o));

    await Assert.That(() => db.Model).Throws<InvalidOperationException>();
  }

  /// <summary>
  /// A row still in the object form an earlier release wrote, which the stored-form rewrite has not reached or which an
  /// instance of that release wrote after the rewrite settled, is found by every query that reads an id in SQL (#2518).
  /// </summary>
  [Test]
  public async Task Whizbang_EveryIdQueryFindsARowStillInTheObjectFormAsync() {
    var orderId = TestOrderId.New();
    var parentId = TestOrderId.New();
    var lineId = TestOrderId.New();
    var carrierId = TestOrderId.New();
    var old = _row(orderId, parentId, lineId, carrierId);
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(old);
      structural.Rows.Add(_row(TestOrderId.New(), null, TestOrderId.New()));
      await structural.SaveChangesAsync();
    }
    await Assert.That(await _storedTextAsync(old.Id)).Contains("\"OrderId\": {\"Value\"");
    await using var db = _context(o => new WhizbangContext(o));
    var rows = db.Rows.AsNoTracking();
    var wanted = new[] { orderId };
    TestOrderId? parent = parentId;

    await Assert.That(await rows.Where(r => r.Data.OrderId == orderId).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await rows.Where(r => r.Data.ParentId == parent).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await rows.Where(r => wanted.Contains(r.Data.OrderId)).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await rows.Where(r => r.Data.Shipment.Carrier.CarrierId == carrierId).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await rows.Where(r => r.Data.Lines.Any(l => l.LineId == lineId)).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await rows.Where(r => r.Id == old.Id).Select(r => r.Data.ParentId).SingleAsync()).IsEqualTo(parent);

    // Polymorphic perspective mapping (scalar jsonb column with ValueConverter) (#3096).
    await using var polyDb = _context(o => new PolymorphicWhizbangContext(o));
    var polyRows = polyDb.Rows.AsNoTracking();
    await Assert.That(await polyRows.Where(r => r.Data.OrderId == orderId).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await polyRows.Where(r => r.Data.ParentId == parent).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await polyRows.Where(r => wanted.Contains(r.Data.OrderId)).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await polyRows.Where(r => r.Data.Shipment.Carrier.CarrierId == carrierId).Select(r => r.Id).ToListAsync()).IsEquivalentTo([old.Id]);
    await Assert.That(await polyRows.Where(r => r.Id == old.Id).Select(r => r.Data.ParentId).SingleAsync()).IsEqualTo(parent);
    await Assert.That(await polyRows.Where(r => r.Id == old.Id).Select(r => r.Data.OrderId).SingleAsync()).IsEqualTo(orderId);
  }

  /// <summary>
  /// Ordering by an id sorts by the id itself whichever form a row holds it in, ascending and descending, with a null id
  /// where PostgreSQL puts one: last ascending, first descending (#2518). The object-form row holds the lowest ids, so a
  /// sort on the stored text, where <c>{</c> follows every hex digit, would put it last.
  /// </summary>
  [Test]
  public async Task Whizbang_OrderingByAnIdSortsRowsInEitherStoredFormAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    // Minted in order, so each is lower than the next.
    var (lowOrder, middleOrder, highOrder) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    var (lowParent, highParent) = (TestOrderId.New(), TestOrderId.New());
    var old = _row(lowOrder, lowParent, TestOrderId.New());
    var orphan = _row(middleOrder, null, TestOrderId.New());
    var current = _row(highOrder, highParent, TestOrderId.New());
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(old);
      await structural.SaveChangesAsync();
    }
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.AddRange(orphan, current);
    await db.SaveChangesAsync();
    await Assert.That(await _storedTextAsync(old.Id)).Contains("\"OrderId\": {\"Value\"");
    await Assert.That(await _storedTextAsync(current.Id)).Contains($"\"OrderId\": \"{highOrder.Value}\"");
    var rows = db.Rows.AsNoTracking();

    var byOrder = await rows.OrderBy(r => r.Data.OrderId).Select(r => r.Id).ToListAsync();
    var byOrderDescending = await rows.OrderByDescending(r => r.Data.OrderId).Select(r => r.Id).ToListAsync();
    var byParent = await rows.OrderBy(r => r.Data.ParentId).Select(r => r.Id).ToListAsync();
    var byParentDescending = await rows.OrderByDescending(r => r.Data.ParentId).Select(r => r.Id).ToListAsync();

    await Assert.That(byOrder).IsEquivalentTo([old.Id, orphan.Id, current.Id], CollectionOrdering.Matching);
    await Assert.That(byOrderDescending).IsEquivalentTo([current.Id, orphan.Id, old.Id], CollectionOrdering.Matching);
    await Assert.That(byParent).IsEquivalentTo([old.Id, current.Id, orphan.Id], CollectionOrdering.Matching);
    await Assert.That(byParentDescending).IsEquivalentTo([orphan.Id, current.Id, old.Id], CollectionOrdering.Matching);
  }

  /// <summary>
  /// ExecuteUpdate sets an id inside a document as its UUID string, through a plain jsonb path rather than the expression
  /// that reads either form, and an id predicate in it matches rows in both forms; the row reads back (#2518).
  /// </summary>
  [Test]
  public async Task Whizbang_ExecuteUpdateSetsAnIdAsAUuidString_AndItsIdPredicateMatchesBothFormsAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var (oldOrder, currentOrder, newOrder, newParent) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    var old = _row(oldOrder, null, TestOrderId.New());
    var current = _row(currentOrder, null, TestOrderId.New());
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(old);
      await structural.SaveChangesAsync();
    }
    var capture = new SqlCapture();
    await using var db = _context(o => new WhizbangContext(o), capture);
    db.Rows.Add(current);
    await db.SaveChangesAsync();
    capture.Statements.Clear();
    TestOrderId? parent = newParent;

    var both = await db.Rows.Where(r => r.Data.OrderId == oldOrder || r.Data.OrderId == currentOrder)
      .ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.ParentId, parent));
    var one = await db.Rows.Where(r => r.Data.OrderId == oldOrder)
      .ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.OrderId, newOrder));

    await Assert.That(both).IsEqualTo(2);
    await Assert.That(one).IsEqualTo(1);
    var setter = string.Join("\n", capture.Statements);
    // A plain jsonb path: the Npgsql provider 10 (EF Core 10, net10.0) writes jsonb_set, the provider 11 (EF Core 11,
    // net11.0) jsonb_set_lax, which sets a null value as JSON null (#3167). Either is the setter this test is about.
    await Assert.That(setter).Matches(@"SET data = jsonb_set(_lax)?\(").Because(setter);
    await Assert.That(setter).DoesNotContain("SET data = CASE").Because(setter);
    await Assert.That(await _storedTextAsync(old.Id)).Contains($"\"OrderId\": \"{newOrder.Value}\"");
    await Assert.That(await _storedTextAsync(old.Id)).Contains($"\"ParentId\": \"{newParent.Value}\"");
    await Assert.That(await _storedTextAsync(current.Id)).Contains($"\"ParentId\": \"{newParent.Value}\"");
    var reread = await db.Rows.AsNoTracking().Where(r => r.Id == old.Id).Select(r => new { r.Data.OrderId, r.Data.ParentId }).SingleAsync();
    await Assert.That(reread.OrderId).IsEqualTo(newOrder);
    await Assert.That(reread.ParentId).IsEqualTo(parent);
  }

  /// <summary>
  /// While the fleet's gate is closed, ExecuteUpdate sets an id inside a document in the object form, the same as
  /// SaveChanges, so an instance of an earlier release still reads the row; a null id is set as JSON null (#2518).
  /// </summary>
  [Test]
  public async Task Whizbang_ExecuteUpdateWhileTheGateIsClosed_SetsAnIdInTheObjectFormAsync() =>
    await _executeUpdateWhileTheGateIsClosedAsync(capture => _context(o => new WhizbangContext(o), capture));

  /// <summary>
  /// The same on a hand-written context without the extension that calls the convention as a generated context does: its
  /// <c>OnConfiguring</c> gives it the query postprocessor that sets the form (#2518).
  /// </summary>
  [Test]
  public async Task Convention_ExecuteUpdateWhileTheGateIsClosed_SetsAnIdInTheObjectFormAsync() =>
    await _executeUpdateWhileTheGateIsClosedAsync(capture => _context(o => new ConventionContext(o), capture));

  /// <summary>
  /// The same on a context whose options name no provider until its own <c>OnConfiguring</c> sets one, as a generated
  /// context's <c>OnConfiguringExtended</c> would: the convention's <c>Configure</c> runs after it, so it sees the provider
  /// and adds the postprocessor (#2518).
  /// </summary>
  [Test]
  public async Task Convention_AProviderSetBeforeConfigureInOnConfiguring_GetsThePostprocessorAsync() =>
    await _executeUpdateWhileTheGateIsClosedAsync(capture => new ProviderInOnConfiguringContext(
      new DbContextOptionsBuilder().AddInterceptors(capture)
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options,
      _dataSource!));

  /// <summary>
  /// A context the convention could not reach (one that never calls <c>Configure</c>, or a pooled context whose options
  /// are frozen before <c>OnConfiguring</c>) fails when its model is built, naming the fix, rather than let an
  /// <c>ExecuteUpdate</c> write an id in a form the fleet cannot read yet (#2518).
  /// </summary>
  [Test]
  public async Task Convention_OnOptionsWithoutThePostprocessor_FailsWhenTheModelIsBuiltAsync() {
    await using var unconfigured = _context(o => new UnconfiguredConventionContext(o));
    var pooled = new Microsoft.EntityFrameworkCore.Infrastructure.PooledDbContextFactory<PooledConventionContext>(
      new DbContextOptionsBuilder<PooledConventionContext>().UseNpgsql(_dataSource!)
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options);

    var neverConfigured = Assert.Throws<InvalidOperationException>(() => _ = unconfigured.Model);
    var frozen = Assert.Throws<InvalidOperationException>(() => {
      using var fromPool = pooled.CreateDbContext();
      _ = fromPool.Model;
    });

    await Assert.That(neverConfigured.Message).Contains(nameof(UnconfiguredConventionContext)).And.Contains("UseWhizbangFunctions()");
    await Assert.That(frozen.Message).Contains("pooled");
  }

  /// <summary>
  /// An application's own query postprocessor, derived from Whizbang's as the startup failure says: its options replace
  /// the factory with one derived from <c>ContainmentPostprocessorFactory</c>, the model builds, and both its own step and
  /// Whizbang's run, so an <c>ExecuteUpdate</c> still sets an id in the form the fleet reads (#2518).
  /// </summary>
  [Test]
  public async Task Convention_AQueryPostprocessorDerivedFromWhizbangs_RunsBesideItAsync() {
    var before = CountingPostprocessor.Processed;

    await _executeUpdateWhileTheGateIsClosedAsync(capture => new ConventionContext(
      new DbContextOptionsBuilder().AddInterceptors(capture)
        .UseNpgsql(_dataSource!)
        .ReplaceService<Microsoft.EntityFrameworkCore.Query.IQueryTranslationPostprocessorFactory, CountingPostprocessorFactory>()
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options));

    await Assert.That(CountingPostprocessor.Processed).IsGreaterThan(before).Because("the application's own step ran too");
  }

  /// <summary>
  /// Options that replace the query postprocessor with one not derived from Whizbang's fail when the model is built, and
  /// the message names the supported way to keep both, rather than only the extension, which would replace theirs (#2518).
  /// </summary>
  [Test]
  public async Task Convention_AnUnrelatedQueryPostprocessor_FailsNamingHowToDeriveFromWhizbangsAsync() {
    await using var context = new ConventionContext(new DbContextOptionsBuilder()
      .UseNpgsql(_dataSource!)
      .ReplaceService<Microsoft.EntityFrameworkCore.Query.IQueryTranslationPostprocessorFactory, OwnPostprocessorFactory>()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    var refused = Assert.Throws<InvalidOperationException>(() => _ = context.Model);

    await Assert.That(refused.Message).Contains(nameof(OwnPostprocessorFactory))
      .And.Contains("ContainmentPostprocessorFactory").And.Contains("ContainmentPostprocessor").And.Contains("base.Process");
  }

  /// <summary>
  /// An id set by <c>ExecuteUpdate</c> that reaches the setter rewrite as a constant in the statement (here put there by a
  /// test postprocessor between the provider's postprocessing and the setter rewrite, as no LINQ setter produces one): a
  /// null constant is set as JSON null, and an id constant in the form the gate allows when the statement runs (#2518).
  /// </summary>
  [Test]
  public async Task Convention_ExecuteUpdateOfIdConstants_SetsNullAsJsonNull_AndTheIdInTheGatesFormAsync() {
    var row = _row(TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    await using var db = new ConventionContext(new DbContextOptionsBuilder()
      .UseNpgsql(_dataSource!)
      .ReplaceService<Microsoft.EntityFrameworkCore.Query.IQueryTranslationPostprocessorFactory, ConstantSetterPostprocessorFactory>()
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);
    db.Rows.Add(row);
    await db.SaveChangesAsync();
    TestOrderId constantOrder = ConstantSetterPostprocessor.Order;
    TestOrderId? constantNull = TestOrderId.New();
    async Task setAsync() => await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s
      .SetProperty(r => r.Data.OrderId, constantOrder)
      .SetProperty(r => r.Data.ParentId, constantNull));
    var before = ConstantSetterPostprocessor.Replaced;

    using (StrongIdDocumentForms.ScopeTo(uuidString: false)) {
      await setAsync();
    }
    var objectForm = await _storedTextAsync(row.Id);
    using (StrongIdDocumentForms.ScopeTo(uuidString: true)) {
      await setAsync();
    }

    await Assert.That(ConstantSetterPostprocessor.Replaced - before).IsEqualTo(2).Because("both setters' ids became constants");
    await Assert.That(objectForm).Contains($"\"OrderId\": {{\"Value\": \"{ConstantSetterPostprocessor.Order.Value}\"}}");
    await Assert.That(objectForm).Contains("\"ParentId\": null");
    var stored = await _storedTextAsync(row.Id);
    await Assert.That(stored).Contains($"\"OrderId\": \"{ConstantSetterPostprocessor.Order.Value}\"");
    await Assert.That(stored).Contains("\"ParentId\": null");
  }

  /// <summary>Builds <see cref="ConstantSetterPostprocessor"/>.</summary>
  private sealed class ConstantSetterPostprocessorFactory(
      Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessorDependencies dependencies,
      Microsoft.EntityFrameworkCore.Query.RelationalQueryTranslationPostprocessorDependencies relationalDependencies)
      : Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment.ContainmentPostprocessorFactory(dependencies, relationalDependencies) {
    public override Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessor Create(
        Microsoft.EntityFrameworkCore.Query.QueryCompilationContext queryCompilationContext) =>
      new ConstantSetterPostprocessor(Dependencies, RelationalDependencies,
        (Microsoft.EntityFrameworkCore.Query.RelationalQueryCompilationContext)queryCompilationContext);
  }

  /// <summary>
  /// The provider's postprocessing, then the id each setter's <c>to_jsonb</c> reads turned into a constant
  /// (<see cref="Order"/> for the first, the <c>OrderId</c> setter, and null for the second, the <c>ParentId</c> one), then
  /// Whizbang's setter rewrite, as <c>ContainmentPostprocessor</c> runs it.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "EF1001:Internal EF Core API usage", Justification = "The provider's postprocessor has no public base, as for ContainmentPostprocessor.")]
  private sealed class ConstantSetterPostprocessor(
      Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessorDependencies dependencies,
      Microsoft.EntityFrameworkCore.Query.RelationalQueryTranslationPostprocessorDependencies relationalDependencies,
      Microsoft.EntityFrameworkCore.Query.RelationalQueryCompilationContext queryCompilationContext)
      : Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal.NpgsqlQueryTranslationPostprocessor(
        dependencies, relationalDependencies, queryCompilationContext) {
    private static int _replaced;

    public static TestOrderId Order { get; } = new(new Guid("01a203cc-54ef-7441-8295-5a6cdae706e6"));

    public static int Replaced => Volatile.Read(ref _replaced);

    public override System.Linq.Expressions.Expression Process(System.Linq.Expressions.Expression query) {
      var translated = new ToConstant().Visit(base.Process(query));
      var mappings = RelationalDependencies.TypeMappingSource;
      return new StrongIdSetterFormRewriter(
        QueryCompilationContext, mappings.FindMapping(typeof(string))!, mappings.FindMapping(typeof(string), "jsonb")!,
        mappings.FindMapping(typeof(bool))!).Visit(translated);
    }

    private sealed class ToConstant : System.Linq.Expressions.ExpressionVisitor {
      private int _seen;

      protected override System.Linq.Expressions.Expression VisitExtension(System.Linq.Expressions.Expression node) {
        // An update's setters are not among its children; they are visited here, as the setter rewrite visits them.
        if (node is Microsoft.EntityFrameworkCore.Query.SqlExpressions.UpdateExpression update) {
          return update.Update(update.SelectExpression, [.. update.ColumnValueSetters.Select(setter =>
            new Microsoft.EntityFrameworkCore.Query.SqlExpressions.ColumnValueSetter(
              setter.Column, (Microsoft.EntityFrameworkCore.Query.SqlExpressions.SqlExpression)Visit(setter.Value)))]);
        }
        if (node is Microsoft.EntityFrameworkCore.Query.SqlExpressions.SqlFunctionExpression {
          Name: "to_jsonb", Arguments: [Microsoft.EntityFrameworkCore.Query.SqlExpressions.SqlParameterExpression { TypeMapping: WhizbangIdTypeMapping } id]
        } toJsonb) {
          Interlocked.Increment(ref _replaced);
          // The setters nest in the order they were written, and the innermost is visited first: OrderId, then ParentId.
          object? value = _seen++ == 0 ? Order : null;
          return toJsonb.Update(toJsonb.Instance, [new Microsoft.EntityFrameworkCore.Query.SqlExpressions.SqlConstantExpression(value, id.Type, id.TypeMapping)]);
        }
        return base.VisitExtension(node);
      }
    }
  }

  /// <summary>An application's query postprocessor factory of its own, not derived from Whizbang's.</summary>
  private sealed class OwnPostprocessorFactory(
      Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessorDependencies dependencies,
      Microsoft.EntityFrameworkCore.Query.RelationalQueryTranslationPostprocessorDependencies relationalDependencies)
      : Microsoft.EntityFrameworkCore.Query.IQueryTranslationPostprocessorFactory {
    public Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessor Create(
        Microsoft.EntityFrameworkCore.Query.QueryCompilationContext queryCompilationContext) =>
      new Microsoft.EntityFrameworkCore.Query.RelationalQueryTranslationPostprocessor(dependencies, relationalDependencies,
        (Microsoft.EntityFrameworkCore.Query.RelationalQueryCompilationContext)queryCompilationContext);
  }

  /// <summary>An application's query postprocessor factory, derived from Whizbang's.</summary>
  private sealed class CountingPostprocessorFactory(
      Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessorDependencies dependencies,
      Microsoft.EntityFrameworkCore.Query.RelationalQueryTranslationPostprocessorDependencies relationalDependencies)
      : Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment.ContainmentPostprocessorFactory(dependencies, relationalDependencies) {
    public override Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessor Create(
        Microsoft.EntityFrameworkCore.Query.QueryCompilationContext queryCompilationContext) =>
      new CountingPostprocessor(Dependencies, RelationalDependencies,
        (Microsoft.EntityFrameworkCore.Query.RelationalQueryCompilationContext)queryCompilationContext);
  }

  /// <summary>An application's query postprocessor: its own step, then Whizbang's.</summary>
  private sealed class CountingPostprocessor(
      Microsoft.EntityFrameworkCore.Query.QueryTranslationPostprocessorDependencies dependencies,
      Microsoft.EntityFrameworkCore.Query.RelationalQueryTranslationPostprocessorDependencies relationalDependencies,
      Microsoft.EntityFrameworkCore.Query.RelationalQueryCompilationContext queryCompilationContext)
      : Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment.ContainmentPostprocessor(
        dependencies, relationalDependencies, queryCompilationContext) {
    private static int _processed;

    public static int Processed => Volatile.Read(ref _processed);

    public override System.Linq.Expressions.Expression Process(System.Linq.Expressions.Expression query) {
      Interlocked.Increment(ref _processed);
      return base.Process(query);
    }
  }

  /// <summary>
  /// Plain options get the query postprocessor; options that already carry one, and a pooled
  /// context's frozen options, are left as they are: the first has the extension's (or the consumer's own), and the
  /// second cannot be changed by <c>OnConfiguring</c>.
  /// </summary>
  [Test]
  public async Task Configure_LeavesOptionsWithAPostprocessorOrFrozen_AsTheyAreAsync() {
    static int replaced(DbContextOptions options) =>
      options.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()?.ReplacedServices?.Count ?? 0;
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var plain = new DbContextOptionsBuilder().UseNpgsql("Host=unused").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    var withExtension = new DbContextOptionsBuilder().UseNpgsql("Host=unused", n => n.UseWhizbangFunctions()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    var frozen = new DbContextOptionsBuilder().UseNpgsql("Host=unused").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
    frozen.Freeze();
    var (extensionBefore, frozenBuilder) = (replaced(withExtension.Options), new DbContextOptionsBuilder(frozen));

    WhizbangIdConvention.Configure(plain);
    WhizbangIdConvention.Configure(withExtension);
    WhizbangIdConvention.Configure(frozenBuilder);

    await Assert.That(replaced(plain.Options)).IsEqualTo(2).Because("the query postprocessor and the migrations model differ");
    await Assert.That(replaced(withExtension.Options)).IsEqualTo(extensionBefore);
    await Assert.That(frozenBuilder.Options).IsSameReferenceAs(frozen);
  }

  /// <summary>The core options a builder's options carry, if any.</summary>
  private static Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension? _core(DbContextOptions options) =>
    options.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>();

  /// <summary>
  /// Options that name a relational provider but carry no core options at all (built through the options builder's
  /// infrastructure, as a provider's own extension method does) get everything a context with strongly-typed ids needs:
  /// the query postprocessor, the migrations model differ and the interceptor that learns the server's database name;
  /// configuring them again adds the interceptor only once.
  /// </summary>
  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "EF1001:Internal EF Core API usage", Justification = "The provider's options extension is what a provider's own extension method adds; built directly so no core options come with it.")]
  public async Task Configure_OnRelationalOptionsWithoutCoreOptions_AddsWhatIdsNeed_OnceAsync() {
    var builder = new DbContextOptionsBuilder();
    ((Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(
      (Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal.NpgsqlOptionsExtension)
        new Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal.NpgsqlOptionsExtension().WithConnectionString("Host=unused"));
    await Assert.That(_core(builder.Options)).IsNull();

    WhizbangIdConvention.Configure(builder);
    WhizbangIdConvention.Configure(builder);

    var core = _core(builder.Options)!;
    await Assert.That(core.ReplacedServices!.Keys.Select(k => k.Item1).ToList()).IsEquivalentTo([
      typeof(Microsoft.EntityFrameworkCore.Query.IQueryTranslationPostprocessorFactory),
      typeof(Microsoft.EntityFrameworkCore.Migrations.IMigrationsModelDiffer)]);
    await Assert.That(core.Interceptors!.Count(i => ReferenceEquals(i, ServerDatabaseNameInterceptor.Instance))).IsEqualTo(1)
      .Because("the second Configure found the interceptor already there");
    await Assert.That(WhizbangIdConvention.CarriesThePostprocessor(builder.Options)).IsTrue();
  }

  /// <summary>
  /// Whether options carry Whizbang's query postprocessor: not when they carry no core options, none replaced, or an
  /// unrelated postprocessor of their own; yes for Whizbang's or one derived from it.
  /// </summary>
  [Test]
  public async Task CarriesThePostprocessor_OnlyForWhizbangsOrOneDerivedFromItAsync() {
    static DbContextOptions npgsql(Action<DbContextOptionsBuilder>? more = null) {
      var builder = new DbContextOptionsBuilder().UseNpgsql("Host=unused");
      more?.Invoke(builder);
      return builder.Options;
    }

    await Assert.That(WhizbangIdConvention.CarriesThePostprocessor(new DbContextOptionsBuilder().Options)).IsFalse();
    await Assert.That(WhizbangIdConvention.CarriesThePostprocessor(npgsql())).IsFalse();
    await Assert.That(WhizbangIdConvention.CarriesThePostprocessor(npgsql(b =>
      b.ReplaceService<Microsoft.EntityFrameworkCore.Query.IQueryTranslationPostprocessorFactory, OwnPostprocessorFactory>()))).IsFalse();
    await Assert.That(WhizbangIdConvention.CarriesThePostprocessor(npgsql(b =>
      b.ReplaceService<Microsoft.EntityFrameworkCore.Query.IQueryTranslationPostprocessorFactory, CountingPostprocessorFactory>()))).IsTrue();
    await Assert.That(WhizbangIdConvention.CarriesThePostprocessor(
      new DbContextOptionsBuilder().UseNpgsql("Host=unused", n => n.UseWhizbangFunctions()).Options)).IsTrue();
  }

  /// <summary>
  /// The migrations model differ is given to options that have none of their own, including options that carry no core
  /// options yet, and a differ of the application's own is left in place.
  /// </summary>
  [Test]
  public async Task ReplaceMigrationsModelDiffer_LeavesADifferOfTheApplicationsOwnAsync() {
    var bare = new DbContextOptionsBuilder();
    var own = new DbContextOptionsBuilder()
      .ReplaceService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsModelDiffer, OwnModelDiffer>();

    WhizbangIdConvention.ReplaceMigrationsModelDiffer(bare);
    WhizbangIdConvention.ReplaceMigrationsModelDiffer(own);

    static Type? differ(DbContextOptions options) =>
      _core(options)?.ReplacedServices?.FirstOrDefault(r => r.Key.Item1 == typeof(Microsoft.EntityFrameworkCore.Migrations.IMigrationsModelDiffer)).Value;
    await Assert.That(differ(bare.Options)).IsEqualTo(typeof(WhizbangIdMigrationsModelDiffer));
    await Assert.That(differ(own.Options)).IsEqualTo(typeof(OwnModelDiffer));
  }

  /// <summary>A migrations model differ of an application's own; never built here.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "EF1001:Internal EF Core API usage", Justification = "Stands for an application's own differ; only its type is registered.")]
  private sealed class OwnModelDiffer(
      Microsoft.EntityFrameworkCore.Storage.IRelationalTypeMappingSource typeMappingSource,
      Microsoft.EntityFrameworkCore.Migrations.IMigrationsAnnotationProvider migrationsAnnotationProvider,
      Microsoft.EntityFrameworkCore.Metadata.IRelationalAnnotationProvider relationalAnnotationProvider,
      Microsoft.EntityFrameworkCore.Update.Internal.IRowIdentityMapFactory rowIdentityMapFactory,
      Microsoft.EntityFrameworkCore.Update.Internal.CommandBatchPreparerDependencies commandBatchPreparerDependencies)
      : Microsoft.EntityFrameworkCore.Migrations.Internal.MigrationsModelDiffer(
        typeMappingSource, migrationsAnnotationProvider, relationalAnnotationProvider, rowIdentityMapFactory,
        commandBatchPreparerDependencies);

  private async Task _executeUpdateWhileTheGateIsClosedAsync<T>(Func<SqlCapture, T> create) where T : ProbeContext {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: false);
    var (order, newOrder, newParent) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    var row = _row(order, TestOrderId.New(), TestOrderId.New());
    var capture = new SqlCapture();
    await using var db = create(capture);
    db.Rows.Add(row);
    await db.SaveChangesAsync();
    await Assert.That(await _storedTextAsync(row.Id)).Contains($"\"OrderId\": {{\"Value\": \"{order.Value}\"}}");
    capture.Statements.Clear();
    TestOrderId? parent = newParent;

    await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.OrderId, newOrder));
    await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.ParentId, parent));
    var afterSet = await _storedTextAsync(row.Id);
    TestOrderId? none = null;
    await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.ParentId, none));

    var setter = string.Join("\n", capture.Statements);
    await Assert.That(afterSet).Contains($"\"OrderId\": {{\"Value\": \"{newOrder.Value}\"}}").Because(setter);
    await Assert.That(afterSet).Contains($"\"ParentId\": {{\"Value\": \"{newParent.Value}\"}}").Because(setter);
    await Assert.That(await _storedTextAsync(row.Id)).Contains("\"ParentId\": null").Because(setter);
    var reread = await db.Rows.AsNoTracking().Where(r => r.Id == row.Id).Select(r => new { r.Data.OrderId, r.Data.ParentId }).SingleAsync();
    await Assert.That(reread.OrderId).IsEqualTo(newOrder);
    await Assert.That(reread.ParentId).IsNull();
  }

  /// <summary>
  /// The setter's form is decided when the statement runs, not when it is compiled: one cached ExecuteUpdate writes the
  /// object form while the gate is closed and the UUID string once it opens (#2518).
  /// </summary>
  [Test]
  public async Task Whizbang_OneCompiledExecuteUpdate_FollowsTheGateWhenItRunsAsync() {
    var (closedOrder, openOrder) = (TestOrderId.New(), TestOrderId.New());
    var row = _row(TestOrderId.New(), null, TestOrderId.New());
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.Add(row);
    await db.SaveChangesAsync();
    async Task setAsync(TestOrderId id) =>
      await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.OrderId, id));

    using (StrongIdDocumentForms.ScopeTo(uuidString: false)) {
      await setAsync(closedOrder);
    }
    var closed = await _storedTextAsync(row.Id);
    using (StrongIdDocumentForms.ScopeTo(uuidString: true)) {
      await setAsync(openOrder);
    }

    await Assert.That(closed).Contains($"\"OrderId\": {{\"Value\": \"{closedOrder.Value}\"}}");
    await Assert.That(await _storedTextAsync(row.Id)).Contains($"\"OrderId\": \"{openOrder.Value}\"");
  }

  /// <summary>
  /// With no form forced, ExecuteUpdate follows the gate of the schema it updates in the database it is connected to: the
  /// object form while that schema is held, the UUID string once it is open, even while another schema the process
  /// writes to is held (#2518).
  /// </summary>
  [Test]
  public async Task Whizbang_ExecuteUpdate_FollowsTheGateOfTheSchemaItUpdates_NotTheProcessesAsync() {
    var (heldOrder, openOrder) = (TestOrderId.New(), TestOrderId.New());
    var row = _row(TestOrderId.New(), null, TestOrderId.New());
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.Add(row);
    await db.SaveChangesAsync();
    async Task setAsync(TestOrderId id) =>
      await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.OrderId, id));

    StrongIdDocumentForms.Hold(_databaseName, "public");
    await setAsync(heldOrder);
    var held = await _storedTextAsync(row.Id);
    StrongIdDocumentForms.Open(_databaseName, "public");
    StrongIdDocumentForms.Hold(_databaseName, "unmigrated");
    await setAsync(openOrder);

    await Assert.That(held).Contains($"\"OrderId\": {{\"Value\": \"{heldOrder.Value}\"}}");
    await Assert.That(await _storedTextAsync(row.Id)).Contains($"\"OrderId\": \"{openOrder.Value}\"");
  }

  /// <summary>ExecuteDelete with an id predicate deletes rows in either stored form (#2518).</summary>
  [Test]
  public async Task Whizbang_ExecuteDeleteWithAnIdPredicateMatchesBothFormsAsync() {
    var (oldOrder, currentOrder) = (TestOrderId.New(), TestOrderId.New());
    var old = _row(oldOrder, null, TestOrderId.New());
    var current = _row(currentOrder, null, TestOrderId.New());
    var kept = _row(TestOrderId.New(), null, TestOrderId.New());
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(old);
      await structural.SaveChangesAsync();
    }
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.AddRange(current, kept);
    await db.SaveChangesAsync();
    var wanted = new[] { oldOrder, currentOrder };

    var deleted = await db.Rows.Where(r => wanted.Contains(r.Data.OrderId)).ExecuteDeleteAsync();

    await Assert.That(deleted).IsEqualTo(2);
    await Assert.That(await db.Rows.AsNoTracking().Select(r => r.Id).ToListAsync()).IsEquivalentTo([kept.Id]);
  }

  /// <summary>A collection of ids still in the object form is found by <c>Contains</c> (#2518).</summary>
  [Test]
  public async Task Whizbang_ContainsOverAListOfIdsFindsElementsStillInTheObjectFormAsync() {
    var wanted = TestOrderId.New();
    var rowId = Guid.CreateVersion7();
    await using (var connection = await _dataSource!.OpenConnectionAsync())
    await using (var insert = new NpgsqlCommand("INSERT INTO wh_per_probe_list (id, data) VALUES (@id, CAST(@data AS jsonb))", connection)) {
      insert.Parameters.AddWithValue("id", rowId);
      insert.Parameters.AddWithValue("data", $$"""{"OrderIds": [{"Value": "{{TestOrderId.New().Value}}"}, {"Value": "{{wanted.Value}}"}]}""");
      await insert.ExecuteNonQueryAsync();
    }
    await using var db = _context(o => new WhizbangListContext(o));

    var matched = await db.Rows.AsNoTracking().Where(r => r.Data.OrderIds.Contains(wanted)).Select(r => r.Id).ToListAsync();

    await Assert.That(matched).IsEquivalentTo([rowId]);
  }

  /// <summary>
  /// An id held in a public field rather than a property is mapped by the convention as a scalar too: written as its UUID
  /// string, read back, and found by an id predicate (#2518).
  /// </summary>
  [Test]
  public async Task Convention_AnIdHeldInAField_IsAScalarWrittenAsItsUuidStringAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var orderId = TestOrderId.New();
    var row = new FieldRow { Id = Guid.CreateVersion7(), Data = new FieldDocument { OrderId = orderId, Name = "field" } };
    await using var db = _context(o => new FieldConventionContext(o));
    db.Rows.Add(row);
    await db.SaveChangesAsync();

    var mapped = db.Model.FindEntityType(typeof(FieldRow))!.FindComplexProperty(nameof(FieldRow.Data))!.ComplexType
      .FindProperty(nameof(FieldDocument.OrderId));
    var found = await db.Rows.AsNoTracking().Where(r => r.Data.OrderId == orderId).Select(r => r.Data.OrderId).ToListAsync();

    await Assert.That(mapped).IsNotNull().Because("the id is a scalar property of the document, not a complex type");
    await Assert.That(mapped!.FieldInfo).IsNotNull();
    await Assert.That(mapped.PropertyInfo).IsNull();
    await using (var connection = await _dataSource!.OpenConnectionAsync())
    await using (var select = new NpgsqlCommand("SELECT data::text FROM wh_per_probe_field WHERE id = @id", connection)) {
      select.Parameters.AddWithValue("id", row.Id);
      await Assert.That((string)(await select.ExecuteScalarAsync())!).Contains($"\"OrderId\": \"{orderId.Value}\"");
    }
    await Assert.That(found).IsEquivalentTo([orderId]);
  }

  /// <summary>
  /// A collection element's id compared beside another member of the element: the record set reads the id in either
  /// stored form and the other member as it is, so a row still in the object form is found, and only when both match (#2518).
  /// </summary>
  [Test]
  public async Task Whizbang_ACollectionElementsIdBesideAnotherMember_IsFoundInEitherFormAsync() {
    var lineId = TestOrderId.New();
    var old = _row(TestOrderId.New(), null, lineId);
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(old);
      await structural.SaveChangesAsync();
    }
    await Assert.That(await _storedTextAsync(old.Id)).Contains("\"LineId\": {\"Value\"");
    await using var db = _context(o => new WhizbangContext(o));
    var rows = db.Rows.AsNoTracking();

    var matching = await rows.Where(r => r.Data.Lines.Any(l => l.LineId == lineId && l.Quantity == 2)).Select(r => r.Id).ToListAsync();
    var otherQuantity = await rows.Where(r => r.Data.Lines.Any(l => l.LineId == lineId && l.Quantity == 3)).Select(r => r.Id).ToListAsync();

    await Assert.That(matching).IsEquivalentTo([old.Id]);
    await Assert.That(otherQuantity).IsEmpty();
  }

  /// <summary>
  /// An id written into the statement as a literal is set in the form the gate allows, and a null written as a literal
  /// is set as JSON null, in either form (#2518).
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Whizbang_ExecuteUpdateWithConstants_SetsTheIdInTheGatesForm_AndNullAsJsonNullAsync(bool uuidString) {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString);
    // Literals, which Entity Framework keeps as constants in the statement rather than parameters; the database is the test's own.
    var (order, parent) = (new TestOrderId(new Guid("01a203cc-54ef-7441-8295-5a6cdae706e6")), new TestOrderId(new Guid("01a203cc-54ef-7441-82a2-a1d1e91a4852")));
    var row = _row(TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    await using var db = _context(o => new WhizbangContext(o));
    db.Rows.Add(row);
    await db.SaveChangesAsync();

    await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s
      .SetProperty(r => r.Data.OrderId, new TestOrderId(new Guid("01a203cc-54ef-7441-8295-5a6cdae706e6")))
      .SetProperty(r => r.Data.ParentId, (TestOrderId?)new TestOrderId(new Guid("01a203cc-54ef-7441-82a2-a1d1e91a4852"))));
    var afterSet = await _storedTextAsync(row.Id);
    await db.Rows.Where(r => r.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Data.ParentId, (TestOrderId?)null));

    var expectedOrder = uuidString ? $"\"OrderId\": \"{order.Value}\"" : $"\"OrderId\": {{\"Value\": \"{order.Value}\"}}";
    var expectedParent = uuidString ? $"\"ParentId\": \"{parent.Value}\"" : $"\"ParentId\": {{\"Value\": \"{parent.Value}\"}}";
    await Assert.That(afterSet).Contains(expectedOrder);
    await Assert.That(afterSet).Contains(expectedParent);
    await Assert.That(await _storedTextAsync(row.Id)).Contains("\"ParentId\": null");
    var reread = await db.Rows.AsNoTracking().Where(r => r.Id == row.Id).Select(r => new { r.Data.OrderId, r.Data.ParentId }).SingleAsync();
    await Assert.That(reread.OrderId).IsEqualTo(order);
    await Assert.That(reread.ParentId).IsNull();
  }

  /// <summary>
  /// Ordering by an id on a polymorphic (scalar-jsonb) mapping sorts by the uuid in either stored form, ascending and
  /// descending, with nulls last ascending and first descending (#3096).
  /// </summary>
  [Test]
  public async Task Polymorphic_OrderingByAnIdSortsRowsInEitherStoredFormAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var (lowOrder, middleOrder, highOrder) = (TestOrderId.New(), TestOrderId.New(), TestOrderId.New());
    var (lowParent, highParent) = (TestOrderId.New(), TestOrderId.New());
    var old = _row(lowOrder, lowParent, TestOrderId.New());
    var orphan = _row(middleOrder, null, TestOrderId.New());
    var current = _row(highOrder, highParent, TestOrderId.New());
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(old);
      await structural.SaveChangesAsync();
    }
    await using var db = _context(o => new PolymorphicWhizbangContext(o));
    db.Rows.AddRange(orphan, current);
    await db.SaveChangesAsync();
    var rows = db.Rows.AsNoTracking();

    var byOrder = await rows.OrderBy(r => r.Data.OrderId).Select(r => r.Id).ToListAsync();
    var byOrderDescending = await rows.OrderByDescending(r => r.Data.OrderId).Select(r => r.Id).ToListAsync();
    var byParent = await rows.OrderBy(r => r.Data.ParentId).Select(r => r.Id).ToListAsync();
    var byParentDescending = await rows.OrderByDescending(r => r.Data.ParentId).Select(r => r.Id).ToListAsync();

    await Assert.That(byOrder).IsEquivalentTo([old.Id, orphan.Id, current.Id], CollectionOrdering.Matching);
    await Assert.That(byOrderDescending).IsEquivalentTo([current.Id, orphan.Id, old.Id], CollectionOrdering.Matching);
    await Assert.That(byParent).IsEquivalentTo([old.Id, current.Id, orphan.Id], CollectionOrdering.Matching);
    await Assert.That(byParentDescending).IsEquivalentTo([orphan.Id, current.Id, old.Id], CollectionOrdering.Matching);
  }

  /// <summary>
  /// A nullable id compared with null on a polymorphic (scalar-jsonb) mapping translates and matches whether the row
  /// holds the object form, the UUID string, or null (#3096).
  /// </summary>
  [Test]
  public async Task Polymorphic_NullableIdComparedWithNullTranslatesAndMatchesAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var parentId = TestOrderId.New();
    var oldWithParent = _row(TestOrderId.New(), parentId, TestOrderId.New());
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(oldWithParent);
      await structural.SaveChangesAsync();
    }
    await using var db = _context(o => new PolymorphicWhizbangContext(o));
    var withoutParent = _row(TestOrderId.New(), null, TestOrderId.New());
    db.Rows.Add(withoutParent);
    await db.SaveChangesAsync();
    TestOrderId? none = null;
    TestOrderId? some = parentId;

    var isNull = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId == null).Select(r => r.Id).ToListAsync();
    var isNotNull = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId != null).Select(r => r.Id).ToListAsync();
    var equalsNullVariable = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId == none).Select(r => r.Id).ToListAsync();
    var equalsVariable = await db.Rows.AsNoTracking().Where(r => r.Data.ParentId == some).Select(r => r.Id).ToListAsync();

    await Assert.That(isNull).IsEquivalentTo([withoutParent.Id]);
    await Assert.That(isNotNull).IsEquivalentTo([oldWithParent.Id]);
    await Assert.That(equalsNullVariable).IsEquivalentTo([withoutParent.Id]);
    await Assert.That(equalsVariable).IsEquivalentTo([oldWithParent.Id]);
  }

  /// <summary>
  /// An indexed element inside a collection of ids still in the object form is found on a polymorphic (scalar-jsonb) mapping (#3096).
  /// </summary>
  [Test]
  public async Task Polymorphic_IndexedElementAndFullDocumentMaterializationReadEitherFormAsync() {
    var wanted = TestOrderId.New();
    var rowId = Guid.CreateVersion7();
    var scalarRowId = Guid.CreateVersion7();
    await using (var connection = await _dataSource!.OpenConnectionAsync()) {
      await using (var insertOld = new NpgsqlCommand("INSERT INTO wh_per_probe_list (id, data) VALUES (@id, CAST(@data AS jsonb))", connection)) {
        insertOld.Parameters.AddWithValue("id", rowId);
        insertOld.Parameters.AddWithValue("data", $$"""{"OrderIds": [{"Value": "{{wanted.Value}}"}]}""");
        await insertOld.ExecuteNonQueryAsync();
      }
      await using var insertNew = new NpgsqlCommand("INSERT INTO wh_per_probe_list (id, data) VALUES (@id, CAST(@data AS jsonb))", connection);
      insertNew.Parameters.AddWithValue("id", scalarRowId);
      insertNew.Parameters.AddWithValue("data", $$"""{"OrderIds": ["{{wanted.Value}}"]}""");
      await insertNew.ExecuteNonQueryAsync();
    }
    await using var db = _context(o => new PolymorphicListContext(o));

    var matched = await db.Rows.AsNoTracking().Where(r => r.Data.OrderIds[0] == wanted).Select(r => r.Id).ToListAsync();
    var docs = await db.Rows.AsNoTracking().Where(r => r.Data.OrderIds[0] == wanted).Select(r => r.Data).ToListAsync();

    await Assert.That(matched).IsEquivalentTo([rowId, scalarRowId]);
    await Assert.That(docs.All(d => d.OrderIds[0] == wanted)).IsTrue();
  }

  /// <summary>
  /// ExecuteDelete with an id predicate on a polymorphic (scalar-jsonb) mapping deletes rows in either stored form (#3096).
  /// </summary>
  [Test]
  public async Task Polymorphic_ExecuteDeleteWithAnIdPredicateMatchesBothFormsAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var (oldOrder, currentOrder) = (TestOrderId.New(), TestOrderId.New());
    var old = _row(oldOrder, null, TestOrderId.New());
    var current = _row(currentOrder, null, TestOrderId.New());
    var kept = _row(TestOrderId.New(), null, TestOrderId.New());
    await using (var structural = _context(o => new StructuralContext(o))) {
      structural.Rows.Add(old);
      await structural.SaveChangesAsync();
    }
    await using var db = _context(o => new PolymorphicWhizbangContext(o));
    db.Rows.AddRange(current, kept);
    await db.SaveChangesAsync();
    var wanted = new[] { oldOrder, currentOrder };

    var deleted = await db.Rows.Where(r => wanted.Contains(r.Data.OrderId)).ExecuteDeleteAsync();

    await Assert.That(deleted).IsEqualTo(2);
    await Assert.That(await db.Rows.AsNoTracking().Select(r => r.Id).ToListAsync()).IsEquivalentTo([kept.Id]);
  }
}
