// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.Tests.EntityFrameworkCoreLines;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// Pins that a filter on a model's stream id is also answered by the row's primary key, in both the
/// row form and the projected form an <c>IQueryable</c> composer writes after <c>Select(r =&gt; r.Data)</c>.
/// </summary>
/// <remarks>
/// The original predicate is always kept beside the added <c>id</c> comparison, so these tests check the
/// added comparison is present (or absent) and never that the document predicate went away.
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields#stream-id-filters</docs>
[Category("Shard1")]
public class StreamIdPrimaryKeySqlTests {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=shape;Username=u;Password=p";

  /// <summary>A model with a Guid stream id, a promoted field and a document field.</summary>
  [SuppressIndexAdvisory("this model exists to compile queries, never to run them")]
  public class OrderModel {
    [StreamId]
    public Guid OrderId { get; init; }

    [PhysicalField]
    [Indexed]
    public decimal Price { get; init; }

    public string Title { get; init; } = string.Empty;

    public Guid CustomerId { get; init; }

    public List<string> Tags { get; init; } = [];
  }

  /// <summary>A model whose stream id is never registered.</summary>
  [SuppressIndexAdvisory("this model exists to compile queries, never to run them")]
  public class UnregisteredModel {
    [StreamId]
    public Guid UnregisteredId { get; init; }

    public string Title { get; init; } = string.Empty;
  }

  /// <summary>A model whose stream id is nullable, so a document can hold none.</summary>
  [SuppressIndexAdvisory("this model exists to compile queries, never to run them")]
  public class DraftModel {
    [StreamId]
    public Guid? DraftId { get; init; }

    public string Title { get; init; } = string.Empty;
  }

  private sealed class OrderDbContext(DbContextOptions<OrderDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<OrderModel>>(entity => {
        _mapRow(entity, "wh_per_order");
        entity.Property<decimal>("price").HasColumnName("price");
      });
      modelBuilder.Entity<PerspectiveRow<UnregisteredModel>>(entity => _mapRow(entity, "wh_per_unregistered"));
      modelBuilder.Entity<PerspectiveRow<DraftModel>>(entity => _mapRow(entity, "wh_per_draft"));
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

  private static readonly Guid _probeId = new("6f3c1f4e-6a8e-4c63-9d1e-2b7f0f6a1c55");
  private static readonly Guid _otherId = new("0d9a4b1c-3e2f-4a5b-8c7d-6e5f4a3b2c1d");

  private static readonly DbContextOptions<OrderDbContext> _options =
    new DbContextOptionsBuilder<OrderDbContext>()
      .UseNpgsql(UNUSED_CONNECTION)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  private static OrderDbContext _newContext() {
    PhysicalFieldRegistry.Register<OrderModel>("Price", "price");
    StreamIdRegistry.Register<OrderModel>("OrderId");
    StreamIdRegistry.Register<DraftModel>("DraftId");
    return new OrderDbContext(_options);
  }

  private static string _draftSql(Func<IQueryable<DraftModel>, IQueryable<DraftModel>> shape) {
    using var db = _newContext();
    return shape(db.Set<PerspectiveRow<DraftModel>>().Select(r => r.Data)).ToQueryString();
  }

  private static string _rowSql(Func<IQueryable<PerspectiveRow<OrderModel>>, IQueryable<PerspectiveRow<OrderModel>>> shape) {
    using var db = _newContext();
    return shape(db.Set<PerspectiveRow<OrderModel>>()).ToQueryString();
  }

  private static string _projectedSql(Func<IQueryable<OrderModel>, IQueryable<OrderModel>> shape) {
    using var db = _newContext();
    return shape(db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data)).ToQueryString();
  }

  // ========================================
  // The primary key is added
  // ========================================

  /// <summary>A row-form equality on the stream id is answered by the primary key.</summary>
  [Test]
  public async Task RowForm_StreamIdEquality_AddsPrimaryKeyAsync() {
    var id = _probeId;
    var sql = _rowSql(rows => rows.Where(r => r.Data.OrderId == id));

    await Assert.That(sql).Contains("w.id = @");
  }

  /// <summary>The value may be on either side of the equality.</summary>
  [Test]
  public async Task RowForm_StreamIdEquality_ValueOnTheLeft_AddsPrimaryKeyAsync() {
    var id = _probeId;
    var sql = _rowSql(rows => rows.Where(r => id == r.Data.OrderId));

    await Assert.That(sql).Contains("w.id = @");
  }

