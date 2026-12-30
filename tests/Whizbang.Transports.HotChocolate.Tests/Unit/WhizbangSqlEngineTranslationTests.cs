// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using HotChocolate;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Filters.Expressions;
using HotChocolate.Data.Sorting;
using HotChocolate.Execution;
using HotChocolate.Language;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;
using Whizbang.Transports.HotChocolate.Querying;

namespace Whizbang.Transports.HotChocolate.Tests.Unit;

/// <summary>A model for the SQL engine's translation tests.</summary>
public sealed record EngineItem {
  public Guid Id { get; init; }
  public string Name { get; init; } = "";
  public int Count { get; init; }
  public EngineMood Mood { get; init; }
  public List<string> Tags { get; init; } = [];
  public List<EngineLine> Lines { get; init; } = [];
  public Dictionary<string, int> Counts { get; init; } = [];
  public float[]? Embedding { get; init; }
  public EngineShape? Shape { get; init; }
  public List<List<string>> Matrix { get; init; } = [];
}

/// <summary>An abstract member, stored with its discriminator.</summary>
public abstract record EngineShape {
  public string Label { get; init; } = "";
}

/// <summary>A subtype of <see cref="EngineShape"/>.</summary>
public sealed record EngineCircle : EngineShape {
  public double Radius { get; init; }
}

/// <summary>A host's own filter input for <see cref="EngineItem"/>: a computed field, which names no member.</summary>
public sealed class HostEngineItemFilterInput : global::HotChocolate.Data.Filters.FilterInputType<EngineItem> {
  protected override void Configure(IFilterInputTypeDescriptor<EngineItem> descriptor) =>
    descriptor.Field(value => value.Name + "!").Name("shout");
}

/// <summary>A host's own sort input for <see cref="EngineItem"/>: a computed field, which names no member.</summary>
public sealed class HostEngineItemSortInput : global::HotChocolate.Data.Sorting.SortInputType<EngineItem> {
  protected override void Configure(ISortInputTypeDescriptor<EngineItem> descriptor) =>
    descriptor.Field(value => value.Name + "!").Name("shout");
}

/// <summary>A host's own string operation (<c>like</c>), handled on the queryable path as equality.</summary>
public sealed class HostLikeHandler(global::HotChocolate.Types.InputParser inputParser)
    : global::HotChocolate.Data.Filters.Expressions.QueryableStringEqualsHandler(inputParser) {
  /// <summary>The operation's id.</summary>
  public const int LIKE = 1025;

  protected override int Operation => LIKE;
}

/// <summary>The filter input of <see cref="EngineShape"/> with its subtype field, as the generator declares it.</summary>
public sealed class EngineShapeFilterInput : global::HotChocolate.Data.Filters.FilterInputType<EngineShape> {
  protected override void Configure(IFilterInputTypeDescriptor<EngineShape> descriptor) =>
    descriptor.Field(value => value as EngineCircle).Name("asEngineCircle");
}

/// <summary>The sort input of <see cref="EngineShape"/> with its subtype field, as the generator declares it.</summary>
public sealed class EngineShapeSortInput : global::HotChocolate.Data.Sorting.SortInputType<EngineShape> {
  protected override void Configure(ISortInputTypeDescriptor<EngineShape> descriptor) =>
    descriptor.Field(value => value as EngineCircle).Name("asEngineCircle");
}

/// <summary>
/// A model whose member map holds less than <see cref="EngineItem"/>'s filter and sort types offer: a list without its
/// element, and no <c>Count</c>. The translators are given <see cref="EngineItem"/>'s types with this model.
/// </summary>
public sealed record EnginePartialMap;

/// <summary>A model with no member map at all.</summary>
public sealed record EngineUnmapped;

/// <summary>
/// A host's own row filter input: a row member the row has no column for, and a computed field naming no member.
/// </summary>
public sealed class HostRowFilterInput : global::HotChocolate.Data.Filters.FilterInputType<PerspectiveRow<EngineItem>> {
  protected override void Configure(IFilterInputTypeDescriptor<PerspectiveRow<EngineItem>> descriptor) {
    descriptor.BindFieldsExplicitly();
    descriptor.Field(row => row.DeletedAt);
    descriptor.Field(row => row.Version + 1).Name("bumped");
  }
}

/// <summary>A host's own row sort input, as <see cref="HostRowFilterInput"/>.</summary>
public sealed class HostRowSortInput : global::HotChocolate.Data.Sorting.SortInputType<PerspectiveRow<EngineItem>> {
  protected override void Configure(ISortInputTypeDescriptor<PerspectiveRow<EngineItem>> descriptor) {
    descriptor.BindFieldsExplicitly();
    descriptor.Field(row => row.DeletedAt);
    descriptor.Field(row => row.Version + 1).Name("bumped");
  }
}

/// <summary>An enumeration the engine binds by name.</summary>
public enum EngineMood { Calm, Loud }

/// <summary>A list element.</summary>
public sealed record EngineLine {
  public string Sku { get; init; } = "";
}

