// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Querying;

/// <summary>
/// The engine that runs request-composed queries over perspective rows: Whizbang's own SQL engine, or Entity Framework
/// Core's LINQ pipeline. One setting for every feature it governs (#3166, #3177).
/// </summary>
/// <remarks>
/// <see cref="WhizbangSql"/> translates a query to SQL through a database dialect and runs it on the database connection
/// directly, so it runs under native AOT. <see cref="EFCore"/> composes LINQ over the lens and lets Entity Framework
/// Core translate and run it, as Whizbang did before the engine existed; it does not run under native AOT.
/// </remarks>
/// <docs>apis/graphql/query-engines</docs>
public enum QueryEngine {
  /// <summary>Whizbang's SQL engine (the default).</summary>
  WhizbangSql = 0,

  /// <summary>Entity Framework Core's LINQ pipeline.</summary>
  EFCore = 1,
}

/// <summary>Which part of a perspective row a member path starts from.</summary>
/// <docs>apis/graphql/query-engines</docs>
public enum PerspectiveRowPart {
  /// <summary>The model's document.</summary>
  Data = 0,

  /// <summary>The row's scope document.</summary>
  Scope = 1,

  /// <summary>The row's metadata document.</summary>
  Metadata = 2,

  /// <summary>A column of the row itself (<see cref="QueryMemberPath.Column"/>): its id, its timestamps, its version.</summary>
  Row = 3,

  /// <summary>The element a list quantifier is ranging over, or the value of a dictionary entry.</summary>
  Element = 4,

  /// <summary>The key of the dictionary entry a quantifier is ranging over.</summary>
  ElementKey = 5,
}

/// <summary>
/// A member of a perspective row as a query names it: the part of the row it starts from, and the members it walks
/// through (outermost first), or the row's own column.
/// </summary>
/// <param name="Part">Where the path starts.</param>
/// <param name="Members">The members walked, outermost first; empty for a row column, an element itself or an entry's key.</param>
/// <param name="Column">For <see cref="PerspectiveRowPart.Row"/>, the column.</param>
/// <docs>apis/graphql/query-engines</docs>
public sealed record QueryMemberPath(PerspectiveRowPart Part, IReadOnlyList<PerspectiveQueryMember> Members, string? Column = null) {
  /// <summary>The member the path ends at, or null for a row column, an element itself or an entry's key.</summary>
  public PerspectiveQueryMember? Leaf => Members.Count == 0 ? null : Members[^1];
}

/// <summary>A condition on perspective rows, independent of any database.</summary>
/// <docs>apis/graphql/query-engines</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S2094:Classes should not be empty",
  Justification = "The root of a closed hierarchy: its cases are the records that derive from it, and a dialect switches on them.")]
public abstract record QueryPredicate;

/// <summary>Every operand holds.</summary>
/// <param name="Operands">The operands.</param>
public sealed record QueryAllOf(IReadOnlyList<QueryPredicate> Operands) : QueryPredicate;

/// <summary>At least one operand holds.</summary>
/// <param name="Operands">The operands.</param>
public sealed record QueryAnyOf(IReadOnlyList<QueryPredicate> Operands) : QueryPredicate;

/// <summary>
/// The operand does not hold, with C#'s answer for a missing value: a comparison with a missing value is false, so its
/// negation is true.
/// </summary>
/// <param name="Operand">The operand.</param>
public sealed record QueryNot(QueryPredicate Operand) : QueryPredicate;

/// <summary>Matches no row.</summary>
public sealed record QueryNever : QueryPredicate {
  /// <summary>The one instance.</summary>
  public static QueryNever Instance { get; } = new();

  private QueryNever() { }
}

/// <summary>How a member is compared with a value.</summary>
public enum QueryComparisonOperator {
  /// <summary>Equal; with a null value, the member is missing.</summary>
  Equal = 0,

  /// <summary>Not equal, C#'s way: a missing member is not equal to a value.</summary>
  NotEqual = 1,

  /// <summary>Less than.</summary>
  LessThan = 2,

  /// <summary>Less than or equal.</summary>
  LessThanOrEqual = 3,

  /// <summary>Greater than.</summary>
  GreaterThan = 4,

  /// <summary>Greater than or equal.</summary>
  GreaterThanOrEqual = 5,
}

/// <summary>A member compared with a value.</summary>
/// <param name="Member">The member.</param>
/// <param name="Operator">The comparison.</param>
/// <param name="Value">The value, as the member's type; null for a missing value.</param>
public sealed record QueryComparison(QueryMemberPath Member, QueryComparisonOperator Operator, object? Value) : QueryPredicate;

/// <summary>A member's value is one of a list of values (a null in the list matches a missing member).</summary>
/// <param name="Member">The member.</param>
/// <param name="Values">The values.</param>
public sealed record QueryMembership(QueryMemberPath Member, IReadOnlyList<object?> Values) : QueryPredicate;

