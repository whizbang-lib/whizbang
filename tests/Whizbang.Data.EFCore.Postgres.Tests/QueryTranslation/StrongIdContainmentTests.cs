// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// The containment rewrite of an equality on a strongly-typed id inside a perspective document (#2518): the shapes of the
/// compared value it takes (a constant, a nullable variable), and the members it leaves to the extraction form (an id
/// stored through a converter of the model's own, and an id with an ordered index of its own). Each query also runs, so
/// a row still holding the id in the object form an earlier release wrote is found, not only planned.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/JsonbContainmentRewriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/JsonbContainment.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class StrongIdContainmentTests {
  private const string TABLE = "wh_per_id_containment";

  /// <summary>An empty JSON document, the default of the row's metadata and scope.</summary>
  private const string EMPTY_DOCUMENT = "{}";

  private readonly TestOrderId _oldOrder = TestOrderId.New();
  private readonly TestOrderId _oldParent = TestOrderId.New();
  private readonly TestOrderId _newOrder = TestOrderId.New();

  private string _databaseName = null!;
  private string _connectionString = null!;
  private Guid _oldRow;
  private Guid _newRow;
  private Guid _literalRow;

  /// <summary>A perspective model holding a strongly-typed id and a nullable one.</summary>
  [SuppressIndexAdvisory("this fixture exists to show how an id filter is compiled")]
  public sealed class IdContainmentDocument {
    public TestOrderId OrderId { get; init; }
    public TestOrderId? ParentId { get; init; }
    public string Status { get; init; } = "";
  }

  /// <summary>A perspective model whose id is stored through a converter of the model's own, as a string.</summary>
  [SuppressIndexAdvisory("this fixture exists to show how an id filter is compiled")]
  public sealed class ConvertedIdDocument {
    public TestOrderId OrderId { get; init; }
    public string Status { get; init; } = "";
  }

  /// <summary>A perspective model whose id carries an ordered index of its own.</summary>
  [SuppressIndexAdvisory("this fixture exists to show how an id filter is compiled")]
  public sealed class IndexedIdDocument {
    public TestOrderId OrderId { get; init; }
    public string Status { get; init; } = "";
  }

  private static void _mapRow<TModel>(ModelBuilder modelBuilder, Action<ComplexPropertyBuilder<TModel>>? data = null)
      where TModel : class =>
    modelBuilder.Entity<PerspectiveRow<TModel>>(entity => {
      entity.ToTable(TABLE);
      entity.HasKey(e => e.Id);
      entity.Property(e => e.Id).HasColumnName("id");
      entity.ComplexProperty(e => e.Data, d => {
        d.ToJson("data");
        data?.Invoke(d);
      });
      entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
      entity.ComplexProperty(e => e.Scope, s => {
        s.ToJson("scope");
        s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
      });
      entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
      entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
      entity.Property(e => e.Version).HasColumnName("version").IsRequired();
    });

  /// <summary>The ids mapped as a generated context maps them: uuid scalars, with the containment translations.</summary>
  private sealed class IdContainmentContext(DbContextOptions<IdContainmentContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _mapRow<IdContainmentDocument>(modelBuilder);
      modelBuilder.UseWhizbangJsonbContainment();
      WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  private sealed class ConvertedIdContext(DbContextOptions<ConvertedIdContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _mapRow<ConvertedIdDocument>(modelBuilder, d => d.Property(x => x.OrderId)
        .HasConversion(id => id.Value.ToString(), text => new TestOrderId(Guid.Parse(text))));
      modelBuilder.UseWhizbangJsonbContainment();
      WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  private sealed class IndexedIdContext(DbContextOptions<IndexedIdContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _mapRow<IndexedIdDocument>(modelBuilder);
      modelBuilder.UseWhizbangJsonbContainment();
      WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("id_containment")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;
    (_oldRow, _newRow, _literalRow) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());

    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand($"""
      CREATE TABLE {TABLE} (
        id uuid PRIMARY KEY, created_at timestamptz NOT NULL DEFAULT now(), updated_at timestamptz NOT NULL DEFAULT now(),
        version integer NOT NULL DEFAULT 1, data jsonb NOT NULL, metadata jsonb NOT NULL DEFAULT '{EMPTY_DOCUMENT}', scope jsonb NOT NULL DEFAULT '{EMPTY_DOCUMENT}');
      INSERT INTO {TABLE} (id, data) VALUES
        ('{_oldRow}', jsonb_build_object('OrderId', jsonb_build_object('Value', '{_oldOrder.Value}'),
                                         'ParentId', jsonb_build_object('Value', '{_oldParent.Value}'), 'Status', 'old')),
        ('{_newRow}', jsonb_build_object('OrderId', '{_newOrder.Value}', 'ParentId', NULL, 'Status', 'new')),
        ('{_literalRow}', jsonb_build_object('OrderId', jsonb_build_object('Value', '01a203cc-54ef-7441-8295-5a6cdae706e6'),
                                             'ParentId', NULL, 'Status', 'literal'));
      """, db);
    await command.ExecuteNonQueryAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private DbContextOptions<T> _options<T>() where T : DbContext =>
    new DbContextOptionsBuilder<T>()
      .UseNpgsql(_connectionString, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  /// <summary>
  /// An id written into the query as a constant is compared as the id itself: the containment test carries it as a
  /// uuid literal, and finds the row still in the object form.
  /// </summary>
  [Test]
  public async Task AnIdConstant_IsComparedByContainment_AndFindsTheObjectFormAsync() {
    await using var context = new IdContainmentContext(_options<IdContainmentContext>());
    // A literal, which Entity Framework keeps as a constant in the tree rather than a parameter.
    var query = context.Set<PerspectiveRow<IdContainmentDocument>>()
      .Where(r => r.Data.OrderId == new TestOrderId(new Guid("01a203cc-54ef-7441-8295-5a6cdae706e6")));

    var sql = query.ToQueryString();
    var found = await query.Select(r => r.Id).ToListAsync();

    await Assert.That(sql).Contains("@>").Because(sql);
    await Assert.That(sql).Contains("'01a203cc-54ef-7441-8295-5a6cdae706e6'").Because(sql);
    await Assert.That(found).IsEquivalentTo([_literalRow]).Because(sql);
  }

  /// <summary>
  /// A nullable id compared with a nullable variable is compared by containment through the id's Guid, with the guard that
  /// answers as the extraction would when the variable turns out to be null.
  /// </summary>
  [Test]
  public async Task ANullableIdVariable_IsComparedByContainment_GuardedForNullAsync() {
    await using var context = new IdContainmentContext(_options<IdContainmentContext>());
    var rows = context.Set<PerspectiveRow<IdContainmentDocument>>();
    TestOrderId? parent = _oldParent;
    TestOrderId? none = null;

    var sql = rows.Where(r => r.Data.ParentId == parent).ToQueryString();
    var withParent = await rows.Where(r => r.Data.ParentId == parent).Select(r => r.Id).ToListAsync();
    var withoutParent = await rows.Where(r => r.Data.ParentId == none).Select(r => r.Id).ToListAsync();

    await Assert.That(sql).Contains("@>").Because(sql);
    await Assert.That(withParent).IsEquivalentTo([_oldRow]).Because(sql);
    await Assert.That(withoutParent).IsEquivalentTo([_newRow, _literalRow]).Because("a null variable matches the rows whose parent is null");
  }

  /// <summary>
  /// An id the model stores through a converter of its own is written in the converter's form, which a containment
  /// document built from the id would not match, so the equality keeps the extraction form and still finds the row.
  /// </summary>
  [Test]
  public async Task AnIdStoredThroughTheModelsOwnConverter_KeepsTheExtractionFormAsync() {
    await using var context = new ConvertedIdContext(_options<ConvertedIdContext>());
    var wanted = _newOrder;
    var query = context.Set<PerspectiveRow<ConvertedIdDocument>>().Where(r => r.Data.OrderId == wanted);

    var sql = query.ToQueryString();
    var found = await query.Select(r => r.Id).ToListAsync();

    await Assert.That(sql).DoesNotContain("@>").Because(sql);
    await Assert.That(found).IsEquivalentTo([_newRow]).Because(sql);
  }

  /// <summary>
  /// An id with an ordered index of its own keeps the extraction form its btree answers, reading either stored form.
  /// </summary>
  [Test]
  public async Task AnIdWithItsOwnOrderedIndex_KeepsTheExtractionForm_ReadingEitherStoredFormAsync() {
    // What the generator emits at startup for a model whose id carries [Indexed].
    JsonIndexRegistry.Register<IndexedIdDocument>(nameof(IndexedIdDocument.OrderId), IndexKinds.Ordered);
    await using var context = new IndexedIdContext(_options<IndexedIdContext>());
    var wanted = _oldOrder;
    var query = context.Set<PerspectiveRow<IndexedIdDocument>>().Where(r => r.Data.OrderId == wanted);

    var sql = query.ToQueryString();
    var found = await query.Select(r => r.Id).ToListAsync();

    await Assert.That(sql).DoesNotContain("@>").Because(sql);
    await Assert.That(found).IsEquivalentTo([_oldRow]).Because(sql);
  }
}
