// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;
using Whizbang.Data.Postgres.Querying;

namespace Whizbang.Data.Dapper.Postgres.Tests.Querying;

/// <summary>
/// The SQL the PostgreSQL dialect of Whizbang's engine writes (#3166): the source's conditions ahead of the request's,
/// every value a parameter, each member read as its index is built, a missing value answered as C# answers.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Querying/PostgresPerspectiveSqlDialect.cs</code-under-test>
public class PostgresPerspectiveSqlDialectTests {
  private const string TABLE = "wh_per_dialect_item";

  [SuppressIndexAdvisory("A dialect fixture; no table is created.")]
  public sealed class DialectItem {
    public string Name { get; init; } = "";
    public string? Note { get; init; }
    public int Count { get; init; }
    public Guid Reference { get; init; }
    public DateTime When { get; init; }
    public string Sku { get; init; } = "";
    public List<string> Tags { get; init; } = [];
    public List<string> Labels { get; init; } = [];
    public float[]? Embedding { get; init; }
  }

  static PostgresPerspectiveSqlDialectTests() {
    PerspectivePhysicalFieldRegistry.Register(typeof(DialectItem), nameof(DialectItem.Sku), "sku", FieldStorageMode.Extracted);
    PerspectivePhysicalFieldRegistry.Register(typeof(DialectItem), nameof(DialectItem.Labels), "labels", FieldStorageMode.Extracted, columnType: "jsonb");
  }

  private static PerspectiveQueryMember _m(string name, Type type, PerspectiveQueryMemberShape shape = PerspectiveQueryMemberShape.Scalar) =>
    new(name, name, type, shape);

  private static QueryMemberPath _data(params PerspectiveQueryMember[] members) => new(PerspectiveRowPart.Data, members);

  private static PerspectiveSqlRequest _request(QueryPredicate? filter = null, IReadOnlyList<QueryOrder>? order = null,
      QueryPredicate? scope = null, int? skip = null, int? take = null, bool lives = false, int? expires = null,
      PerspectiveRecordSet set = PerspectiveRecordSet.Live, PerspectiveRowParts select = PerspectiveRowParts.All) =>
    new(typeof(DialectItem), TABLE, scope, set, lives, expires, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
      new PerspectiveQuery(filter, order ?? [], skip, take, select), [], "whizbang");

  private static PerspectiveSqlStatement _select(QueryPredicate? filter = null, IReadOnlyList<QueryOrder>? order = null) =>
    PostgresPerspectiveSqlDialect.Instance.ReadRows(_request(filter, order));

  private static string _where(PerspectiveSqlStatement statement) {
    var sql = statement.Sql;
    var start = sql.IndexOf(" WHERE ", StringComparison.Ordinal);
    var end = sql.IndexOf(" ORDER BY ", StringComparison.Ordinal);
    if (end < 0) {
      end = sql.Length;
    }
    return start < 0 ? "" : sql[(start + 7)..end];
  }

  [Test]
  public async Task NoConditions_SelectsEveryColumnOrderedByIdAsync() {
    var statement = _select();

    await Assert.That(statement.Sql).IsEqualTo(
      "SELECT r.id, r.created_at, r.updated_at, r.version, r.data::text, r.scope::text, r.metadata::text FROM wh_per_dialect_item r ORDER BY r.id");
    await Assert.That(statement.Parameters).IsEmpty();
  }

