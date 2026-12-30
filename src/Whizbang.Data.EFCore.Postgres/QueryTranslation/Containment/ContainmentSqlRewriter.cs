// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

/// <summary>
/// Turns an equality over a JSON member into a containment test, working on what Entity Framework
/// already translated.
/// </summary>
/// <remarks>
/// <para>
/// The advantage of this position over the LINQ tree is that a value converter has already been
/// applied to both sides of the comparison. An identifier held in a value object arrives as the
/// identifier; a number configured to store as text arrives as that text. Either way the document is
/// built in exactly the stored form, with nothing to convert by hand and no type mapping to invent,
/// which is what the equivalent rewrite on the tree could not manage.
/// </para>
/// <para>
/// It follows that there is no per-type dispatch here at all: whatever Entity Framework produced for
/// the comparison is what the document is built from. The single exception is a short exclusion list
/// for the date and time family, whose stored rendering differs from PostgreSQL's own; see
/// <see cref="JsonbContainmentSql.StoredFormNeedsRendering"/>.
/// </para>
/// <para>
/// <strong>Only a predicate is reshaped.</strong> At this level that is structural rather than
/// inferred: a select's predicate, a join's predicate and a having clause are filters, and a
/// projection is not. Inside a filter an absent key excludes the row whether it reads as null from an
/// extraction or as false from a containment test; in a projection that difference becomes the value
/// the caller sees.
/// </para>
/// <para>
/// <strong>List membership (#3318).</strong> The same pass reshapes the provider's own test of a list member,
/// <c>(data -&gt; 'Tags') @&gt; to_jsonb(value)</c>, into containment of the root document,
/// <c>data @&gt; {"Tags": [value]}</c>, in either mode that rewrites (see <see cref="ListMembership"/>). That test exists only
/// in the translated tree, built with the element's own mapping, so this is the one position that can reshape it.
/// </para>
/// <para>
/// No reflection. Every decision is a type test the compiler resolves.
/// </para>
/// </remarks>
/// <docs>contributors/perspective-query-pipeline</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ContainmentSqlRewriterTests.cs</tests>
[SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
  Justification = "Reshaping a translated query means working with the expressions Entity Framework " +
    "produced, and a SelectExpression's predicate is where a filter exists at this stage. The " +
    "alternative is the LINQ tree, which cannot see a value converter's effect and was tried first.")]
internal sealed class ContainmentSqlRewriter : ExpressionVisitor {
  private readonly Func<string, string, bool> _standsDown;

  /// <summary>Table name per alias, for the select currently being reshaped.</summary>
  /// <remarks>
  /// A column carries the alias its table was given in the query, not the table's name, and the
  /// stand-down question is about the perspective, which is identified by its table. So the map is
  /// rebuilt per select rather than the question being asked about a name that repeats across
  /// perspectives.
  /// </remarks>
  private Dictionary<string, string> _tablesByAlias = new(StringComparer.Ordinal);

  /// <summary>The provider's expression factory, which builds the containment operator (#3317).</summary>
  private readonly NpgsqlSqlExpressionFactory _sql;

  /// <summary>Whether equalities over a JSON member are reshaped: the translated-tree mechanism's work.</summary>
  private readonly bool _equalities;

  /// <summary>Whether list membership is reshaped (#3318), which only this position can do in either mode.</summary>
  private readonly bool _lists;

  /// <summary>Creates a rewriter that consults the caller about members it should leave alone.</summary>
  /// <param name="sql">The provider's expression factory, whose public containment builder makes each test.</param>
  /// <param name="standsDown">
  /// Answers, for a table and a document key, whether that field has an index of its own, in which
  /// case rewriting would send the planner to the document index and leave that one unused.
  /// </param>
  /// <param name="equalities">Whether equalities over a JSON member are reshaped.</param>
  /// <param name="lists">Whether a list member's membership test is reshaped to containment of the root document.</param>
  internal ContainmentSqlRewriter(
      NpgsqlSqlExpressionFactory sql, Func<string, string, bool> standsDown, bool equalities, bool lists) {
    _sql = sql;
    _standsDown = standsDown;
    _equalities = equalities;
    _lists = lists;
  }

