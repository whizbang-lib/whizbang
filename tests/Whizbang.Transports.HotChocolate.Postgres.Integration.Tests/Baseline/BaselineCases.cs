// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// One query against one lens and the answer it must give: the labels of the rows it returns (sorted, unless the query
/// orders them), <c>none</c>, or <c>error: </c> and a fragment of the error.
/// </summary>
/// <param name="Lens">The lens field.</param>
/// <param name="Arguments">The field's arguments (<c>where</c>, <c>order</c>, paging), or empty.</param>
/// <param name="Expected">The answer.</param>
/// <param name="Ordered">Whether the order of the rows is part of the answer.</param>
public sealed record BaselineCase(string Lens, string Arguments, string Expected, bool Ordered = false) {
  /// <inheritdoc/>
  public override string ToString() => $"{Lens}({Arguments})";
}

/// <summary>
/// The answers every baseline lens gives today, for every kind of member: the regression guard for the SQL provider
/// (#3166), which must give the same answer to every case. Expected rows are worked out from the seed
/// (<see cref="BaselineSeed"/>) with C# semantics: a comparison with a missing value is false, and its negation true.
/// </summary>
/// <remarks>
/// A case whose answer today is wrong is listed in <see cref="IntentionalDifferences"/> with today's answer, so the
/// baseline still pins today and the comparison knows the change is meant.
/// </remarks>
public static class BaselineCases {
  private const string R1 = "01900000-0000-7000-8000-0000000000a1";
  private const string R2 = "01900000-0000-7000-8000-0000000000a2";
  private const string R3 = "01900000-0000-7000-8000-0000000000a3";
  private const string G1 = "01900000-0000-7000-8000-0000000000b1";
  private const string G2 = "01900000-0000-7000-8000-0000000000b2";
  private const string G3 = "01900000-0000-7000-8000-0000000000b3";

  private static BaselineCase _s(string where, string expected) => new("scalarItems", $"where: {{ data: {{ {where} }} }}", expected);
  private static BaselineCase _sOrder(string order, string expected) => new("scalarItems", $"order: [{order}]", expected, Ordered: true);
  private static BaselineCase _h(string where, string expected) => new("shapeItems", $"where: {{ data: {{ {where} }} }}", expected);
  private static BaselineCase _x(string lens, string where, string expected) => new(lens, $"where: {{ data: {{ {where} }} }}", expected);
  private static BaselineCase _xOrder(string lens, string order, string expected) => new(lens, $"order: [{order}]", expected, Ordered: true);