/// <summary>A list member shares at least one value with a list of values.</summary>
/// <param name="Member">The list member.</param>
/// <param name="Values">The values.</param>
public sealed record QueryOverlap(QueryMemberPath Member, IReadOnlyList<string> Values) : QueryPredicate;

/// <summary>How a text member is matched.</summary>
public enum QueryTextMatchKind {
  /// <summary>Contains the text.</summary>
  Contains = 0,

  /// <summary>Starts with the text.</summary>
  StartsWith = 1,

  /// <summary>Ends with the text.</summary>
  EndsWith = 2,
}

/// <summary>A text member matched against text, case-sensitively.</summary>
/// <param name="Member">The member.</param>
/// <param name="Kind">The match.</param>
/// <param name="Value">The text.</param>
public sealed record QueryTextMatch(QueryMemberPath Member, QueryTextMatchKind Kind, string Value) : QueryPredicate;

/// <summary>How the elements of a list are quantified.</summary>
public enum QueryQuantifier {
  /// <summary>At least one element matches.</summary>
  Some = 0,

  /// <summary>Every element matches (an empty list matches).</summary>
  All = 1,

  /// <summary>No element matches.</summary>
  None = 2,
}

/// <summary>
/// The elements of a list member (or the entries of a dictionary member) quantified by a predicate over
/// <see cref="PerspectiveRowPart.Element"/> and <see cref="PerspectiveRowPart.ElementKey"/> paths.
/// </summary>
/// <param name="Member">The list or dictionary member.</param>
/// <param name="Quantifier">The quantifier.</param>
/// <param name="Element">The predicate over one element.</param>
public sealed record QueryQuantified(QueryMemberPath Member, QueryQuantifier Quantifier, QueryPredicate Element) : QueryPredicate;

/// <summary>A list member has elements, or has none (a missing list has none).</summary>
/// <param name="Member">The list member.</param>
/// <param name="HasElements">Whether it has elements.</param>
public sealed record QueryNonEmpty(QueryMemberPath Member, bool HasElements) : QueryPredicate;

/// <summary>
/// An abstract member is stored as one subtype, and the predicate over that subtype's members (paths starting at the
/// abstract member) holds.
/// </summary>
/// <param name="Member">The abstract member.</param>
/// <param name="Subtype">The subtype.</param>
/// <param name="Inner">The predicate over the subtype's members, or null for the subtype alone.</param>
public sealed record QuerySubtype(QueryMemberPath Member, PerspectiveQueryMemberSubtype Subtype, QueryPredicate? Inner) : QueryPredicate;

/// <summary>One term of an ordering.</summary>
/// <docs>apis/graphql/query-engines</docs>
public abstract record QueryOrder(bool Descending);

/// <summary>Order by a member's value (a missing value sorts last ascending, first descending).</summary>
/// <param name="Member">The member.</param>
/// <param name="Descending">Whether the order is descending.</param>
/// <param name="Subtype">For a member of an abstract member's subtype, the subtype; other rows sort as missing.</param>
public sealed record QueryMemberOrder(QueryMemberPath Member, bool Descending, PerspectiveQueryMemberSubtype? Subtype = null)
  : QueryOrder(Descending);

/// <summary>Order by a vector member's distance from a vector, nearest first unless descending.</summary>
/// <param name="Member">The vector member.</param>
/// <param name="To">The vector to measure from.</param>
/// <param name="Metric">The distance.</param>
/// <param name="Descending">Whether the farthest come first.</param>
public sealed record QueryVectorDistanceOrder(QueryMemberPath Member, IReadOnlyList<float> To, VectorDistanceMetric Metric, bool Descending = false)
  : QueryOrder(Descending);

/// <summary>Which parts of a row a query reads.</summary>
[Flags]
public enum PerspectiveRowParts {
  /// <summary>Only the row's own columns (id, timestamps, version).</summary>
  None = 0,

  /// <summary>The model's document (and its promoted columns).</summary>
  Data = 1,

  /// <summary>The scope document.</summary>
  Scope = 2,

  /// <summary>The metadata document.</summary>
  Metadata = 4,

  /// <summary>Everything.</summary>
  All = Data | Scope | Metadata,
}

/// <summary>
/// What a request asks of a perspective's rows, independent of any database: a filter, an ordering, a slice, the parts of
/// each row to read. The scope the caller may see is not part of it: the query source adds it, so no request can leave it
/// out (#3166).
/// </summary>
/// <param name="Filter">The request's filter, or null.</param>
/// <param name="Order">The ordering terms, outermost first.</param>
/// <param name="Skip">Rows to skip, or null.</param>
/// <param name="Take">Rows to take, or null for all.</param>
/// <param name="Select">The row parts to read.</param>
/// <docs>apis/graphql/query-engines</docs>
public sealed record PerspectiveQuery(
  QueryPredicate? Filter,
  IReadOnlyList<QueryOrder> Order,
  int? Skip = null,
  int? Take = null,
  PerspectiveRowParts Select = PerspectiveRowParts.All) {
  /// <summary>Every row, in no particular order, every part.</summary>
  public static PerspectiveQuery All { get; } = new(null, []);
}