  /// <inheritdoc/>
  protected override Expression VisitExtension(Expression node) {
    ArgumentNullException.ThrowIfNull(node);

    // The outermost node refuses to be visited generically, and rightly: its shaper is client-side
    // code rather than SQL. Only the query half is ours.
    if (node is ShapedQueryExpression shaped) {
      return shaped.Update(Visit(shaped.QueryExpression), shaped.ShaperExpression);
    }

    if (node is not SelectExpression select) {
      return base.VisitExtension(node);
    }

    // Children first, so a nested select is reshaped before the outer one is rebuilt around it.
    var visited = (SelectExpression)base.VisitExtension(select);

    // Saved and restored around this select, so a nested one does not leave its own tables in scope
    // for the outer predicate.
    var enclosing = _tablesByAlias;
    _tablesByAlias = _aliasesOf(visited);

    var predicate = visited.Predicate is null ? null : _reshape(visited.Predicate);
    var having = visited.Having is null ? null : _reshape(visited.Having);

    _tablesByAlias = enclosing;

    if (ReferenceEquals(predicate, visited.Predicate) && ReferenceEquals(having, visited.Having)) {
      return visited;
    }

    return visited.Update(
      visited.Tables,
      predicate,
      visited.GroupBy,
      having,
      visited.Projection,
      visited.Orderings,
      visited.Offset,
      visited.Limit);
  }

  /// <summary>
  /// Reshapes the equalities within one boolean expression, descending through the connectives.
  /// </summary>
  /// <remarks>
  /// Descends through <c>AND</c> and <c>OR</c> because each operand is itself a filter, and stops at
  /// a negation because that is where the two forms stop agreeing: in a positive position both an
  /// extraction and a containment test exclude a row whose key is absent, while under <c>NOT</c> the
  /// extraction's null still excludes and the containment test's false includes.
  /// </remarks>
  private SqlExpression _reshape(SqlExpression expression) {
    if (expression is SqlUnaryExpression { OperatorType: ExpressionType.Not }) {
      return expression;
    }

    if (_lists && ListMembership(_sql, expression, _tablesByAlias.ContainsKey) is { } membership) {
      return membership;
    }

    if (expression is not SqlBinaryExpression binary) {
      return expression;
    }

    if (binary.OperatorType is ExpressionType.AndAlso or ExpressionType.OrElse) {
      var left = _reshape(binary.Left);
      var right = _reshape(binary.Right);

      return ReferenceEquals(left, binary.Left) && ReferenceEquals(right, binary.Right)
        ? binary
        : new SqlBinaryExpression(binary.OperatorType, left, right, binary.Type, binary.TypeMapping);
    }

    if (!_equalities || binary.OperatorType != ExpressionType.Equal) {
      return expression;
    }

    return _asContainment(binary, binary.Left, binary.Right)
        ?? _asContainment(binary, binary.Right, binary.Left)
        ?? expression;
  }