  /// <summary>Every case.</summary>
  public static IReadOnlyList<BaselineCase> All { get; } = [
    // ---- strings ----
    _s("name: { eq: \"alpha\" }", "s1"),
    _s("name: { eq: \"ALPHA\" }", "none"),
    _s("name: { neq: \"alpha\" }", "s2,s3,s4"),
    _s("name: { in: [\"beta\", \"gamma\"] }", "s2,s3"),
    _s("name: { nin: [\"beta\", \"gamma\"] }", "s1,s4"),
    _s("name: { contains: \"lph\" }", "s1,s4"),
    _s("name: { ncontains: \"lph\" }", "s2,s3"),
    _s("name: { startsWith: \"Alpha\" }", "s4"),
    _s("name: { nstartsWith: \"Alpha\" }", "s1,s2,s3"),
    _s("name: { endsWith: \"a\" }", "s1,s2,s3"),
    _s("name: { nendsWith: \"a\" }", "s4"),
    _s("note: { eq: null }", "s1"),
    _s("note: { neq: null }", "s2,s3,s4"),
    _s("note: { eq: \"n2\" }", "s2"),
    _s("note: { neq: \"n2\" }", "s1,s3,s4"),
    _s("note: { in: [\"n2\", null] }", "s1,s2"),
    _s("note: { contains: \"n\" }", "s2,s3,s4"),

    // ---- char: a one-character string ----
    _s("grade: { eq: \"A\" }", "s1,s4"),
    _s("grade: { neq: \"A\" }", "s2,s3"),
    _s("grade: { in: [\"B\", \"C\"] }", "s2,s3"),
    _sOrder("{ data: { grade: DESC } }, { data: { count: ASC } }", "s3,s2,s1,s4"),
    // A comparison takes exactly one character.
    _s("grade: { eq: \"AB\" }", "error: one-character string"),

    // ---- a lens whose implementation customizes its query: its logic runs on both engines ----
    _xOrder("countedItems", "{ data: { count: ASC } }", "s2,s3,s4"),
    _x("countedItems", "name: { eq: \"alpha\" }", "none"),
    _x("countedItems", "count: { lt: 4 }", "s2,s3"),

    // ---- integers ----
    _s("count: { eq: 2 }", "s2"),
    _s("count: { neq: 2 }", "s1,s3,s4"),
    _s("count: { gt: 2 }", "s3,s4"),
    _s("count: { gte: 2 }", "s2,s3,s4"),
    _s("count: { lt: 2 }", "s1"),
    _s("count: { lte: 2 }", "s1,s2"),
    _s("count: { ngt: 2 }", "s1,s2"),
    _s("count: { ngte: 2 }", "s1"),
    _s("count: { nlt: 2 }", "s2,s3,s4"),
    _s("count: { nlte: 2 }", "s3,s4"),
    _s("count: { in: [1, 3] }", "s1,s3"),
    _s("count: { nin: [1, 3] }", "s2,s4"),
    _s("maybeCount: { eq: null }", "s1"),
    _s("maybeCount: { neq: null }", "s2,s3,s4"),
    _s("maybeCount: { gt: 25 }", "s3,s4"),
    _s("maybeCount: { lt: 25 }", "s2"),
    _s("maybeCount: { ngt: 25 }", "s1,s2"),
    _s("maybeCount: { nin: [20] }", "s1,s3,s4"),
    _s("big: { gt: 25000000000 }", "s3,s4"),
    _s("small: { gte: 3 }", "s3,s4"),
    _s("tiny: { lt: 2 }", "s1"),
    _s("units: { gt: 2 }", "s3,s4"),

    // ---- decimals and floating point ----
    _s("price: { gt: 2.5 }", "s3,s4"),
    _s("price: { eq: 2.5 }", "s2"),
    _s("price: { in: [1.5, 4.5] }", "s1,s4"),
    _s("ratio: { lte: 1.5 }", "s1,s2"),
    _s("weight: { gt: 1.0 }", "s2,s3,s4"),

    // ---- booleans ----
    _s("active: { eq: true }", "s1,s3"),
    _s("active: { neq: true }", "s2,s4"),
    _s("maybeActive: { eq: null }", "s1"),
    _s("maybeActive: { eq: true }", "s2,s4"),
    _s("maybeActive: { neq: true }", "s1,s3"),

    // ---- Guids ----
    _s($"reference: {{ eq: \"{G1}\" }}", "s1,s4"),
    _s($"reference: {{ neq: \"{G1}\" }}", "s2,s3"),
    _s($"reference: {{ in: [\"{G2}\", \"{G3}\"] }}", "s2,s3"),
    _s("maybeReference: { eq: null }", "s1"),
    _s($"maybeReference: {{ eq: \"{G2}\" }}", "s2"),

    // ---- dates and times ----
    _s("when: { gt: \"2026-01-15T00:00:00Z\" }", "s2,s3,s4"),
    _s("when: { lte: \"2026-02-01T00:00:00Z\" }", "s1,s2"),
    _s("when: { eq: \"2026-03-01T00:00:00Z\" }", "s3"),
    _s("maybeWhen: { eq: null }", "s1"),
    _s("maybeWhen: { lt: \"2026-03-01T00:00:00Z\" }", "s2"),
    _s("at: { gte: \"2026-03-01T00:00:00Z\" }", "s3,s4"),
    _s("day: { lt: \"2026-02-15\" }", "s1,s2"),
    _s("day: { eq: \"2026-04-01\" }", "s4"),
    _s("time: { gt: \"09:30:00\" }", "s3,s4"),
    _s("span: { gt: \"PT2H30M\" }", "s3,s4"),

    // ---- enums ----
    _s("kind: { eq: BETA }", "s2,s4"),
    _s("kind: { neq: BETA }", "s1,s3"),
    _s("kind: { in: [ALPHA, GAMMA] }", "s1,s3"),
    _s("kind: { nin: [ALPHA] }", "s2,s3,s4"),
    _s("maybeKind: { eq: null }", "s1"),
    _s("maybeKind: { eq: ALPHA }", "s4"),

    // ---- strong ids ----
    _s($"refId: {{ eq: \"{R1}\" }}", "s1,s4"),
    _s($"refId: {{ neq: \"{R1}\" }}", "s2,s3"),
    _s($"refId: {{ in: [\"{R2}\", \"{R3}\"] }}", "s2,s3"),
    _s($"refId: {{ nin: [\"{R1}\"] }}", "s2,s3"),
    _s("maybeRefId: { eq: null }", "s1"),
    _s($"maybeRefId: {{ eq: \"{R2}\" }}", "s2"),

    // ---- combinators ----
    _s("and: [{ count: { gt: 1 } }, { active: { eq: true } }]", "s3"),
    _s("or: [{ count: { eq: 1 } }, { name: { eq: \"gamma\" } }]", "s1,s3"),
    _s("or: [{ and: [{ active: { eq: true } }, { count: { gt: 2 } }] }, { name: { eq: \"beta\" } }]", "s2,s3"),
    new("scalarItems", "where: { or: [{ data: { count: { eq: 1 } } }, { data: { count: { eq: 4 } } }] }", "s1,s4"),

    // ---- row parts other than the document ----
    new("scalarItems", "where: { version: { eq: 1 } }", "s1,s2,s3,s4"),
    new("scalarItems", "where: { scope: { tenantId: { eq: \"tenant-b\" } } }", "none"),
    new("scalarItems", "where: { scope: { tenantId: { eq: \"tenant-a\" } } }", "s1,s2,s3,s4"),

    // ---- sorting ----
    _sOrder("{ data: { name: ASC } }", "s1,s4,s2,s3"),
    _sOrder("{ data: { count: DESC } }", "s4,s3,s2,s1"),
    _sOrder("{ data: { price: ASC } }", "s1,s2,s3,s4"),
    _sOrder("{ data: { big: DESC } }", "s4,s3,s2,s1"),
    _sOrder("{ data: { ratio: DESC } }", "s4,s3,s2,s1"),
    _sOrder("{ data: { when: DESC } }", "s4,s3,s2,s1"),
    _sOrder("{ data: { at: ASC } }", "s1,s2,s3,s4"),
    _sOrder("{ data: { day: ASC } }", "s1,s2,s3,s4"),
    _sOrder("{ data: { time: DESC } }", "s4,s3,s2,s1"),
    _sOrder("{ data: { span: ASC } }", "s1,s2,s3,s4"),
    _sOrder("{ data: { maybeCount: ASC } }", "s2,s3,s4,s1"),
    _sOrder("{ data: { note: ASC } }", "s2,s3,s4,s1"),
    _sOrder("{ data: { kind: ASC } }, { data: { count: DESC } }", "s1,s4,s2,s3"),
    _sOrder("{ data: { refId: ASC } }, { data: { count: ASC } }", "s1,s4,s2,s3"),
    _sOrder("{ data: { reference: ASC } }, { data: { count: ASC } }", "s1,s4,s2,s3"),
    _sOrder("{ data: { active: ASC } }, { data: { count: ASC } }", "s2,s4,s1,s3"),
    new("scalarItems", "where: { data: { count: { gt: 1 } } }, order: [{ data: { count: DESC } }]", "s4,s3,s2", Ordered: true),
    new("scalarItems", "first: 2, order: [{ data: { count: ASC } }]", "s1,s2", Ordered: true),

    // ---- nested objects ----
    _h("address: { city: { eq: \"Paris\" } }", "h1,h3"),
    _h("address: { zip: { gt: 50 } }", "h1,h3"),
    _h("address: { city: { eq: \"Paris\" }, zip: { lt: 76 } }", "h1"),
    _h("maybeAddress: { city: { eq: \"Rome\" } }", "h2"),
    _h("maybeAddress: { city: { neq: \"Rome\" } }", "h1,h3"),

    // ---- lists of scalars ----
    _h("tags: { some: { eq: \"blue\" } }", "h1,h2"),
    _h("tags: { none: { eq: \"red\" } }", "h2,h3"),
    _h("tags: { all: { eq: \"blue\" } }", "h2,h3"),
    _h("tags: { any: true }", "h1,h2"),
    _h("tags: { any: false }", "h3"),
    _h("scores: { some: { gt: 4 } }", "h1,h3"),
    _h("scores: { all: { lt: 6 } }", "h1,h2"),

    // ---- lists of objects ----
    _h("lines: { some: { sku: { eq: \"x\" }, quantity: { gt: 4 } } }", "h2"),
    _h("lines: { all: { quantity: { gt: 3 } } }", "h2,h3"),
    _h("lines: { none: { sku: { eq: \"y\" } } }", "h2,h3"),
    _h("lines: { any: false }", "h3"),
    new("shapeItems", "order: [{ data: { address: { city: ASC } } }, { data: { name: ASC } }]", "h2,h1,h3", Ordered: true),
    new("shapeItems", "order: [{ data: { address: { zip: DESC } } }]", "h3,h1,h2", Ordered: true),

    // ---- dictionaries ----
    _x("dictionaryItems", "name: { eq: \"two\" }", "d2"),
    _x("dictionaryItems", "attributes: { some: { key: { eq: \"color\" }, value: { eq: \"red\" } } }", "d1"),
    _x("dictionaryItems", "counts: { some: { key: { eq: \"b\" } } }", "d2"),
    _x("dictionaryItems", "counts: { some: { value: { gt: 3 } } }", "d2"),
    _xOrder("dictionaryItems", "{ data: { name: DESC } }", "d2,d3,d1"),

    // ---- abstract members ----
    _x("polymorphicItems", "name: { eq: \"two\" }", "p2"),
    _x("polymorphicItems", "shape: { label: { eq: \"c\" } }", "p1"),
    _x("polymorphicItems", "shapes: { some: { label: { eq: \"s5\" } } }", "p3"),
    _xOrder("polymorphicItems", "{ data: { name: ASC } }", "p1,p3,p2"),
    // A subtype's own members, through its discriminator (#3166): offered on Whizbang's SQL engine only.
    _x("polymorphicItems", "shape: { asBaselineCircle: { radius: { gt: 1 } } }", "p1"),
    _x("polymorphicItems", "shape: { asBaselineSquare: { side: { gte: 4 } } }", "p2"),
    _x("polymorphicItems", "shape: { asBaselineCircle: { label: { eq: \"s\" } } }", "none"),
    _x("polymorphicItems", "shapes: { some: { asBaselineSquare: { side: { gt: 4 } } } }", "p3"),
    _x("polymorphicItems", "shapes: { some: { asBaselineCircle: { radius: { eq: 1 } } } }", "p1"),
    _x("polymorphicItems", "shapes: { all: { asBaselineSquare: { side: { gt: 0 } } } }", "p2,p3"),
    _xOrder("polymorphicItems", "{ data: { shape: { asBaselineSquare: { side: ASC } } } }, { data: { name: ASC } }", "p2,p1,p3"),

    // ---- vectors ----
    _x("vectorItems", "name: { eq: \"two\" }", "v2"),
    _x("vectorItems", "embedding: { some: { gt: 0.5 } }", "v1,v2"),
    _xOrder("vectorItems", "{ data: { name: ASC } }", "v1,v3,v2"),
    // Nearest first by a vector member's distance (#3166): offered on Whizbang's SQL engine only; a row without a vector
    // comes last, or first descending, and the request's order breaks ties.
    new("vectorItems", "orderByDistance: { embedding: { to: [1, 0, 0] } }", "v1,v2,v3", Ordered: true),
    new("vectorItems", "orderByDistance: { embedding: { to: [0, 1, 0], metric: COSINE } }", "v2,v1,v3", Ordered: true),
    new("vectorItems", "orderByDistance: { embedding: { to: [1, 0, 0], metric: INNER_PRODUCT } }", "v1,v2,v3", Ordered: true),
    new("vectorItems", "orderByDistance: { embedding: { to: [1, 0, 0], descending: true } }", "v3,v2,v1", Ordered: true),
    new("vectorItems", "orderByDistance: { embedding: { to: [0, 1, 0] } }, order: [{ data: { name: ASC } }]", "v2,v1,v3", Ordered: true),

    // ---- physical columns, kept in the document as well ----
    _x("physicalExtractedItems", "sku: { eq: \"sku-2\" }", "e2"),
    _x("physicalExtractedItems", "sku: { startsWith: \"sku\" }", "e1,e2"),
    _x("physicalExtractedItems", "sku: { nin: [\"other\"] }", "e1,e2"),
    _x("physicalExtractedItems", "price: { gt: 15 }", "e2,e3"),
    _x("physicalExtractedItems", "stock: { eq: 0 }", "e2"),
    _x("physicalExtractedItems", "listed: { lt: \"2026-02-15T00:00:00Z\" }", "e1,e2"),
    _x("physicalExtractedItems", "kind: { eq: GAMMA }", "e3"),
    _x("physicalExtractedItems", "kind: { in: [ALPHA, BETA] }", "e1,e2"),
    _x("physicalExtractedItems", "name: { eq: \"three\" }", "e3"),
    _xOrder("physicalExtractedItems", "{ data: { price: DESC } }", "e3,e2,e1"),
    _xOrder("physicalExtractedItems", "{ data: { listed: ASC } }", "e1,e2,e3"),
    _xOrder("physicalExtractedItems", "{ data: { kind: DESC } }", "e3,e2,e1"),

    // ---- physical columns, kept only there ----
    _x("physicalSplitItems", "sku: { eq: \"sku-2\" }", "t2"),
    _x("physicalSplitItems", "sku: { startsWith: \"sku\" }", "t1,t2"),
    _x("physicalSplitItems", "sku: { nin: [\"other\"] }", "t1,t2"),
    _x("physicalSplitItems", "price: { gt: 15 }", "t2,t3"),
    _x("physicalSplitItems", "stock: { eq: 0 }", "t2"),
    _x("physicalSplitItems", "listed: { lt: \"2026-02-15T00:00:00Z\" }", "t1,t2"),
    _x("physicalSplitItems", "kind: { eq: GAMMA }", "t3"),
    _x("physicalSplitItems", "kind: { in: [ALPHA, BETA] }", "t1,t2"),
    _x("physicalSplitItems", "name: { eq: \"three\" }", "t3"),
    _xOrder("physicalSplitItems", "{ data: { price: DESC } }", "t3,t2,t1"),
    _xOrder("physicalSplitItems", "{ data: { listed: ASC } }", "t1,t2,t3"),
    _xOrder("physicalSplitItems", "{ data: { kind: DESC } }", "t3,t2,t1"),

    // ---- protected members ----
    _x("protectedItems", "name: { eq: \"two\" }", "r2"),
    _x("protectedItems", "nickname: { eq: \"ada\" }", "r1"),
    _x("protectedItems", "email: { eq: \"bob@example.com\" }", "r2"),
    _x("protectedItems", "email: { in: [\"ada@example.com\"] }", "r1"),
    _x("protectedItems", "email: { contains: \"ada\" }", "error: "),
    _x("protectedItems", "secret: { eq: \"secret-1\" }", "error: "),
    _xOrder("protectedItems", "{ data: { nickname: DESC } }", "r2,r1"),
    _xOrder("protectedItems", "{ data: { secret: ASC } }", "error: "),

    // ---- the transport tests' lenses ----
    _x("orders", "status: { eq: \"Open\" }", "o1,o3"),
    _x("orders", "totalAmount: { gte: 25 }", "o2,o3"),
    _x("orders", "customerName: { in: [\"Ada\", \"Cy\"] }", "o1,o3"),
    _x("orders", "createdAt: { gt: \"2026-01-15T00:00:00Z\" }", "o2,o3"),
    _xOrder("orders", "{ data: { totalAmount: DESC } }", "o3,o2,o1"),
    _xOrder("orders", "{ data: { createdAt: ASC } }", "o1,o2,o3"),
    _x("products", "category: { eq: \"tools\" }", "q1,q3"),
    _x("products", "stockCount: { gt: 0 }", "q1,q2"),
    _x("products", "price: { lt: 6 }", "q1,q2"),
    _xOrder("products", "{ data: { price: ASC } }", "q2,q1,q3"),
    new("products", "first: 2, order: [{ data: { name: ASC } }]", "q1,q2", Ordered: true),
    new("products", "first: 51", "error: "),
    _x("filteredItems", "status: { eq: \"Shipped\" }", "o2"),
    new("filteredItems", "order: [{ data: { status: ASC } }]", "error: "),

    // ---- the ECommerce sample's models ----
    _x("catalogProducts", "deletedAt: { eq: null }", "c1,c2"),
    _x("catalogProducts", "price: { gt: 5 }", "c1,c2"),
    _x("catalogProducts", "name: { startsWith: \"G\" }", "c2,c3"),
    _x("catalogProducts", "description: { eq: null }", "c1,c3"),
    _xOrder("catalogProducts", "{ data: { createdAt: DESC } }", "c3,c2,c1"),
    new("catalogProducts", "where: { data: { deletedAt: { eq: null } } }, order: [{ data: { price: ASC } }]", "c1,c2", Ordered: true),
    _x("catalogInventory", "available: { gt: 0 }", "i1"),
    _x("catalogInventory", "quantity: { gte: 5 }", "i1,i3"),
    _x("catalogInventory", "lastUpdated: { lt: \"2026-02-15T00:00:00Z\" }", "i1,i2"),
    _xOrder("catalogInventory", "{ data: { quantity: DESC } }", "i1,i3,i2"),
  ];