  /// <summary>
  /// The shape a GraphQL list field with filtering produces: the repository projects and orders, and the
  /// filter is applied to the projected model afterward.
  /// </summary>
  [Test]
  public async Task ProjectedForm_AfterOrderBy_AddsPrimaryKeyAsync() {
    var id = _probeId;
    var sql = _projectedSql(models => models.OrderBy(x => x.OrderId).Where(x => x.OrderId == id));

    await Assert.That(sql).Contains("w.id = @");
  }

  /// <summary>A stream-id conjunct among others still adds the primary key.</summary>
  [Test]
  public async Task ProjectedForm_StreamIdInConjunction_AddsPrimaryKeyAsync() {
    var id = _probeId;
    var sql = _projectedSql(models => models.Where(x => x.Title == "a" && x.OrderId == id));

    await Assert.That(sql).Contains("w.id = @");
  }

  /// <summary>A set of stream ids is answered by the primary key too.</summary>
  [Test]
  public async Task ProjectedForm_StreamIdContains_AddsPrimaryKeyAsync() {
    var ids = new List<Guid> { _probeId, _otherId };
    var sql = _projectedSql(models => models.Where(x => ids.Contains(x.OrderId)));

    await Assert.That(sql).Contains("w.id = ANY (");
  }

  /// <summary>A set held in an array, whose <c>Contains</c> is a static method rather than the list's own, is answered too.</summary>
  [Test]
  public async Task ProjectedForm_StreamIdInAnArray_AddsPrimaryKeyAsync() {
    var ids = new[] { _probeId, _otherId };
    var sql = _projectedSql(models => models.Where(x => ids.Contains(x.OrderId)));

    await Assert.That(sql).Contains("w.id = ANY (");
  }

  /// <summary>A nullable value lifts the comparison to <c>Guid?</c>, and the row's id is compared the same way.</summary>
  [Test]
  public async Task ProjectedForm_StreamIdEqualsANullableValue_AddsPrimaryKeyAsync() {
    Guid? id = _probeId;
    var sql = _projectedSql(models => models.Where(x => x.OrderId == id));

    await Assert.That(sql).Contains("w.id = @");
  }

  /// <summary>A filter holding a lambda of its own moves beneath the projection with that lambda intact.</summary>
  [Test]
  public async Task ProjectedForm_AFilterWithANestedLambda_MovesBeneathTheProjectionAsync() {
    var id = _probeId;
    var sql = _projectedSql(models => models.Where(x => x.OrderId == id && x.Tags.Any(t => t == "rush")));

    await Assert.That(sql).Contains("w.id = @");
  }

  /// <summary>The original predicate is kept, so results never depend on the two ids agreeing.</summary>
  [Test]
  public async Task ProjectedForm_StreamIdEquality_KeepsTheDocumentPredicateAsync() {
    var id = _probeId;
    var sql = _projectedSql(models => models.Where(x => x.OrderId == id));

    await Assert.That(sql).Contains("OrderId");
  }

  // ========================================
  // Projected filters reach promoted columns
  // ========================================

  /// <summary>A projected filter on a promoted field compares its column, as the row form does.</summary>
  [Test]
  public async Task ProjectedForm_PhysicalField_ReadsTheColumnAsync() {
    var sql = _projectedSql(models => models.Where(x => x.Price >= 50m));

    await Assert.That(sql).Contains("w.price >= ");
    await Assert.That(sql).DoesNotContain("'Price'");
  }

  /// <summary>A projected sort on a promoted field orders by its column, so an index can supply the order.</summary>
  [Test]
  public async Task ProjectedOrderBy_PhysicalField_OrdersByTheColumnAsync() {
    var sql = _projectedSql(models => models.OrderBy(x => x.Price));

    await Assert.That(sql).Contains("ORDER BY w.price");
  }

  /// <summary>A secondary sort follows its primary sort beneath the projection.</summary>
  [Test]
  public async Task ProjectedThenBy_PhysicalField_OrdersByTheColumnAsync() {
    var sql = _projectedSql(models => models.OrderBy(x => x.Title).ThenByDescending(x => x.Price));

    await Assert.That(sql).Contains("w.price DESC");
  }