/// <summary>
/// Whizbang's SQL engine translates a lens field's GraphQL arguments into the query its source reads (#3166): every
/// filter operation and shape, the request's ordering, vector distance, paging, projection, a lens's default filter,
/// and a refusal, never a fallback, for what it cannot translate. The source here records the query instead of running
/// it, so each test reads exactly what the engine asked for.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/PerspectiveFilterTranslator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/PerspectiveSortTranslator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/WhizbangSqlProviders.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/WhizbangLensDefaultFilter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/WhizbangVectorDistance.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/PerspectiveRowSelection.cs</code-under-test>
[NotInParallel(nameof(WhizbangSqlEngineTranslationTests))]
public class WhizbangSqlEngineTranslationTests {
  private static PerspectiveQueryMember _scalar(string name, Type type) => new(name, name, type, PerspectiveQueryMemberShape.Scalar);

  static WhizbangSqlEngineTranslationTests() {
    PerspectiveQueryMemberRegistry.Register<EngineItem>([
      _scalar("Id", typeof(Guid)),
      _scalar("Name", typeof(string)),
      _scalar("Count", typeof(int)),
      _scalar("Mood", typeof(EngineMood)) with { EnumAsName = true },
      new PerspectiveQueryMember("Tags", "Tags", typeof(List<string>), PerspectiveQueryMemberShape.List) {
        Element = _scalar("", typeof(string)),
      },
      new PerspectiveQueryMember("Lines", "Lines", typeof(List<EngineLine>), PerspectiveQueryMemberShape.List) {
        Element = new PerspectiveQueryMember("", "", typeof(EngineLine), PerspectiveQueryMemberShape.Composite) { Members = [_scalar("Sku", typeof(string))] },
      },
      new PerspectiveQueryMember("Counts", "Counts", typeof(Dictionary<string, int>), PerspectiveQueryMemberShape.Dictionary) {
        Element = _scalar("", typeof(int)),
      },
      new PerspectiveQueryMember("Embedding", "Embedding", typeof(float[]), PerspectiveQueryMemberShape.List) {
        Element = _scalar("", typeof(float)),
      },
      new PerspectiveQueryMember("Shape", "Shape", typeof(EngineShape), PerspectiveQueryMemberShape.Composite) {
        Members = [_scalar("Label", typeof(string))],
        Discriminator = "$type",
        Subtypes = [new PerspectiveQueryMemberSubtype("EngineCircle", typeof(EngineCircle), [_scalar("Radius", typeof(double)), _scalar("Label", typeof(string))])],
      },
      new PerspectiveQueryMember("Matrix", "Matrix", typeof(List<List<string>>), PerspectiveQueryMemberShape.List) {
        Element = new PerspectiveQueryMember("", "", typeof(List<string>), PerspectiveQueryMemberShape.List) { Element = _scalar("", typeof(string)) },
      },
    ]);
  }

  // Registered beside EngineItem's map, so the translators can be shown a map that does not place what a type offers.
  private static readonly bool _partialRegistered = _registerPartial();

  private static bool _registerPartial() {
    PerspectiveQueryMemberRegistry.Register<EnginePartialMap>([
      _scalar("Name", typeof(string)),
      new PerspectiveQueryMember("Tags", "Tags", typeof(List<string>), PerspectiveQueryMemberShape.List),
    ]);
    return true;
  }

  private sealed class RecordingSource : IPerspectiveQuerySource<EngineItem> {
    public List<PerspectiveQuery> Queries { get; } = [];
    public int Total { get; set; } = 3;

    public Task<PerspectiveQueryResult<EngineItem>> ReadAsync(
        PerspectiveQuery query, QueryScope? scope = null, bool includeTotalCount = false, CancellationToken cancellationToken = default) {
      Queries.Add(query);
      var take = query.Take ?? Total;
      IReadOnlyList<PerspectiveRow<EngineItem>> rows = [.. Enumerable.Range(0, Math.Max(0, Math.Min(take, Total - (query.Skip ?? 0)))).Select(_row)];
      return Task.FromResult(new PerspectiveQueryResult<EngineItem>(rows, includeTotalCount ? Total : null));
    }

    private static PerspectiveRow<EngineItem> _row(int index) => new() {
      Id = Guid.Parse($"01900000-0000-7000-8000-00000000000{index}"),
      Data = new EngineItem { Name = "item-" + index, Count = index },
      Metadata = new PerspectiveMetadata(),
      Scope = new PerspectiveScope(),
      CreatedAt = DateTime.UnixEpoch,
      UpdatedAt = DateTime.UnixEpoch,
      Version = 1,
    };
  }

  private static (ServiceProvider Provider, RecordingSource Source) _services(bool paged, string? defaultFilter) =>
    _services(paged, defaultFilter, hostAdditions: false);

