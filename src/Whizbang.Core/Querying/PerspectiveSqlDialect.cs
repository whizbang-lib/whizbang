// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;

namespace Whizbang.Core.Querying;

/// <summary>
/// One statement a dialect wrote: its text and the values it binds, by name. Every value is a parameter; nothing from a
/// request is ever written into the text.
/// </summary>
/// <param name="Sql">The statement.</param>
/// <param name="Parameters">The bound values, by parameter name (without the dialect's marker).</param>
/// <docs>apis/graphql/query-engines</docs>
public sealed record PerspectiveSqlStatement(string Sql, IReadOnlyList<KeyValuePair<string, object?>> Parameters);

/// <summary>Which of a perspective's records a read covers.</summary>
/// <docs>apis/graphql/query-engines</docs>
public enum PerspectiveRecordSet {
  /// <summary>The live record of each stream, what a lens reads by default.</summary>
  Live = 0,

  /// <summary>Every record: live, and the deleted records a table keeps beside them.</summary>
  All = 1,

  /// <summary>Only deleted records.</summary>
  Deleted = 2,
}

/// <summary>
/// What a query source asks a dialect to read: the table, the model, the scope it enforces, the record set, the expiry
/// rule, and the request's query. The scope and the record set come from the source, never from the request.
/// </summary>
/// <param name="Model">The perspective model.</param>
/// <param name="Table">The perspective's read table.</param>
/// <param name="Scope">The scope predicate the source enforces, or null.</param>
/// <param name="RecordSet">The records the lens reads: live, deleted or all.</param>
/// <param name="TableHasLives">Whether the table keeps a deleted record's lives beside its live one.</param>
/// <param name="ExpiresAfterSeconds">For a model with row expiry, its window in seconds; otherwise null.</param>
/// <param name="Now">The current time, for the expiry rule.</param>
/// <param name="Query">The request's query.</param>
/// <param name="SplitColumns">The promoted columns a model kept only in its columns reads its members back from.</param>
/// <param name="Database">The database the read runs in.</param>
/// <docs>apis/graphql/query-engines</docs>
public sealed record PerspectiveSqlRequest(
  Type Model,
  string Table,
  QueryPredicate? Scope,
  PerspectiveRecordSet RecordSet,
  bool TableHasLives,
  int? ExpiresAfterSeconds,
  DateTime Now,
  PerspectiveQuery Query,
  IReadOnlyList<Whizbang.Core.Perspectives.SplitPhysicalColumn> SplitColumns,
  string Database);

/// <summary>
/// The seam between Whizbang's SQL engine and a database (#3166): everything about the SQL a database speaks. Identifier
/// quoting, reading a member out of a JSON document (or its promoted column), array and containment operators, parameter
/// markers, paging and vector distance all live behind it; the engine above it builds only the database-neutral
/// <see cref="PerspectiveQuery"/>.
/// </summary>
/// <remarks>
/// <para>
/// A dialect renders whole statements rather than fragments, because what makes a translation correct is how its pieces
/// agree: a read must be written exactly as the index over it is built, a value must be bound in the form the document
/// stores, and a missing value must answer as C# answers. Those rules differ per database, so they stay together in one
/// place per database.
/// </para>
/// <para>
/// PostgreSQL is the implementation today; SQL Server, MySQL and SQLite would each add one. A test fails when
/// PostgreSQL syntax appears outside its dialect.
/// </para>
/// </remarks>
/// <docs>apis/graphql/query-engines</docs>
public interface IPerspectiveSqlDialect {
  /// <summary>The database the dialect speaks, for diagnostics.</summary>
  string Name { get; }

  /// <summary>An identifier quoted for this database.</summary>
  /// <param name="identifier">The identifier.</param>
  /// <returns>The quoted identifier.</returns>
  string QuoteIdentifier(string identifier);

  /// <summary>The statement that reads the rows a request asks for, its slice and its order.</summary>
  /// <param name="request">The request.</param>
  /// <returns>The statement.</returns>
  PerspectiveSqlStatement ReadRows(PerspectiveSqlRequest request);

  /// <summary>The statement that counts the rows a request's filter matches, ignoring its slice and order.</summary>
  /// <param name="request">The request.</param>
  /// <returns>The statement.</returns>
  PerspectiveSqlStatement CountRows(PerspectiveSqlRequest request);
}

/// <summary>Rows a query source read, and when asked, how many rows match the filter in all.</summary>
/// <typeparam name="TModel">The perspective model.</typeparam>
/// <param name="Rows">The rows, in the query's order.</param>
/// <param name="TotalCount">The number of matching rows, or null when it was not asked for.</param>
/// <docs>apis/graphql/query-engines</docs>
public sealed record PerspectiveQueryResult<TModel>(IReadOnlyList<PerspectiveRow<TModel>> Rows, int? TotalCount) where TModel : class;

/// <summary>
/// Reads a perspective's rows for a database-neutral query through Whizbang's SQL engine, enforcing the caller's scope
/// itself (#3166). Registered per model by the storage driver; a GraphQL lens field reads through it on the
/// <see cref="QueryEngine.WhizbangSql"/> engine.
/// </summary>
/// <typeparam name="TModel">The perspective model.</typeparam>
/// <docs>apis/graphql/query-engines</docs>
public interface IPerspectiveQuerySource<TModel> where TModel : class {
  /// <summary>
  /// Reads the rows <paramref name="query"/> asks for, as a caller in the ambient scope sees them under
  /// <paramref name="scope"/>.
  /// </summary>
  /// <param name="query">The request's query.</param>
  /// <param name="scope">The query scope; null for the service's default.</param>
  /// <param name="includeTotalCount">Whether to count every matching row as well.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The rows, and the count when asked.</returns>
  /// <exception cref="InvalidOperationException">The scope needs an ambient scope context and there is none.</exception>
  Task<PerspectiveQueryResult<TModel>> ReadAsync(
    PerspectiveQuery query, QueryScope? scope = null, bool includeTotalCount = false, CancellationToken cancellationToken = default);
}