  /// <summary>Paging after a projected sort keeps the sort on the column.</summary>
  [Test]
  public async Task ProjectedOrderByThenSkip_OrdersByTheColumnAsync() {
    var sql = _projectedSql(models => models.OrderBy(x => x.Price).Skip(5).Take(10));

    await Assert.That(sql).Contains("ORDER BY w.price");
  }

  /// <summary>A projection over the model reads a promoted field from its column.</summary>
  [Test]
  public async Task ProjectedSelect_PhysicalField_ReadsTheColumnAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data).Select(x => new { x.OrderId, x.Price }).ToQueryString();

    await Assert.That(sql).Contains("w.price");
    await Assert.That(sql).DoesNotContain("'Price'");
  }

  // ========================================
  // A read of the stream id reads the row's id (#2423)
  // ========================================

  /// <summary>A row-form projection of the stream id reads the row's id, so the document is not read for it.</summary>
  [Test]
  public async Task RowFormSelect_StreamId_ReadsTheRowIdAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<OrderModel>>()
      .Where(r => r.Data.Title == "a")
      .Select(r => new { r.Data.OrderId, r.Data.Price })
      .ToQueryString();

    await Assert.That(sql).Contains("SELECT w.id AS \"OrderId\", w.price AS \"Price\"");
    await Assert.That(sql).DoesNotContain("'OrderId'");
  }

  /// <summary>The projected form an <c>IQueryable</c> composer writes, <c>Select(r =&gt; r.Data).Select(x =&gt; x.Id)</c>, reads the row's id.</summary>
  [Test]
  public async Task ProjectedSelect_StreamId_ReadsTheRowIdAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data).Select(x => x.OrderId).ToQueryString();

    await Assert.That(sql).Contains("SELECT w.id");
    await Assert.That(sql).DoesNotContain("'OrderId'");
  }

  /// <summary>A projection of the model whose members include the stream id reads it from the row, beside the promoted column.</summary>
  [Test]
  public async Task ProjectedSelect_AnonymousTypeWithStreamId_ReadsTheRowIdAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data)
      .Where(x => x.Title == "a")
      .Select(x => new { x.OrderId, x.Price, Urgent = x.Title.StartsWith("rush") })
      .ToQueryString();

    await Assert.That(sql).Contains("SELECT w.id AS \"OrderId\", w.price AS \"Price\", ");
    await Assert.That(sql).DoesNotContain("'OrderId'");
  }

  /// <summary>A sort on the stream id orders by the primary key.</summary>
  [Test]
  public async Task ProjectedOrderBy_StreamId_OrdersByTheRowIdAsync() {
    var sql = _projectedSql(models => models.OrderBy(x => x.Title).ThenByDescending(x => x.OrderId));

    await Assert.That(sql).Contains("w.id DESC");
    await Assert.That(sql).DoesNotContain("'OrderId'");
  }

  /// <summary>A grouping key on the stream id groups by the primary key, and the key read back is the row's id.</summary>
  [Test]
  public async Task ProjectedGroupBy_StreamId_GroupsByTheRowIdAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data)
      .GroupBy(x => x.OrderId)
      .Select(g => new { g.Key, Count = g.Count() })
      .ToQueryString();

    await Assert.That(sql).Contains("GROUP BY w.id");
    await Assert.That(sql).DoesNotContain("'OrderId'");
  }

  /// <summary>An aggregate over the stream id reads the primary key.</summary>
  [Test]
  public async Task ProjectedMax_StreamId_ReadsTheRowIdAsync() {
    await using var db = _newContext();
    var query = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data);
    var rewritten = new StreamIdPrimaryKeyRewriter().Visit(
      System.Linq.Expressions.Expression.Call(null,
        typeof(Queryable).GetMethods().Single(m => m.Name == nameof(Queryable.Max) && m.GetGenericArguments().Length == 2)
          .MakeGenericMethod(typeof(OrderModel), typeof(Guid)),
        query.Expression,
        System.Linq.Expressions.Expression.Quote((System.Linq.Expressions.Expression<Func<OrderModel, Guid>>)(x => x.OrderId))));

    await Assert.That(rewritten.ToString()).Contains(".Id)");
    await Assert.That(rewritten.ToString()).DoesNotContain("OrderId");
  }

  /// <summary>A nullable stream id read from a row reads its id, lifted to <c>Guid?</c>: a row always has one.</summary>
  [Test]
  public async Task NullableStreamId_Select_ReadsTheRowIdAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<DraftModel>>().Select(r => r.Data).Select(x => x.DraftId).ToQueryString();

    await Assert.That(sql).Contains("SELECT w.id");
    await Assert.That(sql).DoesNotContain("'DraftId'");
  }

  /// <summary>A filter on the stream id keeps reading the document beside the key, as #2303 settled: only reads are moved.</summary>
  [Test]
  public async Task FilterOnStreamId_StillKeepsTheDocumentTestAsync() {
    var id = _probeId;
    var sql = _projectedSql(models => models.Where(x => x.OrderId == id).OrderBy(x => x.OrderId));

    await Assert.That(sql).Contains("'OrderId'");
    await Assert.That(sql).Contains("ORDER BY w.id");
  }

  /// <summary>A read of the stream id over a group's members reads each member row's id.</summary>
  [Test]
  public async Task GroupedMembers_MaxOfStreamId_ReadsTheRowIdAsync() {
    await using var db = _newContext();
    var query = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data)
      .GroupBy(x => x.Title)
      .Select(g => new { g.Key, Last = g.Max(x => x.OrderId) });

    var rewritten = new StreamIdPrimaryKeyRewriter().Visit(query.Expression).ToString();

    await Assert.That(rewritten).Contains("Max(x => x.Id)");
    await Assert.That(rewritten).DoesNotContain("OrderId");
  }

  /// <summary>
  /// A filter over a group's members tests the document, as a top-level filter does: a design choice (#2423) that only
  /// reads move to the row's id, so a filter never finds a row by its id that its document would not match.
  /// </summary>
  [Test]
  public async Task GroupedMembers_CountWhereStreamId_KeepsTheDocumentTestAsync() {
    var id = _probeId;
    await using var db = _newContext();
    var query = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data)
      .GroupBy(x => x.Title)
      .Select(g => new { g.Key, Matching = g.Count(x => x.OrderId == id) });

    var rewritten = new StreamIdPrimaryKeyRewriter().Visit(query.Expression).ToString();

    await Assert.That(rewritten).Contains("x.Data.OrderId ==");
  }

  /// <summary>A subquery filter inside a projection tests the document too; the subquery's own reads still read the row's id.</summary>
  [Test]
  public async Task SubqueryInsideAProjection_KeepsItsFilterAndReadsItsIdAsync() {
    var id = _probeId;
    await using var db = _newContext();
    var others = db.Set<PerspectiveRow<OrderModel>>();
    var query = db.Set<PerspectiveRow<OrderModel>>()
      .Select(r => new {
        Same = others.Where(o => o.Data.OrderId == id).Select(o => o.Data.OrderId).FirstOrDefault(),
      });

    var rewritten = new StreamIdPrimaryKeyRewriter().Visit(query.Expression).ToString();

    await Assert.That(rewritten).Contains("o.Data.OrderId ==");
    await Assert.That(rewritten).Contains("Select(o => o.Id)");
  }

  /// <summary>A model whose stream id is not registered keeps reading it from the document.</summary>
  [Test]
  public async Task UnregisteredModel_Select_KeepsTheDocumentAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<UnregisteredModel>>().Select(r => r.Data).Select(x => x.UnregisteredId).ToQueryString();

    await Assert.That(sql).Contains("'UnregisteredId'");
  }

  /// <summary>A projection of another Guid member of the model still reads the document.</summary>
  [Test]
  public async Task ProjectedSelect_AnotherGuidMember_KeepsTheDocumentAsync() {
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data).Select(x => x.CustomerId).ToQueryString();

    await Assert.That(sql).Contains("'CustomerId'");
  }

  // ========================================
  // Left alone
  // ========================================

  /// <summary>An equality under OR cannot be narrowed to one row, so nothing is added.</summary>
  [Test]
  public async Task StreamIdUnderOr_IsLeftAloneAsync() {
    var id = _probeId;
    var sql = _projectedSql(models => models.Where(x => x.OrderId == id || x.Title == "a"));

    await Assert.That(sql).DoesNotContain("w.id = @");
  }

  /// <summary>An inequality says nothing the primary key can serve.</summary>
  [Test]
  public async Task StreamIdInequality_IsLeftAloneAsync() {
    var id = _probeId;
    var sql = _rowSql(rows => rows.Where(r => r.Data.OrderId != id));

    await Assert.That(sql).DoesNotContain("w.id = @");
    await Assert.That(sql).DoesNotContain("w.id <> @");
  }

  /// <summary>The stream id compared with another field of the same row names no single row, so nothing is added.</summary>
  [Test]
  public async Task StreamIdComparedWithAnotherField_IsLeftAloneAsync() {
    var sql = _projectedSql(models => models.Where(x => x.OrderId == x.CustomerId));

    await Assert.That(sql).DoesNotContain("w.id =");
  }

  /// <summary>An operator that does not commute with the projection is left where it is.</summary>
  [Test]
  public async Task ProjectedTakeWhile_IsLeftWhereItIsAsync() {
    var id = _probeId;
    await using var db = _newContext();
    var query = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data).TakeWhile(x => x.OrderId == id);

    var rewritten = new StreamIdPrimaryKeyRewriter().Visit(query.Expression);

    await Assert.That(rewritten).IsSameReferenceAs(query.Expression);
  }

  /// <summary>
  /// A secondary sort that takes a comparer cannot move beneath the projection, so the primary sort beneath it
  /// stays where it was too, and the query is the one that was written.
  /// </summary>
  [Test]
  public async Task ProjectedThenByWithAComparer_KeepsTheQueryAsWrittenAsync() {
    await using var db = _newContext();
    var query = db.Set<PerspectiveRow<OrderModel>>().Select(r => r.Data)
      .OrderBy(x => x.Title).ThenBy(x => x.Title, StringComparer.Ordinal);

    var rewritten = new StreamIdPrimaryKeyRewriter().Visit(query.Expression);

    await Assert.That(rewritten).IsSameReferenceAs(query.Expression);
  }

  /// <summary>A filter after paging does not commute with it, so it stays above the projection.</summary>
  [Test]
  public async Task ProjectedFilterAfterSkip_IsNotHoistedAsync() {
    var id = _probeId;
    var sql = _projectedSql(models => models.OrderBy(x => x.Title).Skip(5).Where(x => x.OrderId == id));

    await Assert.That(sql).DoesNotContain("w.id = @");
  }

  // ========================================
  // A null value never reaches the primary key
  // ========================================

  /// <summary>A nullable stream id compared with a value that is not null is answered by the primary key.</summary>
  [Test]
  public async Task NullableStreamId_EqualsAValue_AddsPrimaryKeyAsync() {
    Guid? id = _probeId;
    var sql = _draftSql(models => models.Where(x => x.DraftId == id));

    await Assert.That(sql).Contains("w.id = @");
  }

  /// <summary>
  /// The primary key is never null, so a comparison with null keeps finding the documents with no stream id.
  /// This is the shape a GraphQL <c>eq: null</c> filter produces.
  /// </summary>
  [Test]
  public async Task NullableStreamId_EqualsNull_IsLeftAloneAsync() {
    var sql = _draftSql(models => models.Where(x => x.DraftId == null));

    await Assert.That(sql).DoesNotContain("w.id");
  }

  /// <summary>A captured value that happens to be null is settled from the parameter, and the key is dropped.</summary>
  [Test]
  public async Task NullableStreamId_EqualsANullVariable_IsLeftAloneAsync() {
    Guid? id = null;
    var sql = _draftSql(models => models.Where(x => x.DraftId == id));

    await Assert.That(sql).DoesNotContain("w.id");
  }

  /// <summary>A set of nullable ids can hold null, so it stays a document search.</summary>
  [Test]
  public async Task NullableStreamId_InASetThatCanHoldNull_IsLeftAloneAsync() {
    var ids = new List<Guid?> { _probeId, null };
    var sql = _draftSql(models => models.Where(x => ids.Contains(x.DraftId)));

    await Assert.That(sql).DoesNotContain("w.id");
  }

  /// <summary>A model whose stream id is not registered compiles exactly as before.</summary>
  [Test]
  public async Task UnregisteredModel_IsLeftAloneAsync() {
    var id = _probeId;
    await using var db = _newContext();
    var sql = db.Set<PerspectiveRow<UnregisteredModel>>().Where(r => r.Data.UnregisteredId == id).ToQueryString();

    await Assert.That(sql).DoesNotContain("w.id = @");
  }

  // ========================================
  // A strongly-typed stream id (#3097)
  // ========================================

  private const string KEY_EQUALITY = "w.id = @";
  private static readonly string _keyInSet = $"{EntityFrameworkCoreLineExpectations.StrongIdKey("w")} = ANY (";
  private const string DOCUMENT_ORDER_ID = "'OrderId'";
  private const string ROW_ID = "w.id";
  private const string SELECT_ROW_ID = "SELECT w.id";

  // A strongly-typed id takes a UUIDv7 only.
  private static readonly Guid _typedProbeId = new("018f2a6e-0000-7000-8000-000000000001");
  private static readonly Guid _typedOtherId = new("018f2a6e-0000-7000-8000-000000000002");

  /// <summary>A model whose stream id is a strongly-typed id, as the docs recommend.</summary>
  [SuppressIndexAdvisory("this model exists to compile queries, never to run them")]
  public class TypedOrderModel {
    [StreamId]
    public TestOrderId OrderId { get; init; }

    public string Title { get; init; } = string.Empty;

    public TestOrderId ParentId { get; init; }
  }

  /// <summary>A model whose strongly-typed stream id is nullable, so a document can hold none.</summary>
  [SuppressIndexAdvisory("this model exists to compile queries, never to run them")]
  public class TypedDraftModel {
    [StreamId]
    public TestOrderId? DraftId { get; init; }

    public string Title { get; init; } = string.Empty;
  }

  /// <summary>The strongly-typed models mapped as a generated context maps them: the ids are uuid scalars (#2518).</summary>
  private sealed class TypedOrderDbContext(DbContextOptions<TypedOrderDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<TypedOrderModel>>(entity => OrderDbContextMapping.MapRow(entity, "wh_per_typed_order"));
      modelBuilder.Entity<PerspectiveRow<TypedDraftModel>>(entity => OrderDbContextMapping.MapRow(entity, "wh_per_typed_draft"));
      global::Whizbang.Data.EFCore.Postgres.Perspectives.WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  private static class OrderDbContextMapping {
    internal static void MapRow<TModel>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<PerspectiveRow<TModel>> entity, string table)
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

  private static readonly DbContextOptions<TypedOrderDbContext> _typedOptions =
    new DbContextOptionsBuilder<TypedOrderDbContext>()
      // UseWhizbangFunctions, as every generated context: it registers the strong-id mapping and its rewrites.
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  private static TypedOrderDbContext _newTypedContext() {
    StreamIdRegistry.Register<TypedOrderModel>(nameof(TypedOrderModel.OrderId));
    StreamIdRegistry.Register<TypedDraftModel>(nameof(TypedDraftModel.DraftId));
    return new TypedOrderDbContext(_typedOptions);
  }

  private static string _typedRowSql(Func<IQueryable<PerspectiveRow<TypedOrderModel>>, IQueryable<PerspectiveRow<TypedOrderModel>>> shape) {
    using var db = _newTypedContext();
    return shape(db.Set<PerspectiveRow<TypedOrderModel>>()).ToQueryString();
  }

  private static string _typedSql(Func<IQueryable<TypedOrderModel>, IQueryable<TypedOrderModel>> shape) {
    using var db = _newTypedContext();
    return shape(db.Set<PerspectiveRow<TypedOrderModel>>().Select(r => r.Data)).ToQueryString();
  }

  private static string _typedDraftSql(Func<IQueryable<TypedDraftModel>, IQueryable<TypedDraftModel>> shape) {
    using var db = _newTypedContext();
    return shape(db.Set<PerspectiveRow<TypedDraftModel>>().Select(r => r.Data)).ToQueryString();
  }

  /// <summary>A row-form equality on a strongly-typed stream id is answered by the primary key, through the id's Guid.</summary>
  [Test]
  public async Task StrongId_RowForm_StreamIdEquality_AddsPrimaryKeyAsync() {
    var id = TestOrderId.From(_typedProbeId);
    var sql = _typedRowSql(rows => rows.Where(r => r.Data.OrderId == id));

    await Assert.That(sql).Contains(KEY_EQUALITY);
  }

  /// <summary>The value may be on either side of the equality.</summary>
  [Test]
  public async Task StrongId_RowForm_ValueOnTheLeft_AddsPrimaryKeyAsync() {
    var id = TestOrderId.From(_typedProbeId);
    var sql = _typedRowSql(rows => rows.Where(r => id == r.Data.OrderId));

    await Assert.That(sql).Contains(KEY_EQUALITY);
  }

  /// <summary>
  /// The shape a GraphQL list field with filtering produces (#3097): the repository projects and orders, and the filter
  /// on the projected model names the id through the type's factory. Both reach the primary key.
  /// </summary>
  [Test]
  public async Task StrongId_ProjectedForm_AfterOrderBy_AddsPrimaryKeyAsync() {
    var guid = _typedProbeId;
    var sql = _typedSql(models => models.OrderBy(x => x.OrderId).Where(x => x.OrderId == TestOrderId.From(guid)));

    await Assert.That(sql).Contains(KEY_EQUALITY);
    await Assert.That(sql).Contains("ORDER BY w.id");
  }

  /// <summary>The document test is kept beside the key, so a document in either stored form is still tested as before.</summary>
  [Test]
  public async Task StrongId_ProjectedForm_KeepsTheDocumentPredicateAsync() {
    var id = TestOrderId.From(_typedProbeId);
    var sql = _typedSql(models => models.Where(x => x.OrderId == id));

    await Assert.That(sql).Contains(KEY_EQUALITY);
    await Assert.That(sql).Contains(DOCUMENT_ORDER_ID);
  }

  /// <summary>
  /// A set of strongly-typed stream ids is answered by the primary key, read as the id type: a cast of the uuid to uuid,
  /// which PostgreSQL drops when it parses the query (the integration tests plan it on the key).
  /// </summary>
  [Test]
  public async Task StrongId_ProjectedForm_StreamIdContains_AddsPrimaryKeyAsync() {
    var ids = new List<TestOrderId> { TestOrderId.From(_typedProbeId), TestOrderId.From(_typedOtherId) };
    var sql = _typedSql(models => models.Where(x => ids.Contains(x.OrderId)));

    await Assert.That(sql).Contains(_keyInSet);
  }

  /// <summary>A set held in an array is answered too.</summary>
  [Test]
  public async Task StrongId_ProjectedForm_StreamIdInAnArray_AddsPrimaryKeyAsync() {
    var ids = new[] { TestOrderId.From(_typedProbeId), TestOrderId.From(_typedOtherId) };
    var sql = _typedSql(models => models.Where(x => ids.Contains(x.OrderId)));

    await Assert.That(sql).Contains(_keyInSet);
  }

  /// <summary>A projection of a strongly-typed stream id reads the row's id, as the id type, and not the document.</summary>
  [Test]
  public async Task StrongId_ProjectedSelect_StreamId_ReadsTheRowIdAsync() {
    await using var db = _newTypedContext();
    var sql = db.Set<PerspectiveRow<TypedOrderModel>>().Select(r => r.Data).Select(x => new { x.OrderId, x.Title }).ToQueryString();

    await Assert.That(sql).Contains(SELECT_ROW_ID);
    await Assert.That(sql).DoesNotContain(DOCUMENT_ORDER_ID);
  }

  /// <summary>
  /// A sort on a strongly-typed stream id orders by the primary key, read as the id type: a cast of the uuid to uuid,
  /// which PostgreSQL drops when it parses the query, so the key's index can supply the order.
  /// </summary>
  [Test]
  public async Task StrongId_ProjectedOrderBy_StreamId_OrdersByTheRowIdAsync() {
    var sql = _typedSql(models => models.OrderBy(x => x.Title).ThenByDescending(x => x.OrderId));

    await Assert.That(sql).Contains($"{EntityFrameworkCoreLineExpectations.StrongIdKey("w")} DESC");
    await Assert.That(sql).DoesNotContain(DOCUMENT_ORDER_ID);
  }

  /// <summary>A nullable strongly-typed stream id read from a row reads its id: a row always has one.</summary>
  [Test]
  public async Task StrongId_NullableStreamId_Select_ReadsTheRowIdAsync() {
    await using var db = _newTypedContext();
    var sql = db.Set<PerspectiveRow<TypedDraftModel>>().Select(r => r.Data).Select(x => x.DraftId).ToQueryString();

    await Assert.That(sql).Contains(SELECT_ROW_ID);
    await Assert.That(sql).DoesNotContain("'DraftId'");
  }

  /// <summary>Another strongly-typed member of the model is no stream id, and keeps reading the document.</summary>
  [Test]
  public async Task StrongId_AnotherStrongIdMember_IsLeftAloneAsync() {
    var id = TestOrderId.From(_typedProbeId);
    var sql = _typedSql(models => models.Where(x => x.ParentId == id).OrderBy(x => x.ParentId));

    await Assert.That(sql).DoesNotContain(ROW_ID);
  }

  /// <summary>An equality under OR is left alone, as for a Guid stream id.</summary>
  [Test]
  public async Task StrongId_StreamIdUnderOr_IsLeftAloneAsync() {
    var id = TestOrderId.From(_typedProbeId);
    var sql = _typedSql(models => models.Where(x => x.OrderId == id || x.Title == "a"));

    await Assert.That(sql).DoesNotContain(KEY_EQUALITY);
  }

  /// <summary>The stream id compared with another member of the same row names no single row, so nothing is added.</summary>
  [Test]
  public async Task StrongId_StreamIdComparedWithAnotherMember_IsLeftAloneAsync() {
    var sql = _typedSql(models => models.Where(x => x.OrderId == x.ParentId));

    await Assert.That(sql).DoesNotContain("w.id =");
  }

  /// <summary>A set that is a query of its own is tested for the row's id too, read as the id type.</summary>
  [Test]
  public async Task StrongId_ContainsOverASubquery_AddsPrimaryKeyAsync() {
    await using var db = _newTypedContext();
    var others = db.Set<PerspectiveRow<TypedOrderModel>>();
    var sql = db.Set<PerspectiveRow<TypedOrderModel>>().Select(r => r.Data)
      .Where(x => others.Where(o => o.Data.Title == "a").Select(o => o.Data.ParentId).Contains(x.OrderId))
      .ToQueryString();

    await Assert.That(sql).Contains($"{EntityFrameworkCoreLineExpectations.StrongIdKey("w")} IN (");
  }

  /// <summary>
  /// A strongly-typed stream id compared with an id read from another row, in a correlated subquery, is answered by the
  /// key too: the other row's id is converted to its Guid in SQL.
  /// </summary>
  [Test]
  public async Task StrongId_ComparedWithAnIdFromAnotherRow_AddsPrimaryKeyAsync() {
    await using var db = _newTypedContext();
    var others = db.Set<PerspectiveRow<TypedOrderModel>>();
    var query = db.Set<PerspectiveRow<TypedOrderModel>>()
      .Where(r => others.Where(o => o.Data.OrderId == r.Data.ParentId).Select(o => o.Data.Title).Any());

    var rewritten = new StreamIdPrimaryKeyRewriter().Visit(query.Expression).ToString();

    await Assert.That(rewritten).Contains("o.Id == Convert(r.Data.ParentId");
    await Assert.That(rewritten).Contains("o.Data.OrderId == r.Data.ParentId");
  }

  /// <summary>A nullable strongly-typed stream id compared with a value that is not null is answered by the primary key.</summary>
  [Test]
  public async Task StrongId_NullableStreamId_EqualsAValue_AddsPrimaryKeyAsync() {
    TestOrderId? id = TestOrderId.From(_typedProbeId);
    var sql = _typedDraftSql(models => models.Where(x => x.DraftId == id));

    await Assert.That(sql).Contains(KEY_EQUALITY);
  }

  /// <summary>The primary key is never null, so a comparison with null keeps finding the documents with no stream id.</summary>
  [Test]
  public async Task StrongId_NullableStreamId_EqualsNull_IsLeftAloneAsync() {
    var sql = _typedDraftSql(models => models.Where(x => x.DraftId == null));

    await Assert.That(sql).DoesNotContain(ROW_ID);
  }

  /// <summary>A captured value that happens to be null is settled from the parameter, and the key is dropped.</summary>
  [Test]
  public async Task StrongId_NullableStreamId_EqualsANullVariable_IsLeftAloneAsync() {
    TestOrderId? id = null;
    var sql = _typedDraftSql(models => models.Where(x => x.DraftId == id));

    await Assert.That(sql).DoesNotContain(ROW_ID);
  }

  /// <summary>A set of nullable strongly-typed ids can hold null, so it stays a document search.</summary>
  [Test]
  public async Task StrongId_NullableStreamId_InASetThatCanHoldNull_IsLeftAloneAsync() {
    var ids = new List<TestOrderId?> { TestOrderId.From(_typedProbeId), null };
    var sql = _typedDraftSql(models => models.Where(x => ids.Contains(x.DraftId)));

    await Assert.That(sql).DoesNotContain(ROW_ID);
  }
}