  [Test]
  public async Task TheSourcesConditions_ComeFirst_AndTheRequestsFilterIsAndedAfterThemAsync() {
    var scope = new QueryAllOf([new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Scope, [PerspectiveRowMembers.Scope[0]]), QueryComparisonOperator.Equal, "tenant-a")]);
    var filter = new QueryAnyOf([
      new QueryComparison(_data(_m("Name", typeof(string))), QueryComparisonOperator.Equal, "a"),
      new QueryComparison(_data(_m("Name", typeof(string))), QueryComparisonOperator.Equal, "b"),
    ]);

    var statement = PostgresPerspectiveSqlDialect.Instance.ReadRows(_request(filter, scope: scope, lives: true, expires: 60));

    await Assert.That(_where(statement)).IsEqualTo(
      "(r.scope->>'t' = @q_tenantid) AND r.deleted_id = '00000000-0000-0000-0000-000000000000'::uuid"
      + " AND (CASE WHEN r.expires_at IS NOT NULL THEN r.expires_at > @q_now ELSE r.updated_at > @q_cutoff END)"
      + " AND ((r.data->>'Name' = @q_name OR r.data->>'Name' = @q_name_1))");
    await Assert.That(statement.Parameters.Select(p => p.Value)).IsEquivalentTo(
      new object?[] { "tenant-a", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 12, 31, 23, 59, 0, DateTimeKind.Utc), "a", "b" });
  }

  [Test]
  public async Task TheDeletedRecordSet_OfATableWithoutLives_IsEmptyAsync() {
    var statement = PostgresPerspectiveSqlDialect.Instance.ReadRows(_request(set: PerspectiveRecordSet.Deleted));

    await Assert.That(_where(statement)).IsEqualTo("FALSE");
  }

  [Test]
  public async Task AValue_IsAlwaysAParameter_NeverTextAsync() {
    var hostile = "x'; DROP TABLE wh_per_dialect_item; --";
    var statement = _select(new QueryComparison(_data(_m("Name", typeof(string))), QueryComparisonOperator.Equal, hostile));

    await Assert.That(statement.Sql).DoesNotContain("DROP");
    await Assert.That(statement.Parameters.Single().Value).IsEqualTo(hostile);
  }

  [Test]
  public async Task AnOrderingComparison_ReadsTheMemberThroughItsStoreTypeAsync() {
    var statement = _select(new QueryComparison(_data(_m("Count", typeof(int))), QueryComparisonOperator.GreaterThan, 2));

    await Assert.That(_where(statement)).IsEqualTo("(((r.data ->> 'Count')::integer) > @q_count)");
  }

  [Test]
  public async Task ANegatedComparison_IsMadeFalseForAMissingValueBeforeTheNegationAsync() {
    var statement = _select(new QueryNot(new QueryComparison(_data(_m("Count", typeof(int?))), QueryComparisonOperator.GreaterThan, 2)));

    await Assert.That(_where(statement)).IsEqualTo("(NOT (COALESCE(((r.data ->> 'Count')::integer) > @q_count, FALSE)))");
  }

  [Test]
  public async Task AGuid_ComparesAsAUuidAsync() {
    var statement = _select(new QueryComparison(_data(_m("Reference", typeof(Guid))), QueryComparisonOperator.LessThan, Guid.Empty));

    await Assert.That(_where(statement)).IsEqualTo("(((r.data ->> 'Reference')::uuid) < @q_reference)");
    await Assert.That(statement.Parameters.Single().Value).IsEqualTo(Guid.Empty);
  }

  [Test]
  public async Task APromotedMember_IsReadFromItsColumnAsync() {
    var statement = _select(new QueryComparison(_data(_m("Sku", typeof(string))), QueryComparisonOperator.Equal, "s"));

    await Assert.That(_where(statement)).IsEqualTo("(r.\"sku\" = @q_sku)");
  }

  [Test]
  public async Task ANestedMember_IsReadThroughItsParentsKeysAsync() {
    var address = _m("Address", typeof(object), PerspectiveQueryMemberShape.Composite);
    var statement = _select(new QueryComparison(_data(address, _m("City", typeof(string))), QueryComparisonOperator.Equal, "Paris"));

    await Assert.That(_where(statement)).IsEqualTo("((r.data -> 'Address')->>'City' = @q_city)");
  }

  [Test]
  public async Task TextMatches_BindTheirPatternWithItsWildcardsEscapedAsync() {
    var name = _data(_m("Name", typeof(string)));
    var contains = _select(new QueryTextMatch(name, QueryTextMatchKind.Contains, "a%b"));
    var starts = _select(new QueryTextMatch(name, QueryTextMatchKind.StartsWith, "a_b"));
    var ends = _select(new QueryNot(new QueryTextMatch(name, QueryTextMatchKind.EndsWith, "a\\b")));

    await Assert.That(_where(contains)).IsEqualTo("(strpos(r.data->>'Name', @q_text) > 0)");
    await Assert.That(contains.Parameters.Single().Value).IsEqualTo("a%b");
    await Assert.That(_where(starts)).IsEqualTo("(r.data->>'Name' LIKE @q_text ESCAPE '\\')");
    await Assert.That(starts.Parameters.Single().Value).IsEqualTo("a\\_b%");
    await Assert.That(_where(ends)).IsEqualTo("(NOT (COALESCE(r.data->>'Name' LIKE @q_text ESCAPE '\\', FALSE)))");
    await Assert.That(ends.Parameters.Single().Value).IsEqualTo("%a\\\\b");
  }

  [Test]
  public async Task AListQuantifier_RangesOverTheArraysElementsAsync() {
    var tags = new PerspectiveQueryMember("Tags", "Tags", typeof(List<string>), PerspectiveQueryMemberShape.List) {
      Element = _m("", typeof(string)),
    };
    var element = new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Element, []), QueryComparisonOperator.Equal, "blue");

    var some = _select(new QueryQuantified(_data(tags), QueryQuantifier.Some, element));
    var all = _select(new QueryQuantified(_data(tags), QueryQuantifier.All, element));
    var none = _select(new QueryQuantified(_data(tags), QueryQuantifier.None, element));
    var any = _select(new QueryNonEmpty(_data(tags), HasElements: true));

    const string FROM = "jsonb_array_elements(CASE WHEN jsonb_typeof((r.data -> 'Tags')) = 'array' THEN (r.data -> 'Tags') ELSE '[]'::jsonb END) AS e1(value)";
    await Assert.That(_where(some)).IsEqualTo($"(EXISTS (SELECT 1 FROM {FROM} WHERE e1.value #>> '{{}}' = @q_element))");
    await Assert.That(_where(all)).IsEqualTo($"(NOT EXISTS (SELECT 1 FROM {FROM} WHERE NOT COALESCE(COALESCE(e1.value #>> '{{}}' = @q_element, FALSE), FALSE)))");
    await Assert.That(_where(none)).IsEqualTo($"(NOT EXISTS (SELECT 1 FROM {FROM} WHERE e1.value #>> '{{}}' = @q_element))");
    await Assert.That(_where(any)).IsEqualTo("((CASE WHEN jsonb_typeof((r.data -> 'Tags')) = 'array' THEN jsonb_array_length((r.data -> 'Tags')) ELSE 0 END) > 0)");
  }

  [Test]
  public async Task ADictionaryQuantifier_RangesOverItsEntriesKeysAndValuesAsync() {
    var counts = new PerspectiveQueryMember("Counts", "Counts", typeof(Dictionary<string, int>), PerspectiveQueryMemberShape.Dictionary) {
      Element = _m("", typeof(int)),
    };
    var entry = new QueryAllOf([
      new QueryComparison(new QueryMemberPath(PerspectiveRowPart.ElementKey, []), QueryComparisonOperator.Equal, "b"),
      new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Element, []), QueryComparisonOperator.GreaterThan, 3),
    ]);

    var statement = _select(new QueryQuantified(_data(counts), QueryQuantifier.Some, entry));

    // Stored as an array of {"Key": .., "Value": ..} pairs (#1911).
    await Assert.That(_where(statement)).IsEqualTo(
      "(EXISTS (SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof((r.data -> 'Counts')) = 'array' THEN (r.data -> 'Counts') ELSE '[]'::jsonb END) AS e1(value)"
      + " WHERE (e1.value ->> 'Key' = @q_key AND (((e1.value -> 'Value') #>> '{}')::integer) > @q_element)))");
  }

  [Test]
  public async Task AProtectedLookup_ComparesTheStoredHashAsync() {
    var email = _data(_m("Email", typeof(string)));

    var equal = _select(new QueryProtectedLookup(email, ["h1"]));
    var notEqual = _select(new QueryProtectedLookup(email, ["h1"], NotEqual: true));
    var many = _select(new QueryProtectedLookup(email, ["h1", "h2", null]));
    var none = _select(new QueryNot(new QueryProtectedLookup(email, ["h1"])));
    var missing = _select(new QueryProtectedLookup(email, [null]));

    const string STORED = "jsonb_extract_path_text(r.data, 'Email', 'h')";
    await Assert.That(_where(equal)).IsEqualTo($"({STORED} = @q_hash)");
    await Assert.That(_where(notEqual)).IsEqualTo($"(({STORED} <> @q_hash OR {STORED} IS NULL))");
    await Assert.That(_where(many)).IsEqualTo($"(({STORED} IN (@q_hash, @q_hash_1) OR {STORED} IS NULL))");
    await Assert.That(_where(none)).IsEqualTo($"(NOT (COALESCE({STORED} = @q_hash, FALSE)))");
    await Assert.That(_where(missing)).IsEqualTo($"({STORED} IS NULL)");
  }

  [Test]
  public async Task ASubtypeFilter_TestsTheStoredDiscriminatorAsync() {
    var circle = new PerspectiveQueryMemberSubtype("circle", typeof(object), [_m("Radius", typeof(double))]);
    var shape = new PerspectiveQueryMember("Shape", "Shape", typeof(object), PerspectiveQueryMemberShape.Composite) {
      Discriminator = "$type",
      Subtypes = [circle],
    };
    var radius = new QueryComparison(_data(shape, circle.Members[0]), QueryComparisonOperator.GreaterThan, 1.0);

    var statement = _select(new QuerySubtype(_data(shape), circle, radius));

    await Assert.That(_where(statement)).IsEqualTo(
      "(((r.data -> 'Shape') ->> '$type' = @q_subtype AND (((r.data -> 'Shape') ->> 'Radius')::double precision) > @q_radius))");
  }

  [Test]
  public async Task ASubtypeFilterOnAListElement_TestsTheElementsDiscriminatorAsync() {
    var circle = new PerspectiveQueryMemberSubtype("circle", typeof(object), [_m("Radius", typeof(double))]);
    var element = new PerspectiveQueryMember("", "", typeof(object), PerspectiveQueryMemberShape.Composite) {
      Discriminator = "$type",
      Subtypes = [circle],
    };
    var shapes = new PerspectiveQueryMember("Shapes", "Shapes", typeof(object), PerspectiveQueryMemberShape.List) { Element = element };
    var radius = new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Element, [circle.Members[0]]), QueryComparisonOperator.Equal, 1.0);

    var statement = _select(new QueryQuantified(_data(shapes), QueryQuantifier.Some,
      new QuerySubtype(new QueryMemberPath(PerspectiveRowPart.Element, []), circle, radius)));

    await Assert.That(_where(statement)).Contains("e1.value ->> '$type' = @q_subtype AND ");
  }

  [Test]
  public async Task Ordering_IsTheRequestsTermsThenTheRowId_AndPagingIsBoundAsync() {
    var statement = PostgresPerspectiveSqlDialect.Instance.ReadRows(_request(
      order: [new QueryMemberOrder(_data(_m("Count", typeof(int))), Descending: true), new QueryMemberOrder(_data(_m("Name", typeof(string))), Descending: false)],
      skip: 4, take: 2));

    await Assert.That(statement.Sql).EndsWith(
      " ORDER BY ((r.data ->> 'Count')::integer) DESC, r.data->>'Name' ASC, r.id LIMIT @q_take OFFSET @q_skip");
    await Assert.That(statement.Parameters.Select(p => p.Value)).IsEquivalentTo(new object?[] { 2, 4 });
  }

  [Test]
  public async Task AVectorDistanceOrdering_BindsTheVectorAsync() {
    var statement = _select(order: [new QueryVectorDistanceOrder(_data(_m("Embedding", typeof(float[]))), [1f, 0.5f], VectorDistanceMetric.Cosine)]);

    await Assert.That(statement.Sql).Contains("ORDER BY ((r.data->>'Embedding')::vector <=> @q_vector::vector) ASC, r.id");
    await Assert.That(statement.Parameters.Single().Value).IsEqualTo("[1,0.5]");
  }

  [Test]
  public async Task Count_CountsTheFilteredRowsWithoutOrderOrSliceAsync() {
    var statement = PostgresPerspectiveSqlDialect.Instance.CountRows(_request(
      new QueryComparison(_data(_m("Count", typeof(int))), QueryComparisonOperator.Equal, 1), skip: 2, take: 2));

    await Assert.That(statement.Sql).IsEqualTo(
      "SELECT count(*) FROM wh_per_dialect_item r WHERE (((r.data ->> 'Count')::integer) = @q_count)");
  }

  [Test]
  public async Task OnlyTheSelectedRowParts_AreReadAsync() {
    var statement = PostgresPerspectiveSqlDialect.Instance.ReadRows(_request(select: PerspectiveRowParts.Scope));

    await Assert.That(statement.Sql).StartsWith(
      "SELECT r.id, r.created_at, r.updated_at, r.version, NULL::text, r.scope::text, NULL::text FROM");
  }

  [Test]
  public async Task TheDialect_NamesItselfAndQuotesIdentifiersAsync() {
    await Assert.That(PostgresPerspectiveSqlDialect.Instance.Name).IsEqualTo("PostgreSQL");
    await Assert.That(PostgresPerspectiveSqlDialect.Instance.QuoteIdentifier("Sku")).IsEqualTo("\"sku\"");
  }

  private sealed record UnknownPredicate : QueryPredicate;
  private sealed record UnknownOrder() : QueryOrder(false);

  [Test]
  public async Task EveryRecordSet_HasItsLivenessConditionAsync() {
    var all = PostgresPerspectiveSqlDialect.Instance.ReadRows(_request(lives: true, set: PerspectiveRecordSet.All));
    var deleted = PostgresPerspectiveSqlDialect.Instance.ReadRows(_request(lives: true, set: PerspectiveRecordSet.Deleted));

    await Assert.That(_where(all)).Contains("TRUE");
    await Assert.That(_where(deleted)).Contains("deleted_id <> ");
  }

  [Test]
  public async Task NeverOverlapAndEmptyCompositions_AreRenderedAsync() {
    var principals = new QueryMemberPath(PerspectiveRowPart.Scope, [PerspectiveRowMembers.Scope.First(m => m.Shape == PerspectiveQueryMemberShape.List)]);

    await Assert.That(_where(_select(QueryNever.Instance))).IsEqualTo("(FALSE)");
    await Assert.That(_where(_select(new QueryOverlap(principals, ["p1"])))).Contains("?| @q_principals::text[]");
    await Assert.That(_where(_select(new QueryAllOf([])))).IsEqualTo("(TRUE)");
    await Assert.That(_where(_select(new QueryAnyOf([])))).IsEqualTo("(FALSE)");
  }

  [Test]
  public async Task WhatTheDialectCannotRender_IsRefusedAsync() {
    var circle = new PerspectiveQueryMemberSubtype("Circle", typeof(object), [_m("Radius", typeof(double))]);

    await Assert.That(() => _select(new UnknownPredicate())).Throws<NotSupportedException>();
    await Assert.That(() => _select(order: [new UnknownOrder()])).Throws<NotSupportedException>();
    await Assert.That(() => _select(order: [new QueryMemberOrder(_data(_m("Radius", typeof(double))), Descending: false, circle)]))
      .Throws<NotSupportedException>();
  }

  [Test]
  public async Task ASubtypeAlone_AndNegated_TestsOnlyTheDiscriminatorAsync() {
    var circle = new PerspectiveQueryMemberSubtype("Circle", typeof(object), []);
    var shape = new PerspectiveQueryMember("Shape", "Shape", typeof(object), PerspectiveQueryMemberShape.Composite) {
      Discriminator = "$type",
      Subtypes = [circle],
    };

    await Assert.That(_where(_select(new QuerySubtype(_data(shape), circle, null)))).IsEqualTo("((r.data -> 'Shape') ->> '$type' = @q_subtype)");
    await Assert.That(_where(_select(new QueryNot(new QuerySubtype(_data(shape), circle, null)))))
      .IsEqualTo("(NOT (COALESCE((r.data -> 'Shape') ->> '$type' = @q_subtype, FALSE)))");
  }

  [Test]
  public async Task MetadataVersionAndANegatedLookupWithoutAHash_AreRenderedAsync() {
    var metadata = new QueryMemberPath(PerspectiveRowPart.Metadata, [PerspectiveRowMembers.Metadata[0]]);
    var version = new QueryMemberPath(PerspectiveRowPart.Row, [], "version");

    await Assert.That(_where(_select(new QueryComparison(metadata, QueryComparisonOperator.Equal, "e")))).Contains("r.metadata");
    await Assert.That(_where(_select(new QueryComparison(version, QueryComparisonOperator.GreaterThan, 1)))).Contains("r.version");
    await Assert.That(_where(_select(new QueryProtectedLookup(_data(_m("Email", typeof(string))), [null], NotEqual: true))))
      .IsEqualTo("(jsonb_extract_path_text(r.data, 'Email', 'h') IS NOT NULL)");
  }