  private static (ServiceProvider Provider, RecordingSource Source) _services(bool paged, string? defaultFilter, bool hostAdditions) {
    var source = new RecordingSource();
    var services = new ServiceCollection();
    services.AddGraphQL().WithoutRequestTimeLimit()
      .AddWhizbangLenses()
      .AddConvention<IFilterConvention>(new FilterConventionExtension(d => {
        d.BindRuntimeType<EngineShape, EngineShapeFilterInput>();
        if (hostAdditions) {
          // What a host may add to the convention: a computed field, and an operation of its own.
          d.BindRuntimeType<EngineItem, HostEngineItemFilterInput>();
          d.Operation(HostLikeHandler.LIKE).Name("like");
          d.Configure<StringOperationFilterInputType>(t => t.Operation(HostLikeHandler.LIKE).Type<StringType>());
          d.AddProviderExtension(new QueryableFilterProviderExtension(p => p.AddFieldHandler(context => new HostLikeHandler(context.InputParser))));
        }
      }))
      .AddConvention<ISortConvention>(new SortConventionExtension(d => {
        d.BindRuntimeType<EngineShape, EngineShapeSortInput>();
        if (hostAdditions) {
          d.BindRuntimeType<EngineItem, HostEngineItemSortInput>();
        }
      }))
      .AddQueryType(d => {
        d.Name(OperationTypeNames.Query);
        var field = d.Field("items");
        field = paged
          ? field.UsePaging<ObjectType<PerspectiveRow<EngineItem>>>(
              resolvePagingProvider: WhizbangSqlCursorPagingProvider.Resolve, options: new PagingOptions { IncludeTotalCount = true, MaxPageSize = 50 })
          : field.Type<NonNullType<ListType<NonNullType<ObjectType<PerspectiveRow<EngineItem>>>>>>().Use(WhizbangSqlLensFieldMiddleware.ReadAll);
        field = field.UseProjection<PerspectiveRow<EngineItem>>().UseFiltering<FilterInputType<PerspectiveRow<EngineItem>>>();
        if (defaultFilter is not null) {
          field = field.Use(WhizbangLensDefaultFilter.Create(defaultFilter));
        }
        field
          .Argument(WhizbangVectorDistance.ARGUMENT, a => a.Type(new InputObjectType(t => {
            t.Name("ItemsVectorDistanceInput");
            t.Field("embedding").Type<VectorDistanceInputType>();
            t.Field("name").Type<VectorDistanceInputType>();
          })))
          .Use(WhizbangVectorDistance.Middleware)
          .UseSorting<SortInputType<PerspectiveRow<EngineItem>>>()
          .Resolve(_ => new PerspectiveSqlLensQuery<EngineItem>(source));
      });
    return (services.BuildServiceProvider(), source);
  }

  private static async Task<(JsonElement Result, RecordingSource Source)> _runAsync(string query, bool paged = true, string? defaultFilter = null) {
    var (provider, source) = _services(paged, defaultFilter);
    await using var _ = provider;
    var result = await (await provider.GetRequestExecutorAsync()).ExecuteAsync(query);
    return (JsonElement.Parse(result.ToJson()), source);
  }

  private static readonly float[] _expectedVector = [1f, 0.5f];

  private static QueryPredicate? _filter(RecordingSource source) => source.Queries[^1].Filter;

  private static string _error(JsonElement result) =>
    result.TryGetProperty("errors", out var errors) ? errors[0].GetProperty("message").GetString()! : "";

  [Test]
  public async Task EveryComparisonAndTextOperation_IsTranslatedAsync() {
    string[] operations = [
      "eq: \"a\"", "neq: \"a\"", "in: [\"a\", \"b\"]", "nin: [\"a\"]", "contains: \"a\"", "ncontains: \"a\"",
      "startsWith: \"a\"", "nstartsWith: \"a\"", "endsWith: \"a\"", "nendsWith: \"a\"",
    ];
    foreach (var op in operations) {
      var (result, source) = await _runAsync($"{{ items(where: {{ data: {{ name: {{ {op} }} }} }}) {{ nodes {{ id }} }} }}");
      await Assert.That(_error(result)).IsEmpty().Because(op);
      await Assert.That(_filter(source)).IsNotNull().Because(op);
    }
    string[] numeric = ["gt: 1", "gte: 1", "lt: 1", "lte: 1", "ngt: 1", "ngte: 1", "nlt: 1", "nlte: 1"];
    foreach (var op in numeric) {
      var (result, source) = await _runAsync($"{{ items(where: {{ data: {{ count: {{ {op} }} }} }}) {{ nodes {{ id }} }} }}");
      await Assert.That(_error(result)).IsEmpty().Because(op);
      await Assert.That(_filter(source) is QueryComparison or QueryNot).IsTrue().Because(op);
    }
  }

  [Test]
  public async Task AndOrAndTheRowsParts_AreTranslatedAsync() {
    var (result, source) = await _runAsync("""
      { items(where: { or: [{ data: { name: { eq: "a" } } }, { and: [{ id: { eq: "01900000-0000-7000-8000-000000000001" } }, { metadata: { eventType: { eq: "e" } } }, { scope: { tenantId: { eq: "t" } } }] }] }) { nodes { id } } }
      """);

    await Assert.That(_error(result)).IsEmpty();
    var any = (QueryAnyOf)_filter(source)!;
    await Assert.That(any.Operands).Count().IsEqualTo(2);
    await Assert.That(((QueryAllOf)any.Operands[1]).Operands).Count().IsEqualTo(3);
  }