  /// <summary>
  /// The containment test for one equality, or null when this one is to be left alone.
  /// </summary>
  private SqlExpression? _asContainment(
      SqlExpression comparison, SqlExpression candidateMember, SqlExpression candidateValue) {
    if (candidateMember is not JsonScalarExpression member) {
      // upstream-workaround: dotnet/efcore#40026. A text member of a perspective row's converted scope (#3297) is the
      // provider's extraction from the column; it reaches the scope's GIN index the same way.
      if (candidateValue is SqlConstantExpression { Value: null } || !_isValue(candidateValue)
          || JsonbContainment.ConvertedScopeContainment(_sql, candidateMember, candidateValue) is not { } scopeContainment) {
        return null;
      }

      return candidateValue is SqlConstantExpression
        ? scopeContainment
        : _guardedAgainstNull(scopeContainment, comparison, candidateValue);
    }

    // A null written into the query is the one equality containment cannot reproduce: an extraction
    // of an absent key is null and excludes the row, while containment of an explicit JSON null does
    // not match a key that is absent at all. A null that arrives as a parameter is the same question
    // asked later, and is handled by the guard this builds rather than by standing down.
    if (candidateValue is SqlConstantExpression { Value: null }) {
      return null;
    }

    // The other side has to be a value rather than a second column, or the document would be built
    // from something that varies per row.
    if (!_isValue(candidateValue)) {
      return null;
    }

    // A date's stored rendering is the serializer's and not PostgreSQL's, so a document built from a
    // timestamp would compare a different string.
    if (JsonbContainmentSql.StoredFormNeedsRendering(candidateValue.Type)
        || JsonbContainmentSql.StoredFormNeedsRendering(member.Type)) {
      return null;
    }

    // Only a depth-one member can carry a declared index, because one is built over
    // data ->> 'Key' and a nested value is not reachable by that expression.
    // The column carries the alias its table was given, so the table name comes from the map this
    // select brought into scope. A member whose column is anything but a plain column cannot be
    // matched to a perspective's table, and is left alone rather than guessed about.
    if (member.Path.Count == 1
        && member.Path[0].PropertyName is { } key
        && member.Json is ColumnExpression column
        && _tablesByAlias.TryGetValue(column.TableAlias, out var table)
        && _standsDown(table, key)) {
      return null;
    }

    var containment = JsonbContainmentSql.TryBuild(_sql, member, candidateValue);
    if (containment is null || candidateValue is SqlConstantExpression) {
      // A constant that survived the null check above is a value, so nothing can turn it null later.
      return containment;
    }

    return _guardedAgainstNull(containment, comparison, candidateValue);
  }

  /// <summary>
  /// The provider's list membership test, <c>(column -&gt; 'Tags') @&gt; to_jsonb(value)</c>, as containment of the root
  /// document, <c>column @&gt; {"Tags": [value]}</c> (#3318); null for any other expression, or a shape the two forms
  /// could answer differently, which keeps the provider's form.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The provider's test reads the list out of the document, and no index on the column can answer a test of an
  /// extracted value. Root containment asks the same question of the column itself, which the GIN index answers. The
  /// element is the provider's own <c>to_jsonb(value)</c>, reused as it stands, so a value converter on the element and
  /// the element's type mapping apply exactly as before: the only change is that the element is asked for inside the list
  /// at its path instead of in the extracted list.
  /// </para>
  /// <para>
  /// The two agree wherever the value at the path is a list, and in a filter they agree where it is not: an absent list
  /// or a JSON null is null or false in the provider's form and false in root containment, and a filter excludes the row
  /// either way. So it is reshaped only in a positive filter position, which is all <see cref="_reshape"/> ever offers, and
  /// stands down for:
  /// </para>
  /// <list type="bullet">
  /// <item>A list read anywhere but a column of a table in this select: a list inside a collection element is read from
  /// the element's row of a set-returning function, and no document of the row says "some element's list holds this".</item>
  /// <item>A path with a position in it, which containment has no key for.</item>
  /// <item>A value read from the row, or a null written into the query: the provider's <c>to_jsonb(NULL)</c> matches no row,
  /// while a document holding a JSON null matches a list that holds one. A null that arrives as a parameter is answered by
  /// the guard both forms sit behind, as for an equality.</item>
  /// <item>An element that is itself a list or a document, whose containment inside an array means a subset, not an
  /// element.</item>
  /// </list>
  /// </remarks>
  /// <param name="sql">The provider's expression factory.</param>
  /// <param name="expression">The filter operand.</param>
  /// <param name="isTableInScope">Whether a table alias is one of this select's own tables.</param>
  /// <returns>The reshaped test, or null.</returns>
  internal static SqlExpression? ListMembership(
      NpgsqlSqlExpressionFactory sql, SqlExpression expression, Func<string, bool> isTableInScope) {
    if (expression is not PgBinaryExpression {
      OperatorType: PgExpressionType.Contains,
      Left: JsonScalarExpression { Json: ColumnExpression { TypeMapping: not null } column } list,
      Right: SqlFunctionExpression { Name: "to_jsonb", Arguments: [var element] } wrapped,
    }
        || !isTableInScope(column.TableAlias)
        || !_isList(list.Type)) {
      return null;
    }

    // A literal arrives cast to its own type, 't7'::text, which is still the literal.
    var value = element is SqlUnaryExpression { OperatorType: ExpressionType.Convert, Operand: SqlConstantExpression constant }
      ? constant
      : element;
    if (!_isValue(value) || value is SqlConstantExpression { Value: null } || !_isScalar(element)) {
      return null;
    }

    var containment = JsonbContainmentSql.TryBuildListMembership(sql, list, wrapped);
    if (containment is null || value is SqlConstantExpression) {
      return containment;
    }

    return _guardedAgainstNull(containment, expression, value);
  }