#pragma warning disable CA1036 // A test double: only the dialect reads it.
  public readonly struct DialectRefId(Guid value) : Whizbang.Core.IWhizbangId {
    public Guid ToGuid() => value;
    public bool IsTimeOrdered => true;
    public bool SubMillisecondPrecision => false;
    public DateTimeOffset Timestamp => default;
    public bool Equals(Whizbang.Core.IWhizbangId? other) => other is not null && other.ToGuid() == value;
    public int CompareTo(Whizbang.Core.IWhizbangId? other) => other is null ? 1 : value.CompareTo(other.ToGuid());
  }
#pragma warning restore CA1036

  [Test]
  public async Task AListOfStrongIds_ComparesEachElementAsTheIdItStoresAsync() {
    var related = new PerspectiveQueryMember("Related", "Related", typeof(List<DialectRefId>), PerspectiveQueryMemberShape.List) {
      Element = _m("", typeof(DialectRefId)),
    };
    var id = Guid.Parse("01900000-0000-7000-8000-0000000000a1");
    var element = new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Element, []), QueryComparisonOperator.Equal, new DialectRefId(id));

    var statement = _select(new QueryQuantified(_data(related), QueryQuantifier.Some, element));

    // An element stored as the id's object form or as the bare id reads the same.
    await Assert.That(_where(statement)).Contains("LIKE '{%' THEN jsonb_extract_path_text(");
    await Assert.That(_where(statement)).Contains("::uuid)");
  }

  [Test]
  public async Task AMemberPromotedToAJsonbColumn_IsReadFromThatColumnAsync() {
    var labels = new PerspectiveQueryMember("Labels", "Labels", typeof(List<string>), PerspectiveQueryMemberShape.List) { Element = _m("", typeof(string)) };

    var statement = _select(new QueryNonEmpty(_data(labels), HasElements: true));

    await Assert.That(_where(statement)).Contains("labels").And.DoesNotContain("'Labels'")
      .Because(_where(statement));
  }

  [Test]
  public async Task AStrongIdComparedWithAGuidMember_BindsAsItsGuidAsync() {
    var id = Guid.Parse("01900000-0000-7000-8000-0000000000a2");

    var statement = _select(new QueryComparison(_data(_m("Reference", typeof(Guid))), QueryComparisonOperator.Equal, new DialectRefId(id)));

    await Assert.That(statement.Parameters.Select(p => p.Value)).Contains(id)
      .Because("the document stores the Guid, so the id binds as its Guid, not as the id object");
  }

  [Test]
  public async Task AQuantifierOrASubtypeWithNothingToRangeOver_IsRefused_NotAFailureAsync() {
    // The translators never build these; the dialect is public and refuses them by name instead of failing on a null.
    var circle = new PerspectiveQueryMemberSubtype("circle", typeof(object), []);
    var anything = new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Element, []), QueryComparisonOperator.Equal, "a");
    var undescribed = new PerspectiveQueryMember("Tags", "Tags", typeof(List<string>), PerspectiveQueryMemberShape.List);

    await Assert.That(() => _select(new QueryQuantified(new QueryMemberPath(PerspectiveRowPart.Data, []), QueryQuantifier.Some, anything)))
      .Throws<NotSupportedException>().WithMessageContaining("A quantifier needs the list member it ranges over");
    await Assert.That(() => _select(new QuerySubtype(new QueryMemberPath(PerspectiveRowPart.Element, []), circle, null)))
      .Throws<NotSupportedException>().WithMessageContaining("A subtype test needs the member or the list element it is declared on");
    await Assert.That(() => _select(new QueryQuantified(_data(undescribed), QueryQuantifier.Some,
        new QuerySubtype(new QueryMemberPath(PerspectiveRowPart.Element, []), circle, null))))
      .Throws<NotSupportedException>().WithMessageContaining("A subtype test needs the member or the list element it is declared on");
  }

  [Test]
  public async Task AnElementTheMemberMapDoesNotDescribe_IsReadAsTextAsync() {
    var undescribed = new PerspectiveQueryMember("Tags", "Tags", typeof(List<string>), PerspectiveQueryMemberShape.List);
    var element = new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Element, []), QueryComparisonOperator.Equal, "blue");

    var statement = _select(new QueryQuantified(_data(undescribed), QueryQuantifier.Some, element));

    await Assert.That(_where(statement)).Contains("WHERE e1.value #>> '{}' = @q_element)");
    await Assert.That(statement.Parameters.Single(p => p.Key == "q_element").Value).IsEqualTo("blue");
  }

  [Test]
  public async Task TheRowsIdAndTimestamps_AreReadFromTheirColumnsAsync() {
    var id = Guid.Parse("01900000-0000-7000-8000-0000000000c1");
    var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    await Assert.That(_where(_select(new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Row, [], "id"), QueryComparisonOperator.Equal, id))))
      .StartsWith("(r.id = @q_id");
    await Assert.That(_where(_select(new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Row, [], "created_at"), QueryComparisonOperator.GreaterThan, at))))
      .Contains("r.created_at > @q_");
  }

  [Test]
  public async Task APromotedColumn_IsSelectedBesideTheDocument_AVectorAsItsArrayAsync() {
    var request = _request() with { SplitColumns = [new("Sku", IsVector: false), new("Embedding", IsVector: true)] };

    var columns = PostgresPerspectiveSqlDialect._columns(request);

    await Assert.That(columns[^2]).IsEqualTo("r.\"sku\"");
    await Assert.That(columns[^1]).Contains("embedding").And.Contains("real[]");
  }

  [Test]
  public async Task OnlyAGuidOrNullableGuid_IsAGuidAsync() {
    // Asserted directly: every read but the row id carries its member's type, and the row id is told apart by its kind
    // before this is asked, so a read without a type never reaches it.
    await Assert.That(PostgresPerspectiveSqlDialect._isGuid(typeof(Guid))).IsTrue();
    await Assert.That(PostgresPerspectiveSqlDialect._isGuid(typeof(Guid?))).IsTrue();
    await Assert.That(PostgresPerspectiveSqlDialect._isGuid(typeof(string))).IsFalse();
    await Assert.That(PostgresPerspectiveSqlDialect._isGuid(null)).IsFalse();
  }
}