  [Test]
  public async Task ListsDictionariesAndEnumerations_AreTranslatedAsync() {
    var (r1, s1) = await _runAsync("""{ items(where: { data: { tags: { some: { eq: "x" }, any: true } } }) { nodes { id } } }""");
    var (r2, s2) = await _runAsync("""{ items(where: { data: { lines: { all: { sku: { in: ["a"] } } } } }) { nodes { id } } }""");
    var (r3, s3) = await _runAsync("""{ items(where: { data: { counts: { none: { key: { eq: "k" }, value: { gt: 1 } } } } }) { nodes { id } } }""");
    var (r4, s4) = await _runAsync("""{ items(where: { data: { mood: { in: [LOUD] }, tags: { any: false, some: { or: [{ contains: "a" }, { nin: ["b"] }] } } } }) { nodes { id } } }""");

    foreach (var result in new[] { r1, r2, r3, r4 }) {
      await Assert.That(_error(result)).IsEmpty();
    }
    await Assert.That(((QueryAllOf)_filter(s1)!).Operands[1]).IsTypeOf<QueryNonEmpty>();
    await Assert.That(_filter(s2)).IsTypeOf<QueryQuantified>();
    await Assert.That(((QueryQuantified)_filter(s3)!).Quantifier).IsEqualTo(QueryQuantifier.None);
    var mood = (QueryMembership)((QueryAllOf)_filter(s4)!).Operands[0];
    await Assert.That(mood.Values.Single()).IsEqualTo("Loud").Because("an enumeration stored by name binds its name");
    await Assert.That(s4.Queries).Count().IsEqualTo(1);
  }

  [Test]
  public async Task OrderingByMembersColumnsScopeAndMetadata_IsTranslatedAsync() {
    var (result, source) = await _runAsync("""
      { items(order: [{ data: { name: DESC } }, { createdAt: ASC }, { scope: { tenantId: ASC } }, { metadata: { eventType: DESC } }]) { nodes { id } } }
      """);

    await Assert.That(_error(result)).IsEmpty();
    var order = source.Queries[^1].Order;
    await Assert.That(order).Count().IsEqualTo(4);
    await Assert.That(((QueryMemberOrder)order[0]).Descending).IsTrue();
    await Assert.That(((QueryMemberOrder)order[1]).Member.Column).IsNotNull();
  }

  [Test]
  public async Task VectorDistance_GoesAheadOfTheRequestsOrder_AndRefusesWhatItCannotReadAsync() {
    var (result, source) = await _runAsync("""
      { items(orderByDistance: { embedding: { to: [1, 0.5], metric: INNER_PRODUCT, descending: true } }, order: [{ data: { name: ASC } }]) { nodes { id } } }
      """);
    await Assert.That(_error(result)).IsEmpty();
    var distance = (QueryVectorDistanceOrder)source.Queries[^1].Order[0];
    await Assert.That(distance.To).IsEquivalentTo(_expectedVector);
    await Assert.That(distance.Metric).IsEqualTo(VectorDistanceMetric.InnerProduct);
    await Assert.That(distance.Descending).IsTrue();

    var (l2, l2Source) = await _runAsync("{ items(orderByDistance: { embedding: { to: [1], metric: L2 } }) { nodes { id } } }");
    var (cosine, cosineSource) = await _runAsync("{ items(orderByDistance: { embedding: { to: [1], metric: COSINE } }) { nodes { id } } }");
    await Assert.That(((QueryVectorDistanceOrder)l2Source.Queries[^1].Order[0]).Metric).IsEqualTo(VectorDistanceMetric.L2);
    await Assert.That(((QueryVectorDistanceOrder)cosineSource.Queries[^1].Order[0]).Metric).IsEqualTo(VectorDistanceMetric.Cosine);
    await Assert.That(_error(l2) + _error(cosine)).IsEmpty();
  }