  /// <summary>Whether a member's type is a list: any sequence but text.</summary>
  private static bool _isList(Type type) => type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type);

  /// <summary>
  /// Whether an element renders as a JSON scalar: not a sequence (text aside), and not stored as a document or an array.
  /// </summary>
  private static bool _isScalar(SqlExpression element) =>
    !_isList(element.Type)
    && element.TypeMapping?.StoreType is not ("jsonb" or "json")
    && element.TypeMapping?.StoreType.EndsWith("[]", StringComparison.Ordinal) != true;

  /// <summary>
  /// Both forms of the filter, each behind a test of whether the value is null, so that the one that
  /// answers correctly for the value the query actually runs with is the one that survives.
  /// </summary>
  /// <remarks>
  /// <para>
  /// An extraction reads an absent key as SQL NULL and so matches a row when the value is null;
  /// containment of an explicit JSON null does not match an absent key at all. A parameter's value is
  /// not known here — the command is built for a particular set of values further down the pipeline —
  /// so the decision is written into the expression and made there.
  /// </para>
  /// <para>
  /// Every connective collapses around the answer once it is known. A value that is not null leaves
  /// the containment test alone, reaching the index exactly as before; a null one leaves the equality
  /// alone. Neither form survives into the other's SQL, so nothing is paid for the guard.
  /// </para>
  /// </remarks>
  /// <param name="containment">The containment test built for this equality.</param>
  /// <param name="comparison">The equality the containment test would replace.</param>
  /// <param name="value">The parameter the member is compared with.</param>
  private static SqlBinaryExpression _guardedAgainstNull(
      SqlExpression containment, SqlExpression comparison, SqlExpression value) =>
    new(
      ExpressionType.OrElse,
      _onlyWhen(ExpressionType.NotEqual, value, containment),
      _onlyWhen(ExpressionType.Equal, value, comparison),
      typeof(bool),
      BoolTypeMapping.Default);

  /// <summary>One form of the filter, behind a null test over the value.</summary>
  /// <param name="test">
  /// <see cref="ExpressionType.Equal"/> for IS NULL, <see cref="ExpressionType.NotEqual"/> for IS NOT
  /// NULL.
  /// </param>
  /// <param name="value">The value operand being tested.</param>
  /// <param name="form">The filter that answers correctly under that test.</param>
  private static SqlBinaryExpression _onlyWhen(ExpressionType test, SqlExpression value, SqlExpression form) =>
    new(
      ExpressionType.AndAlso,
      new SqlUnaryExpression(test, value, typeof(bool), BoolTypeMapping.Default),
      form,
      typeof(bool),
      BoolTypeMapping.Default);

  /// <summary>The table name behind each alias this select brings into scope.</summary>
  private static Dictionary<string, string> _aliasesOf(SelectExpression select) {
    var aliases = new Dictionary<string, string>(StringComparer.Ordinal);

    foreach (var table in select.Tables) {
      // Only a plain table is interesting: a perspective is stored in one, and anything else is a
      // subquery or a join wrapper whose columns resolve through their own select.
      if (table is TableExpression named && named.Alias is { } alias) {
        aliases[alias] = named.Name;
      }
    }

    return aliases;
  }

  /// <summary>
  /// Whether this operand is a value the document can be built from, rather than something read per
  /// row.
  /// </summary>
  private static bool _isValue(SqlExpression expression) =>
    expression is SqlConstantExpression or SqlParameterExpression;
}