  /// <summary>The answer the Entity Framework Core engine gives: today's, recorded fixes included.</summary>
  /// <param name="case">The case.</param>
  /// <returns>The answer.</returns>
  public static string EFCoreAnswer(BaselineCase @case) =>
    IntentionalDifferences.TryGetValue(@case, out var difference) ? difference.Today : @case.Expected;

  /// <summary>
  /// The cases whose answer today is wrong: the case, today's answer, and why it is wrong. The baseline asserts today's
  /// answer for these; the SQL provider asserts the expected one, and the changelog lists each.
  /// </summary>
  public static IReadOnlyDictionary<BaselineCase, (string Today, string Why)> IntentionalDifferences { get; } =
    new Dictionary<BaselineCase, (string, string)> {
      [_x("dictionaryItems", "attributes: { some: { key: { eq: \"color\" }, value: { eq: \"red\" } } }", "d1")] = (
        "error: Property 'System.String Key' is not defined for type 'System.String'",
        "HotChocolate offers a dictionary as a list of key/value pairs, then cannot build the expression it offers: every " +
        "key or value filter on a dictionary fails before the database is reached."),
      [_x("dictionaryItems", "counts: { some: { key: { eq: \"b\" } } }", "d2")] = (
        "error: Property 'System.String Key' is not defined for type 'System.String'",
        "As above: the dictionary's key filter is offered and always fails."),
      [_x("dictionaryItems", "counts: { some: { value: { gt: 3 } } }", "d2")] = (
        "error: Property 'Int32 Value' is not defined for type 'System.String'",
        "As above: the dictionary's value filter is offered and always fails."),
      [_x("polymorphicItems", "shapes: { some: { label: { eq: \"s5\" } } }", "p3")] = (
        "error: could not be translated",
        "A list of abstract members is stored as an opaque document Entity Framework Core cannot look into, so a filter on " +
        "its elements is offered and always fails."),
      [_x("polymorphicItems", "shape: { asBaselineCircle: { radius: { gt: 1 } } }", "p1")] = (
        "error: does not exist",
        "A subtype's members are offered on Whizbang's SQL engine; HotChocolate offers only the abstract type's own members."),
      [_x("polymorphicItems", "shape: { asBaselineSquare: { side: { gte: 4 } } }", "p2")] = (
        "error: does not exist",
        "A subtype's members are offered on Whizbang's SQL engine; HotChocolate offers only the abstract type's own members."),
      [_x("polymorphicItems", "shape: { asBaselineCircle: { label: { eq: \"s\" } } }", "none")] = (
        "error: does not exist",
        "A subtype's members are offered on Whizbang's SQL engine; HotChocolate offers only the abstract type's own members."),
      [_x("polymorphicItems", "shapes: { some: { asBaselineSquare: { side: { gt: 4 } } } }", "p3")] = (
        "error: does not exist",
        "A subtype's members are offered on Whizbang's SQL engine; HotChocolate offers only the abstract type's own members."),
      [_x("polymorphicItems", "shapes: { some: { asBaselineCircle: { radius: { eq: 1 } } } }", "p1")] = (
        "error: does not exist",
        "A subtype's members are offered on Whizbang's SQL engine; HotChocolate offers only the abstract type's own members."),
      [_x("polymorphicItems", "shapes: { all: { asBaselineSquare: { side: { gt: 0 } } } }", "p2,p3")] = (
        "error: does not exist",
        "A subtype's members are offered on Whizbang's SQL engine; HotChocolate offers only the abstract type's own members."),
      [_xOrder("polymorphicItems", "{ data: { shape: { asBaselineSquare: { side: ASC } } } }, { data: { name: ASC } }", "p2,p1,p3")] = (
        "error: does not exist",
        "As above, for ordering by a subtype's member."),
      [new("vectorItems", "orderByDistance: { embedding: { to: [1, 0, 0] } }", "v1,v2,v3", Ordered: true)] = (
        "error: does not exist",
        "Ordering by a vector's distance is offered on Whizbang's SQL engine; HotChocolate offers a vector only as a list of numbers to filter."),
      [new("vectorItems", "orderByDistance: { embedding: { to: [0, 1, 0], metric: COSINE } }", "v2,v1,v3", Ordered: true)] = (
        "error: does not exist",
        "Ordering by a vector's distance is offered on Whizbang's SQL engine; HotChocolate offers a vector only as a list of numbers to filter."),
      [new("vectorItems", "orderByDistance: { embedding: { to: [1, 0, 0], metric: INNER_PRODUCT } }", "v1,v2,v3", Ordered: true)] = (
        "error: does not exist",
        "Ordering by a vector's distance is offered on Whizbang's SQL engine; HotChocolate offers a vector only as a list of numbers to filter."),
      [new("vectorItems", "orderByDistance: { embedding: { to: [1, 0, 0], descending: true } }", "v3,v2,v1", Ordered: true)] = (
        "error: does not exist",
        "Ordering by a vector's distance is offered on Whizbang's SQL engine; HotChocolate offers a vector only as a list of numbers to filter."),
      [new("vectorItems", "orderByDistance: { embedding: { to: [0, 1, 0] } }, order: [{ data: { name: ASC } }]", "v2,v1,v3", Ordered: true)] = (
        "error: does not exist",
        "Ordering by a vector's distance is offered on Whizbang's SQL engine; HotChocolate offers a vector only as a list of numbers to filter."),
      [_x("protectedItems", "email: { eq: \"bob@example.com\" }", "r2")] = (
        "error: An exception was thrown while attempting to evaluate a LINQ query parameter expression",
        "An equality on an indexed protected member is meant to compare the stored hash with the value's (#2918); through " +
        "a lens field the hash parameter fails to evaluate, so the lookup the member is indexed for always fails."),
      [_x("protectedItems", "email: { in: [\"ada@example.com\"] }", "r1")] = (
        "error: An exception was thrown while attempting to evaluate a LINQ query parameter expression",
        "As above, for 'in'."),
    };
}