  [Test]
  public async Task VectorDistanceLiterals_TheInputDoesNotDeclare_AreRefusedAsync() {
    ObjectValueNode Parse(string literal) => (ObjectValueNode)Utf8GraphQLParser.Syntax.ParseValueLiteral(literal);

    await Assert.That(() => WhizbangVectorDistance.Translate(typeof(EngineItem), Parse("{ unknown: { to: [1] } }"))).Throws<GraphQLException>();
    await Assert.That(() => WhizbangVectorDistance.Translate(typeof(EngineItem), Parse("{ embedding: 1 }"))).Throws<GraphQLException>();
    await Assert.That(() => WhizbangVectorDistance.Translate(typeof(EngineItem), Parse("{ embedding: { to: 1 } }"))).Throws<GraphQLException>();
    await Assert.That(() => WhizbangVectorDistance.Translate(typeof(EngineItem), Parse("{ embedding: { to: [\"a\"] } }"))).Throws<GraphQLException>();
    await Assert.That(() => WhizbangVectorDistance.Translate(typeof(EngineItem), Parse("{ embedding: { to: [1], metric: MANHATTAN } }"))).Throws<GraphQLException>();
    await Assert.That(WhizbangVectorDistance.Translate(typeof(EngineItem), Parse("{ embedding: { to: [1], metric: null } }"))).Count().IsEqualTo(1);
    await Assert.That(WhizbangVectorDistance.Translate(typeof(object), Parse("{ }"))).IsEmpty();
    await Assert.That(() => WhizbangVectorDistance.Translate(null!, Parse("{ }"))).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangVectorDistance.Translate(typeof(EngineItem), null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Paging_ReadsTheSliceAndTheCount_AndProjection_ReadsTheSelectedPartsAsync() {
    var (result, source) = await _runAsync("""
      query { items(first: 2) { totalCount pageInfo { hasNextPage } nodes { id ...Parts ... on PerspectiveRowOfEngineItem { metadata { eventType } } } } }
      fragment Parts on PerspectiveRowOfEngineItem { data { name } scope { tenantId } }
      """);

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(result.GetProperty("data").GetProperty("items").GetProperty("totalCount").GetInt32()).IsEqualTo(3);
    await Assert.That(source.Queries.Any(q => q.Take is not null)).IsTrue();
    var parts = source.Queries.First(q => q.Take is not null && q.Take > 0).Select;
    await Assert.That(parts).IsEqualTo(PerspectiveRowParts.Data | PerspectiveRowParts.Scope | PerspectiveRowParts.Metadata);
  }

  [Test]
  public async Task AnUnpagedField_ReadsEveryRowAsync() {
    var (result, source) = await _runAsync("{ items(where: { data: { count: { eq: 1 } } }) { id } }", paged: false);

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(result.GetProperty("data").GetProperty("items").GetArrayLength()).IsEqualTo(3);
    await Assert.That(source.Queries.Single().Take).IsNull();
  }

  [Test]
  public async Task ADefaultFilter_IsCombinedWithTheRequests_OrStandsAloneAsync() {
    var (alone, aloneSource) = await _runAsync("{ items { nodes { id } } }", defaultFilter: "{ data: { count: { gt: 0 } } }");
    var (combined, combinedSource) = await _runAsync(
      "{ items(where: { data: { name: { eq: \"a\" } } }) { nodes { id } } }", defaultFilter: "{ data: { count: { gt: 0 } } }");

    await Assert.That(_error(alone) + _error(combined)).IsEmpty();
    await Assert.That(_filter(aloneSource)).IsTypeOf<QueryComparison>();
    await Assert.That(((QueryAllOf)_filter(combinedSource)!).Operands).Count().IsEqualTo(2);
  }

  [Test]
  public async Task ADefaultFilterThatIsNotAnObject_IsRefusedWhenDeclaredAsync() {
    await Assert.That(() => WhizbangLensDefaultFilter.Create("[1]")).Throws<ArgumentException>();
    await Assert.That(() => WhizbangLensDefaultFilter.Create(" ")).Throws<ArgumentException>();
  }

  private static IValueNode _literal(string text) => Utf8GraphQLParser.Syntax.ParseValueLiteral(text);

  [Test]
  public async Task LiteralsTheInputTypesDoNotAllow_AreRefused_NotFallenBackOnAsync() {
    // Validation keeps these from a request; the translators refuse them too, so nothing reaches SQL half-read.
    var (provider, _) = _services(paged: true, defaultFilter: null);
    await using var _ = provider;
    var schema = (await provider.GetRequestExecutorAsync()).Schema;
    var filter = (IFilterInputType)schema.Types["PerspectiveRowOfEngineItemFilterInput"];
    var sort = (ISortInputType)schema.Types["PerspectiveRowOfEngineItemSortInput"];

    await Assert.That(PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, NullValueNode.Default)).IsNull();
    string[] refusedFilters = [
      "{ data: 1 }",
      "{ data: { tags: { some: 1 } } }",
      "{ data: { name: { contains: 1 } } }",
    ];
    foreach (var literal in refusedFilters) {
      await Assert.That(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal(literal)))
        .Throws<GraphQLException>().Because(literal);
    }
    await Assert.That(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { shape: { asEngineCircle: 1 } } }")))
      .Throws<GraphQLException>();
    var subtype = PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { shape: { asEngineCircle: { radius: { gt: 1 } } } } }"));
    await Assert.That(((QuerySubtype)subtype!).Subtype.Discriminator).IsEqualTo("EngineCircle");
    var bySubtype = PerspectiveSortTranslator.Translate(typeof(EngineItem), sort, _literal("{ data: { shape: { asEngineCircle: { radius: DESC } } } }"));
    await Assert.That(((QueryMemberOrder)bySubtype.Single()).Subtype!.Discriminator).IsEqualTo("EngineCircle");
    await Assert.That(() => PerspectiveSortTranslator.Translate(typeof(EngineItem), sort, _literal("{ data: { shape: { asEngineCircle: DESC } } }")))
      .Throws<GraphQLException>();
    // A lone value where a list is declared is read as a list of one.
    var single = PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { name: { in: \"a\" } } }"));
    await Assert.That(((QueryMembership)single!).Values).Count().IsEqualTo(1);

    string[] refusedOrders = ["{ data: ASC }", "{ data: { name: 1 } }"];
    foreach (var literal in refusedOrders) {
      await Assert.That(() => PerspectiveSortTranslator.Translate(typeof(EngineItem), sort, _literal(literal)))
        .Throws<GraphQLException>().Because(literal);
    }
    // A lone ordering object where a list is declared is read as a list of one.
    await Assert.That(PerspectiveSortTranslator.Translate(typeof(EngineItem), sort, _literal("{ data: { name: ASC } }"))).Count().IsEqualTo(1);
  }

  [Test]
  public async Task FragmentsAtTheRowsLevel_ChooseTheRowPartsReadAsync() {
    var (result, source) = await _runAsync("""
      { items { id ...Parts ... on PerspectiveRowOfEngineItem { scope { tenantId } } } }
      fragment Parts on PerspectiveRowOfEngineItem { data { name } }
      """, paged: false);

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(source.Queries.Single().Select).IsEqualTo(PerspectiveRowParts.Data | PerspectiveRowParts.Scope);
  }

  [Test]
  public async Task ANamedFragment_AloneChoosesThePartsItNamesAsync() {
    var (result, source) = await _runAsync("""
      { items { ...Row } }
      fragment Row on PerspectiveRowOfEngineItem { id metadata { eventType } }
      """, paged: false);

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(source.Queries.Single().Select).IsEqualTo(PerspectiveRowParts.Metadata);
  }

  [Test]
  public async Task AnInlineFragment_AloneChoosesThePartsItNamesAsync() {
    var (result, source) = await _runAsync("{ items { ... on PerspectiveRowOfEngineItem { data { name } } } }", paged: false);

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(source.Queries.Single().Select).IsEqualTo(PerspectiveRowParts.Data);
  }

  [Test]
  public async Task ANestedFragment_ChoosesThePartsTheInnerFragmentNamesAsync() {
    var (result, source) = await _runAsync("""
      { items { ...Outer } }
      fragment Outer on PerspectiveRowOfEngineItem { id ...Inner }
      fragment Inner on PerspectiveRowOfEngineItem { ... on PerspectiveRowOfEngineItem { scope { tenantId } } }
      """, paged: false);

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(source.Queries.Single().Select).IsEqualTo(PerspectiveRowParts.Scope);
  }

  [Test]
  public async Task AConnectionsEdges_ChooseThePartsTheirNodesNameAsync() {
    var (result, source) = await _runAsync("{ items(first: 1) { edges { cursor node { data { name } metadata { eventType } } } } }");

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(source.Queries.First(q => q.Take is > 0).Select).IsEqualTo(PerspectiveRowParts.Data | PerspectiveRowParts.Metadata);
  }

  [Test]
  public async Task ASelectionNamingNoPart_ReadsOnlyTheRowsOwnColumnsAsync() {
    var (result, source) = await _runAsync("{ items { id version createdAt } }", paged: false);

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(source.Queries.Single().Select).IsEqualTo(PerspectiveRowParts.None);
  }

  [Test]
  public async Task AskingOnlyForTheCount_ReadsTheCountAloneAsync() {
    var (result, source) = await _runAsync("{ items { totalCount } }");

    await Assert.That(_error(result)).IsEmpty();
    await Assert.That(result.GetProperty("data").GetProperty("items").GetProperty("totalCount").GetInt32()).IsEqualTo(3);
    await Assert.That(source.Queries.Any(q => q.Take == 0)).IsTrue();
  }

  [Test]
  public async Task ThePagingProvider_ClaimsOnlyAWhizbangSqlLensQueryAsync() {
    var inspector = new global::HotChocolate.Types.Descriptors.DefaultTypeInspector();
    var provider = WhizbangSqlCursorPagingProvider.Resolve(null!, null!);

    await Assert.That(provider.CanHandle(inspector.GetType(typeof(PerspectiveSqlLensQuery<EngineItem>)))).IsTrue();
    await Assert.That(provider.CanHandle(inspector.GetType(typeof(IQueryable<PerspectiveRow<EngineItem>>)))).IsFalse();
    await Assert.That(() => provider.CanHandle(null!)).Throws<ArgumentNullException>();
  }

  private static async Task<string> _hostAddedErrorAsync(string query) {
    var (provider, _) = _services(paged: true, defaultFilter: null, hostAdditions: true);
    await using var _ = provider;
    var result = await (await provider.GetRequestExecutorAsync()).ExecuteAsync(query);
    return result.ToJson();
  }

  [Test]
  public async Task AFieldOrOperationAHostAddsWithoutAMemberOrATranslation_IsRefused_NotFallenBackOnAsync() {
    var computedFilter = await _hostAddedErrorAsync("{ items(where: { data: { shout: { eq: \"a!\" } } }) { nodes { id } } }");
    var computedOrder = await _hostAddedErrorAsync("{ items(order: [{ data: { shout: ASC } }]) { nodes { id } } }");
    var ownOperation = await _hostAddedErrorAsync("{ items(where: { data: { name: { like: \"a\" } } }) { nodes { id } } }");

    await Assert.That(computedFilter).Contains("it names no member").And.Contains("WHIZBANG_SQL_UNTRANSLATABLE");
    await Assert.That(computedOrder).Contains("it names no member").And.Contains("WHIZBANG_SQL_UNTRANSLATABLE");
    await Assert.That(ownOperation).Contains($"operation {HostLikeHandler.LIKE} has no translation").And.Contains("WHIZBANG_SQL_UNTRANSLATABLE");
  }

  private static async Task<(IFilterInputType Filter, ISortInputType Sort, ServiceProvider Provider)> _rowTypesAsync() {
    var (provider, _) = _services(paged: true, defaultFilter: null);
    var schema = (await provider.GetRequestExecutorAsync()).Schema;
    return ((IFilterInputType)schema.Types["PerspectiveRowOfEngineItemFilterInput"],
      (ISortInputType)schema.Types["PerspectiveRowOfEngineItemSortInput"], provider);
  }

  private static string _refusal(Func<object?> translate) {
    try {
      translate();
    } catch (GraphQLException refused) {
      return refused.Errors[0].Code + ": " + refused.Errors[0].Message;
    }
    return "";
  }

  [Test]
  public async Task WhatTheMemberMapCannotPlace_IsRefused_NotFallenBackOnAsync() {
    var (filter, sort, provider) = await _rowTypesAsync();
    await using var _ = provider;
    await Assert.That(_partialRegistered).IsTrue();

    // A model with no member map: nothing under data can be named.
    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EngineUnmapped), filter, _literal("{ data: { name: { eq: \"a\" } } }"))))
      .Contains("WHIZBANG_SQL_UNTRANSLATABLE").And.Contains("EngineUnmapped has no registered members");
    await Assert.That(_refusal(() => PerspectiveSortTranslator.Translate(typeof(EngineUnmapped), sort, _literal("{ data: { name: ASC } }"))))
      .Contains("WHIZBANG_SQL_UNTRANSLATABLE").And.Contains("EngineUnmapped has no registered members");

    // A member the map does not hold.
    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EnginePartialMap), filter, _literal("{ data: { count: { eq: 1 } } }"))))
      .Contains("it is not in the member map");
    await Assert.That(_refusal(() => PerspectiveSortTranslator.Translate(typeof(EnginePartialMap), sort, _literal("{ data: { count: ASC } }"))))
      .Contains("it is not in the member map");

    // A list the map holds without its element cannot be ranged over.
    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EnginePartialMap), filter, _literal("{ data: { tags: { some: { eq: \"a\" } } } }"))))
      .Contains("the member map holds no element for it");
  }

  [Test]
  public async Task ALoneObjectWhereAndOrOrDeclareAList_IsReadAsAListOfOneAsync() {
    var (filter, _, provider) = await _rowTypesAsync();
    await using var _ = provider;

    var any = PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ or: { data: { name: { eq: \"a\" } } } }"));
    var all = PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ and: { data: { count: { gt: 1 } } } }"));

    await Assert.That(((QueryAnyOf)any!).Operands.Single()).IsTypeOf<QueryComparison>();
    await Assert.That(((QueryAllOf)all!).Operands.Single()).IsTypeOf<QueryComparison>();
  }

  [Test]
  public async Task TheFilterMerge_AndsBothSides_OrKeepsWhicheverIsSetAsync() {
    // Asserted below GraphQL: the request's where translates to no predicate only for a literal that is not an object,
    // and validation and the provider's own null check keep every such literal from the merge, so the side where the
    // field already holds a filter and the request adds none cannot be reached through a request.
    QueryPredicate existing = QueryNever.Instance;
    QueryPredicate requested = new QueryAllOf([]);

    var both = WhizbangSqlFilterProvider.Merge(existing, requested);

    await Assert.That(((QueryAllOf)both!).Operands).IsEquivalentTo([existing, requested]);
    await Assert.That(WhizbangSqlFilterProvider.Merge(existing, null)).IsSameReferenceAs(existing);
    await Assert.That(WhizbangSqlFilterProvider.Merge(null, requested)).IsSameReferenceAs(requested);
    await Assert.That(WhizbangSqlFilterProvider.Merge(null, null)).IsNull();
  }

  private static async Task<(IFilterInputType Filter, ISortInputType Sort, ServiceProvider Provider)> _hostRowTypesAsync() {
    var services = new ServiceCollection();
    services.AddGraphQL().WithoutRequestTimeLimit()
      .AddWhizbangLenses()
      .AddQueryType(d => d.Name(OperationTypeNames.Query).Field("rows")
        .Type<NonNullType<ListType<NonNullType<ObjectType<PerspectiveRow<EngineItem>>>>>>()
        .UseFiltering<HostRowFilterInput>()
        .UseSorting<HostRowSortInput>()
        .Resolve(_ => Array.Empty<PerspectiveRow<EngineItem>>()));
    var provider = services.BuildServiceProvider();
    var schema = (await provider.GetRequestExecutorAsync()).Schema;
    var filter = schema.Types.OfType<IFilterInputType>().Single(t => t.Fields.Any(f => f.Name == "bumped"));
    var sort = schema.Types.OfType<ISortInputType>().Single(t => t.Fields.Any(f => f.Name == "bumped"));
    return (filter, sort, provider);
  }

  [Test]
  public async Task ARowFieldAHostAdds_WithNoColumnOrNoMember_IsRefusedAsync() {
    var (filter, sort, provider) = await _hostRowTypesAsync();
    await using var _ = provider;

    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ deletedAt: { eq: null } }"))))
      .Contains("'deletedAt'").And.Contains("it is not a column of the row");
    await Assert.That(_refusal(() => PerspectiveSortTranslator.Translate(typeof(EngineItem), sort, _literal("{ deletedAt: ASC }"))))
      .Contains("'deletedAt'").And.Contains("it is not a column of the row");
    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ bumped: { eq: 2 } }"))))
      .Contains("'bumped'").And.Contains("it names no member");
    await Assert.That(_refusal(() => PerspectiveSortTranslator.Translate(typeof(EngineItem), sort, _literal("{ bumped: ASC }"))))
      .Contains("'bumped'").And.Contains("it names no member");
  }

  [Test]
  public async Task AnyGivenNeitherTrueNorFalse_IsRefused_NotReadAsEmptyAsync() {
    // HotChocolate's own list handler takes only a Boolean; a null must not be read as "has no elements".
    var (filter, _, provider) = await _rowTypesAsync();
    await using var _ = provider;

    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { tags: { any: null } } }"))))
      .Contains("WHIZBANG_SQL_UNTRANSLATABLE").And.Contains("its value is neither true nor false");
  }

  [Test]
  public async Task AListOfLists_IsRefusedAtTheInnerQuantifierAsync() {
    // The element is itself a list: the inner quantifier has no member of its own to range over.
    var (filter, _, provider) = await _rowTypesAsync();
    await using var _ = provider;

    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { matrix: { some: { some: { eq: \"a\" } } } } }"))))
      .Contains("it is not on a list member");
    await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { matrix: { some: { any: true } } } }"))))
      .Contains("it is not on a list member");
  }

  [Test]
  public async Task ATextMatchOnAnElementsMember_StaysOnThatMemberAsync() {
    var (filter, _, provider) = await _rowTypesAsync();
    await using var _ = provider;

    var quantified = (QueryQuantified)PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { lines: { some: { sku: { contains: \"x\" } } } } }"))!;

    var match = (QueryTextMatch)quantified.Element;
    await Assert.That(match.Member.Members.Single().Name).IsEqualTo("Sku");
    await Assert.That(match.Value).IsEqualTo("x");
  }

  [Test]
  public async Task AValueIsCoercedThroughItsOperationsLeafType_AndATextMatchOnACharTakesTheWholeTextAsync() {
    // Asserted below the translator's entry: a text match never coerces through here (it reads the literal's text), and an
    // operation whose type is not a leaf (a list's some) never reaches a value, so both contracts are pinned directly.
    var (filter, _, provider) = await _rowTypesAsync();
    await using var _ = provider;
    var data = (IFilterInputType)((IFilterField)filter.Fields["data"]).Type.NamedType();
    var name = (IFilterInputType)((IFilterField)data.Fields["name"]).Type.NamedType();
    var tags = (IFilterInputType)((IFilterField)data.Fields["tags"]).Type.NamedType();
    var contains = (IFilterOperationField)name.Fields["contains"];
    var eq = (IFilterOperationField)name.Fields["eq"];
    var some = (IFilterOperationField)tags.Fields["some"];
    var initial = _scalar("Initial", typeof(char));

    await Assert.That(PerspectiveFilterTranslator._value(contains, new StringValueNode("ab"), initial)).IsEqualTo("ab");
    await Assert.That(PerspectiveFilterTranslator._value(eq, new StringValueNode("a"), initial)).IsEqualTo('a');
    await Assert.That(_refusal(() => PerspectiveFilterTranslator._value(some, new StringValueNode("a"), leaf: null)))
      .Contains("its value type is not a scalar or an enumeration");
  }

  [Test]
  public async Task ASubtypeIsChosenOnlyForAFieldWithARuntimeTypeAsync() {
    // A host field declared by name alone has no runtime type; it names no subtype however the member's subtypes read.
    var circle = new PerspectiveQueryMemberSubtype("EngineCircle", typeof(EngineCircle), []);
    var (filter, _, provider) = await _rowTypesAsync();
    await using var _ = provider;
    var data = (IFilterInputType)((IFilterField)filter.Fields["data"]).Type.NamedType();
    var shape = (IFilterInputType)((IFilterField)data.Fields["shape"]).Type.NamedType();
    var asCircle = (IFilterField)shape.Fields["asEngineCircle"];

    await Assert.That(PerspectiveFilterTranslator._subtypeIn([circle], runtime: null)).IsNull();
    await Assert.That(PerspectiveFilterTranslator._subtypeIn([circle], asCircle.RuntimeType)).IsSameReferenceAs(circle);
  }

  [Test]
  public async Task AnOrderingAgainstNull_IsRefused_AsHotChocolateRefusesItAsync() {
    var (filter, _, provider) = await _rowTypesAsync();
    await using var _ = provider;

    foreach (var op in new[] { "gt", "gte", "lt", "lte", "ngt", "ngte", "nlt", "nlte" }) {
      await Assert.That(_refusal(() => PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal($"{{ data: {{ count: {{ {op}: null }} }} }}"))))
        .Contains("WHIZBANG_SQL_UNTRANSLATABLE").And.Contains("an ordering takes a value, not null").Because(op);
    }
    // Equality against null stays a null test.
    await Assert.That(PerspectiveFilterTranslator.Translate(typeof(EngineItem), filter, _literal("{ data: { name: { eq: null } } }"))).IsTypeOf<QueryComparison>();
  }
}
