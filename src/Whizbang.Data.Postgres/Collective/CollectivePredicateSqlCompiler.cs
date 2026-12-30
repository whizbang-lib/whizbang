// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Querying;
using static Whizbang.Data.Postgres.Querying.PerspectiveMemberSql;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// A jsonb column path a compiled predicate filters a VALUE against (equality, <c>&lt;&gt;</c>, <c>IN</c>, or an
/// ordering comparison) — e.g. <c>(wh_per_draft_job, "scope-&gt;&gt;'t'")</c>,
/// <c>(wh_per_status, "data-&gt;&gt;'Status'")</c> or, for a member with a store type, the typed read it compares,
/// <c>(wh_per_job, "((data -&gt;&gt; 'Ordinal')::bigint)")</c>, the expression an <c>[Indexed]</c> member's index is
/// built over (#2823). Each is a candidate for a btree expression index
/// <c>CREATE INDEX … ON &lt;Table&gt; ((&lt;ColumnExpression&gt;))</c>; a plain <c>gin(data)</c>/<c>gin(scope)</c>
/// index cannot serve <c>-&gt;&gt;</c> equality, so without these every apply seq-scans. <c>ColumnExpression</c>
/// is UNqualified (no table/alias prefix) so it drops straight into the index DDL. The top-level <c>id</c>
/// correlation column is never recorded — it is already the primary key. Driver-neutral and non-generic so the
/// EF Core index ensurer can consume the paths a <see cref="CollectivePredicateSqlCompiler{TModel}"/> emitted.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveUnitTests.cs:ReferencedJsonPaths_ScopeAndData_RecordsBothColumnsForOuterTableAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveUnitTests.cs:ReferencedJsonPaths_CrossPerspectiveAny_RecordsSiblingTableColumnAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveUnitTests.cs:ReferencedJsonPaths_ContainsInClause_RecordsTheColumnAsync</tests>
public sealed record ReferencedJsonPath(string Table, string ColumnExpression);

/// <summary>
/// Shared (driver-neutral) compiler that translates a collective apply's composed <c>WHERE</c> predicate
/// (<see cref="Expression{TDelegate}"/> of <c>Func&lt;PerspectiveRow&lt;TModel&gt;, bool&gt;</c>) into a
/// Postgres SQL <c>WHERE</c> fragment over the <c>scope</c> and <c>data</c> jsonb columns + a parameter
/// dictionary. The predicate is the output of <see cref="CollectiveWhereComposer"/>: a resolver scope
/// envelope (over <c>row.Scope</c>) AND-ed with the handler's per-model projection (over <c>row.Data</c>,
/// and/or a cross-perspective <c>q.Of&lt;TOther&gt;().Any(...)</c>).
/// </summary>
/// <remarks>
/// <para>
/// Both drivers use this so there is one predicate-translation code path: the Dapper applier (which has no
/// LINQ provider) and the EF Core raw jsonb_set path (which cannot use <c>ExecuteUpdateAsync</c> for scalar/
/// polymorphic jsonb or null-valued setters) both emit <c>UPDATE … WHERE &lt;compiled&gt;</c> — no id
/// materialization, no <c>SELECT id</c> round-trip.
/// </para>
/// <para>
/// <strong>Supported:</strong> equality over a single jsonb-column field — <c>row.Scope.PropName == value</c>
/// (→ <c>scope-&gt;&gt;'PropName' = @param</c>) or <c>row.Data.PropName == value</c> (→
/// <c>data-&gt;&gt;'PropName' = @param</c>); the top-level <c>row.Id</c> (→ <c>id</c>, for correlation);
/// <c>&amp;&amp;</c>-chained conjunctions; <c>&lt;values&gt;.Contains(row.Data.X)</c> (→ <c>IN</c>); ordering
/// comparisons (<c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>) over a numeric or temporal member, a jsonb path
/// read as a number and a physical column compared as itself, with <c>??</c> coalescing; and
/// cross-perspective cohorts <c>q.Of&lt;TOther&gt;().Any(s =&gt; s.Id == r.Id &amp;&amp; …)</c> (→ a correlated
/// <c>EXISTS (SELECT 1 FROM &lt;TOther table&gt; s WHERE …)</c>, the table resolved via
/// <see cref="ICollectiveSiblingTableSource"/> read off the <c>q.Of&lt;TOther&gt;()</c> node).
/// </para>
/// <para>
/// <strong>Store types.</strong> A jsonb member whose type an index can be built for is read through the cast its
/// <c>[Indexed]</c> index is built over, for an equality, a <c>Contains</c>, an ordering and a null test alike, so the
/// index answers each (#2823): <c>((data -&gt;&gt; 'X')::integer)</c> for an int, <c>::uuid</c> for a Guid,
/// <c>::boolean</c> for a bool, <c>::bigint</c> for a temporal, and so on; the value binds as the scalar the document
/// stores. A string, and a type no index is built for, is compared as text. A <c>char</c> is read as
/// <c>((data -&gt;&gt; 'X')::character(1))</c>, the cast Entity Framework compares it through, so one index answers both
/// (#2986), and binds as the one-character string it is stored as, not as the code point C# compares it by (#2954), cast
/// to <c>character(1)</c> in the SQL: bound as text, PostgreSQL would compare the two as text and the index would go
/// unused.
/// </para>
/// <para>
/// <strong>Ordering.</strong> A jsonb member is compared as a number, because <c>-&gt;&gt;</c> is text and text orders
/// <c>'10'</c> before <c>'9'</c>: through its store type, or as <c>(data-&gt;&gt;'X')::numeric</c> for a number with
/// none (an unsigned long). A temporal member is stored as its microsecond count
/// (<see cref="CanonicalTemporalFormat"/>), so the value is bound as the same count and the comparison is exact to the
/// microsecond; a key still holding a rendering makes Postgres refuse the statement rather than answer it wrongly. A
/// nullable member's missing key, or a JSON null, reads as SQL <c>NULL</c> and compares as null (the comparison is
/// false, as a lifted comparison with a null operand is in C#), and under <c>!</c> it is made false before the negation
/// (<c>NOT (COALESCE(a &lt; b, FALSE))</c>) so that <c>!(null &lt; 5)</c> is true in SQL exactly as in the replay. The row
/// id cannot be ordered: Postgres orders a uuid by its bytes and .NET orders a Guid by its fields, so the two paths
/// would disagree.
/// </para>
/// <para>
/// <strong>Missing keys that read as a value.</strong> A member that declares a default reads a missing key as that
/// default, so every comparison answers what the in-memory replay answers (#1044); a <c>??</c> in an ordering says the
/// same for a member that declares none: <c>(r.Data.X ?? 0) &lt; 5</c>. The known value and the compared one are both in
/// hand when the SQL is built, so the comparison is written over the member's own read, the expression its
/// <c>[Indexed]</c> index is built over, and <c>OR &lt;read&gt; IS NULL</c> is added exactly when the known value satisfies
/// it (#2953): <c>r.Data.Status == "Draft"</c> on a member defaulting to <c>"Draft"</c> becomes
/// <c>(data-&gt;&gt;'Status' = @p OR data-&gt;&gt;'Status' IS NULL)</c>, and <c>!= "Draft"</c> stays
/// <c>data-&gt;&gt;'Status' &lt;&gt; @p</c>. A null test on such a member is <c>FALSE</c> (or <c>TRUE</c> for
/// <c>!=</c>), since it is never null. A comparison of two members expands a defaulted side:
/// <c>(a = b OR (a IS NULL AND @default = b))</c>. Under <c>!</c>, where no index answers, the member is read as
/// <c>COALESCE(&lt;read&gt;, @default)</c>. A <c>??</c> over a physical column is decided the same way, over the column
/// itself, the expression its index is built over (#2987): <c>(r.Data.Score ?? 0) &lt; 5</c> on a <c>[PhysicalField]</c>
/// becomes <c>("score" &lt; @p OR "score" IS NULL)</c>.
/// </para>
/// <para>
/// <strong>A null in a <c>Contains</c> list.</strong> <c>IN</c> never matches a NULL, so a listed null is never bound into
/// it: for a member that can read as null it becomes <c>(&lt;read&gt; IN (…) OR &lt;read&gt; IS NULL)</c>, or
/// <c>&lt;read&gt; IS NULL</c> alone, which the member's index answers; a member with a declared default never reads as
/// null, so the null matches nothing there. Under <c>!</c> a membership that can be NULL is made false before it is
/// negated, <c>NOT (COALESCE(&lt;membership&gt;, FALSE))</c>, so <c>!wanted.Contains(x)</c> selects a row whose member is
/// null or unlisted exactly as the replay does (#2998).
/// </para>
/// <para>
/// <strong>Unsupported (throws <see cref="NotSupportedException"/>):</strong> disjunctions, arbitrary
/// top-level/system columns (e.g. <c>row.Version</c>), nested <c>EXISTS</c>, ordering over the row id or over a
/// member that is neither numeric nor temporal, or comparisons not rooted at a known row parameter.
/// </para>
/// </remarks>
/// <typeparam name="TModel">The perspective model whose <see cref="PerspectiveRow{TModel}"/> the filter ranges over.</typeparam>
/// <docs>fundamentals/messaging/collective-events</docs>
[SuppressMessage("AOT", "IL2026:RequiresUnreferencedCode", Justification = "Compiles captured-value sub-expressions; values come from compile-time selector metadata, not runtime type scanning.")]
[SuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "Compiles captured-value sub-expressions; values come from compile-time selector metadata, not runtime type scanning.")]
[SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Matches the established Whizbang.Data.Postgres pattern of generic-over-TModel static compilers.")]
public static class CollectivePredicateSqlCompiler<TModel> where TModel : class {

  /// <summary>Compiled <c>WHERE</c> fragment + the named parameters it binds + the jsonb column paths it
  /// filters on (§7 — btree expression-index candidates).</summary>
  public sealed record CompiledWhereClause(
    string SqlFragment,
    IReadOnlyDictionary<string, object?> Parameters,
    IReadOnlyList<ReferencedJsonPath> ReferencedJsonPaths);

  /// <summary>
  /// Compile a collective-apply WHERE predicate to a SQL fragment over the <c>scope</c>/<c>data</c> jsonb
  /// columns — including correlated <c>EXISTS</c> subqueries for cross-perspective cohorts
  /// (<c>q.Of&lt;TOther&gt;().Any(...)</c>). Parameter names are namespaced by
  /// <paramref name="parameterPrefix"/> to avoid collisions with the SET-clause parameters.
  /// </summary>
  /// <param name="filter">The composed predicate (scope envelope, handler Where, and/or sibling-cohort Any).</param>
  /// <param name="parameterPrefix">Namespaces emitted parameter names.</param>
  /// <param name="outerTableName">
  /// The table being UPDATEd. Required to qualify the outer row inside a correlated <c>EXISTS</c>; pass it
  /// whenever the predicate may reference a sibling perspective.
  /// </param>
  public static CompiledWhereClause Compile(
      Expression<Func<PerspectiveRow<TModel>, bool>> filter,
      string parameterPrefix = "where",
      string? outerTableName = null) {
    ArgumentNullException.ThrowIfNull(filter);
    ArgumentException.ThrowIfNullOrWhiteSpace(parameterPrefix);

    var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
    var refs = new List<ReferencedJsonPath>();
    var sql = new StringBuilder();
    var ctx = new Ctx(filter.Parameters[0], OuterQualifier: "", InnerParam: null, InnerAlias: null,
      OuterTableName: outerTableName, InnerTableName: null);
    _compilePredicate(filter.Body, ctx, parameterPrefix, sql, parameters, refs);
    // Distinct so a column referenced twice (e.g. two comparisons on data->>'Status') yields one index candidate.
    var distinctRefs = refs.Distinct().ToList();
    return new CompiledWhereClause(sql.ToString(), parameters, distinctRefs);
  }

  // How to qualify a member access rooted at the outer row vs. an EXISTS inner row.
  // Negated: the node sits under a NOT, where SQL's three-valued logic and C#'s two-valued logic part ways.
  private sealed record Ctx(
    ParameterExpression OuterParam, string OuterQualifier,
    ParameterExpression? InnerParam, string? InnerAlias,
    string? OuterTableName, string? InnerTableName,
    bool Negated = false);

  private static void _compilePredicate(
      Expression node, Ctx ctx, string prefix, StringBuilder sql, Dictionary<string, object?> parameters,
      List<ReferencedJsonPath> refs) {
    if (node is BinaryExpression { NodeType: ExpressionType.AndAlso } and) {
      sql.Append('(');
      _compilePredicate(and.Left, ctx, prefix, sql, parameters, refs);
      sql.Append(" AND ");
      _compilePredicate(and.Right, ctx, prefix, sql, parameters, refs);
      sql.Append(')');
      return;
    }

    if (node is UnaryExpression { NodeType: ExpressionType.Not } not) {
      // `!q.Of<T>().Any(...)` (not-in-cohort) → NOT EXISTS; `!(pred)` → NOT (pred).
      sql.Append("NOT (");
      _compilePredicate(not.Operand, ctx with { Negated = true }, prefix, sql, parameters, refs);
      sql.Append(')');
      return;
    }

    if (node is BinaryExpression { NodeType: ExpressionType.Equal } eq) {
      _compileComparison(eq, "=", ctx, prefix, sql, parameters, refs);
      return;
    }

    if (node is BinaryExpression { NodeType: ExpressionType.NotEqual } neq) {
      _compileComparison(neq, "<>", ctx, prefix, sql, parameters, refs);
      return;
    }

    if (node is BinaryExpression {
      NodeType: ExpressionType.LessThan or ExpressionType.LessThanOrEqual
        or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
    } ordering) {
      _compileOrdering(ordering, ctx, prefix, sql, parameters, refs);
      return;
    }

    if (node is MethodCallExpression mc) {
      if (mc.Method.Name == "Any" && mc.Arguments.Count == 2) {
        _compileExists(mc, ctx, prefix, sql, parameters, refs);
        return;
      }
      if (mc.Method.Name == "Contains") {
        _compileContains(mc, ctx, prefix, sql, parameters, refs);
        return;
      }
    }

    throw new NotSupportedException(
      $"CollectivePredicateSqlCompiler<{TypeNameFormatter.ForLog(typeof(TModel))}> supports equality over scope/data fields and id, " +
      "ordering (<, <=, >, >=) over numeric and temporal fields, &&-chains, Contains (→ IN), and " +
      "q.Of<TOther>().Any(...) cross-perspective cohorts (→ EXISTS). " +
      $"Got expression node kind '{node.NodeType}'. Provide a raw-SQL form for richer predicates.");
  }

  private static void _compileComparison(
      BinaryExpression cmp, string op, Ctx ctx, string prefix, StringBuilder sql, Dictionary<string, object?> parameters,
      List<ReferencedJsonPath> refs) {
    var left = _tryColumn(cmp.Left, ctx, refs);
    var right = _tryColumn(cmp.Right, ctx, refs);

    if (left is { } correlatedLeft && right is { } correlatedRight) {
      // Column <op> column → a correlation (e.g. s.id = wh_per_job.id). Each side compares as it reads: a strong id, a
      // Guid member and the row id all read as uuids (#2823), so a Guid member, which converts implicitly from an id,
      // meets a strong id or the row id as a uuid, and Postgres never sees `uuid = text` (42883). A side that reads an
      // absent key as its declared default answers for that key too (#2953).
      sql.Append(CompareMembers(correlatedLeft, op, correlatedRight, ctx.Negated, prefix, parameters));
      return;
    }
    if (left is { } leftColumn) {
      _appendColumnCompareValue(leftColumn, op, cmp.Right, ctx, prefix, sql, parameters);
      return;
    }
    if (right is { } rightColumn) {
      _appendColumnCompareValue(rightColumn, op, cmp.Left, ctx, prefix, sql, parameters);
      return;
    }
    throw new NotSupportedException(
      "CollectivePredicateSqlCompiler comparison requires at least one side to be a scope/data field or id " +
      "(row.Scope.X / row.Data.X / row.Id). Neither side matched.");
  }

  private static void _appendColumnCompareValue(
      in MemberRead column, string op, Expression valueExpr, Ctx ctx, string prefix,
      StringBuilder sql, Dictionary<string, object?> parameters) =>
    sql.Append(CompareWithValue(column, op, _evaluateValue(valueExpr), ctx.Negated, prefix, parameters));

  // An ordering comparison: each side is an ordered column (optionally coalesced) or a value; at least one is a
  // column. The operands keep their order, so `5 < r.Data.X` stays `@p < (data->>'X')::numeric`.
  private static void _compileOrdering(
      BinaryExpression cmp, Ctx ctx, string prefix, StringBuilder sql, Dictionary<string, object?> parameters,
      List<ReferencedJsonPath> refs) {
    var op = cmp.NodeType switch {
      ExpressionType.LessThan => "<",
      ExpressionType.LessThanOrEqual => "<=",
      ExpressionType.GreaterThan => ">",
      _ => ">=",
    };
    var left = _tryOrderedOperand(cmp.Left, ctx, prefix, parameters, refs);
    var right = _tryOrderedOperand(cmp.Right, ctx, prefix, parameters, refs);

    string comparison;
    if (left is { } l && right is { } r) {
      EnsureSameScale(l, r);
      var leftElse = BindOrderedAbsentAs(l, prefix, parameters);
      var rightElse = BindOrderedAbsentAs(r, prefix, parameters);
      comparison = Correlate(l.Sql, leftElse, op, r.Sql, rightElse, ctx.Negated);
    } else if (left is { } column) {
      comparison = OrderAgainstValue(column, op, _evaluateValue(cmp.Right), columnOnLeft: true, ctx.Negated, prefix, parameters);
    } else if (right is { } rightColumn) {
      comparison = OrderAgainstValue(rightColumn, op, _evaluateValue(cmp.Left), columnOnLeft: false, ctx.Negated, prefix, parameters);
    } else {
      throw new NotSupportedException(
        "CollectivePredicateSqlCompiler ordering comparison requires at least one side to be a numeric or temporal " +
        "scope/data field (row.Scope.X / row.Data.X, optionally coalesced with ??). Neither side matched.");
    }

    // Under a NOT a null comparison must be false before it is negated: C#'s !(null < 5) is true, SQL's NOT (NULL)
    // is NULL and drops the row. Outside a NOT the plain form keeps the comparison usable by an index.
    sql.Append(ctx.Negated ? COALESCE_OPEN + comparison + ", FALSE)" : comparison);
  }


  // A `??` in an ordering comparison: a column coalesced with a value, or null for a value coalesced with a value.
  private static OrderedRead? _tryCoalescedOperand(
      BinaryExpression coalesce, Ctx ctx, string prefix, Dictionary<string, object?> parameters,
      List<ReferencedJsonPath> refs) {
    if (_tryOrderedOperand(coalesce.Left, ctx, prefix, parameters, refs) is not { } inner) {
      // A value coalesced with a value (e.Y ?? 3) is a value; a value coalesced with a field has no SQL form.
      if (_tryOrderedOperand(coalesce.Right, ctx, prefix, parameters, refs) is null) {
        return null;
      }
      throw new NotSupportedException(
        "A ?? in a collective ordering comparison must coalesce a scope/data field: (row.Data.X ?? 0) < value.");
    }
    return inner.AbsentAs is null ? inner with { AbsentAs = _evaluateValue(coalesce.Right) } : inner;
  }

  // A column for an ordering comparison, or null when the operand is a value. A `??` records its fallback as the value a
  // NULL read stands for: a document member's absent key or JSON null, or a physical column's NULL (#2987), so the
  // comparison is written over the column's own read, the expression its index is built over. A document member that
  // already reads an absent key as its declared default is never null, so the ?? never applies to it.
  private static OrderedRead? _tryOrderedOperand(
      Expression e, Ctx ctx, string prefix, Dictionary<string, object?> parameters, List<ReferencedJsonPath> refs) {
    while (e is UnaryExpression { NodeType: ExpressionType.Convert } convert) {
      e = convert.Operand;
    }

    if (e is BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce) {
      return _tryCoalescedOperand(coalesce, ctx, prefix, parameters, refs);
    }

    if (_tryColumn(e, ctx, refs, numeric: true) is not { } column) {
      return null;
    }
    return Ordered(column, TypeNameFormatter.ForLog(typeof(TModel)));
  }

  // <values>.Contains(row.Data.X) → row.data->>'X' IN (@p0, @p1, …), with OR row.data->>'X' IS NULL when the list holds a
  // null and the member can read as null (#2998).
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Contains arrives in three shapes (the two-argument and three-argument static forms and the instance form) and only the three-argument form with a null comparer is translatable. The shapes are the overload set.")]
  private static void _compileContains(
      MethodCallExpression mc, Ctx ctx, string prefix, StringBuilder sql, Dictionary<string, object?> parameters,
      List<ReferencedJsonPath> refs) {
    Expression sourceExpr;
    Expression itemExpr;
    if (mc.Object is null && mc.Arguments.Count == 2) {           // Enumerable.Contains(source, item)
      sourceExpr = mc.Arguments[0];
      itemExpr = mc.Arguments[1];
    } else if (mc.Object is null && mc.Arguments.Count == 3) {
      // MemoryExtensions.Contains(ReadOnlySpan<T> span, T item, IEqualityComparer<T>? comparer) — the span
      // overload the C# binder resolves `array.Contains(x)` to for some element types (notably value-type
      // enums; reference types like string land on the 2-arg form). The source array reaches arg[0] via an
      // array→span op_Implicit that _evaluateValue already unwraps. Only the default (null) comparer preserves
      // plain equality semantics — a custom comparer would change matching and isn't translatable to SQL.
      if (mc.Arguments[2] is not (ConstantExpression { Value: null } or DefaultExpression)) {
        throw new NotSupportedException(
          "Contains with a custom IEqualityComparer is not supported in a collective scope filter — it can't be translated to SQL IN.");
      }
      sourceExpr = mc.Arguments[0];
      itemExpr = mc.Arguments[1];
    } else if (mc.Object is not null && mc.Arguments.Count == 1) { // list.Contains(item)
      sourceExpr = mc.Object;
      itemExpr = mc.Arguments[0];
    } else {
      var arg0 = mc.Arguments.Count > 0 ? TypeNameFormatter.SimpleName(mc.Arguments[0].Type) : "-";
      var arg1 = mc.Arguments.Count > 1 ? TypeNameFormatter.SimpleName(mc.Arguments[1].Type) : "-";
      // Only a module-level (global) function has no declaring type, and C# cannot declare one, so a
      // method a C# lambda calls always has its type to name.
      throw new NotSupportedException(
        $"Unsupported Contains shape in collective scope filter. Method={TypeNameFormatter.ForLog(mc.Method.DeclaringType!)}.{mc.Method.Name}, " +
        $"Object={(mc.Object is null ? "null" : TypeNameFormatter.ForLog(mc.Object.Type))}, Args={mc.Arguments.Count} [{arg0}, {arg1}].");
    }

    if (_tryColumn(itemExpr, ctx, refs) is not { } item) {
      throw new NotSupportedException(
        "Contains is only supported as <values>.Contains(row.Data.X / row.Scope.X) — the item must be a column field.");
    }

    var values = _evaluateValue(sourceExpr) as System.Collections.IEnumerable
      ?? throw new NotSupportedException("Contains source must evaluate to a captured collection of values.");

    sql.Append(Membership(item, values, ctx.Negated, prefix, parameters));
  }

  // q.Of<TOther>().Any(s => s.Id == r.Id && …) → EXISTS (SELECT 1 FROM <TOther table> s WHERE …).
  private static void _compileExists(
      MethodCallExpression anyCall, Ctx ctx, string prefix, StringBuilder sql, Dictionary<string, object?> parameters,
      List<ReferencedJsonPath> refs) {
    if (ctx.InnerParam is not null) {
      throw new NotSupportedException("Nested cross-perspective cohorts (EXISTS within EXISTS) are not supported.");
    }
    if (ctx.OuterTableName is null) {
      throw new NotSupportedException(
        "A cross-perspective cohort (q.Of<TOther>().Any(...)) needs the outer table name to qualify the correlation. " +
        "Pass outerTableName to Compile (the applier supplies it).");
    }

    if (anyCall.Arguments[0] is not MethodCallExpression { Method.IsGenericMethod: true } ofCall
        || ofCall.Method.Name != "Of") {
      throw new NotSupportedException(
        "The Any source must be query.Of<TOther>() — a sibling-perspective queryable from the ICollectiveQuery context.");
    }
    var otherModel = ofCall.Method.GetGenericArguments()[0];
    var queryInstance = _evaluateValue(ofCall.Object
        ?? throw new NotSupportedException("query.Of<TOther>() must be called on an ICollectiveQuery instance."));
    // Driver-neutral table resolution: the query binding (EF/Dapper) implements ICollectiveSiblingTableSource,
    // read straight off the q.Of<TOther>() node — no driver-specific cast in the shared compiler.
    if (queryInstance is not ICollectiveSiblingTableSource tableSource) {
      throw new NotSupportedException(
        $"The cross-perspective query context must implement {nameof(ICollectiveSiblingTableSource)} so the " +
        "compiler can resolve the sibling table for the EXISTS correlation.");
    }
    var innerTable = tableSource.TableFor(otherModel);

    var predicate = anyCall.Arguments[1];
    while (predicate is UnaryExpression { NodeType: ExpressionType.Quote } quote) {
      predicate = quote.Operand;
    }
    if (predicate is not LambdaExpression lambda) {
      throw new NotSupportedException("The Any predicate must be a lambda.");
    }

    const char alias = 's';
    // EXISTS is two-valued whatever its predicate yields: a row whose predicate is NULL is a row it does not count,
    // exactly as Any counts a false one. So a NOT around the EXISTS does not reach inside it, and the inner predicate
    // keeps the forms its indexes answer (#3000).
    var innerCtx = ctx with {
      Negated = false,
      OuterQualifier = ctx.OuterTableName + ".",
      InnerParam = lambda.Parameters[0],
      InnerAlias = alias.ToString(),
      InnerTableName = innerTable,
    };

    sql.Append("EXISTS (SELECT 1 FROM ").Append(innerTable).Append(' ').Append(alias).Append(" WHERE ");
    _compilePredicate(lambda.Body, innerCtx, prefix, sql, parameters, refs);
    sql.Append(')');
  }

  // row.Scope.X → scope->>'X', row.Data.X → data->>'X' (or the column itself when X is a [PhysicalField]),
  // row.Id → id — qualified per context (outer/inner). When the match is a jsonb path, also records the UNqualified
  // path against its table in <paramref name="refs"/> as an expression-index candidate (§7); a physical column is
  // indexed by its own declaration, so it is not recorded.
  private static MemberRead? _tryColumn(Expression e, Ctx ctx, List<ReferencedJsonPath> refs, bool numeric = false) {
    while (e is UnaryExpression { NodeType: ExpressionType.Convert } convert) {
      e = convert.Operand;
    }

    if (e is MemberExpression { Member: PropertyInfo dprop, Expression: MemberExpression { Member.Name: "Data", Expression: ParameterExpression dp } data }
        && _qualifierFor(dp, ctx) is { } dq
        && CollectivePhysicalColumns.Resolve(data.Type, dprop.Name) is { } field) {
      CollectivePhysicalColumns.EnsureComparable(data.Type, field);
      return PhysicalRead(dq, field, dprop.Name, dprop.PropertyType);
    }

    if (e is MemberExpression { Member: PropertyInfo jprop, Expression: MemberExpression { Member.Name: var container, Expression: ParameterExpression jp } document }
        && _qualifierFor(jp, ctx) is { } jq
        && _jsonbColumnFor(container) is { } col) {
      var column = _jsonColumn(jprop, jp, jq, col, ctx, refs, numeric);
      // A document member that declares a default reads an absent key as it, as deserialization does (#1044). The
      // default is the declaring model's, the outer row's or a sibling's; a scope member declares none.
      return col == "data" && PerspectiveMemberDefaultRegistry.TryResolve(document.Type, jprop.Name, out var declared)
        ? column with { AbsentAs = declared }
        : column;
    }

    if (e is MemberExpression { Member: PropertyInfo { Name: "Id" }, Expression: ParameterExpression ip }
        && _qualifierFor(ip, ctx) is { } iq) {
      return RowIdRead(iq);
    }

    return null;
  }

  // A jsonb key of a row's Scope or Data, qualified for its context, recorded as an index candidate on its table.
  private static MemberRead _jsonColumn(
      PropertyInfo jprop, ParameterExpression jp, string jq, string col, Ctx ctx, List<ReferencedJsonPath> refs, bool numeric) {
    // The jsonb KEY is the serialized name, which honors [JsonPropertyName] — e.g. PerspectiveScope.TenantId
    // is [JsonPropertyName("t")], so it persists as scope->>'t', NOT scope->>'TenantId'. Emit the short key
    // (matches EF's own translation for the native path). The PARAMETER name stays the property name.
    var jsonKey = jprop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? jprop.Name;
    var read = DocumentRead(jq, col, jsonKey, jprop.Name, jprop.PropertyType, numeric, out var indexExpression);
    // Attribute the path to its table (outer vs. EXISTS-inner) so the index lands on the right relation.
    // Null table (Compile called without an outer table name) → skip: can't build the DDL, so no candidate.
    if (_tableOf(jp, ctx) is { } table) {
      refs.Add(new ReferencedJsonPath(table, indexExpression));
    }
    return read;
  }

  // The table a row param reads, or null when its context has no table name.
  private static string? _tableOf(ParameterExpression p, Ctx ctx) {
    if (ReferenceEquals(p, ctx.OuterParam)) {
      return ctx.OuterTableName;
    }
    // The only caller resolved this parameter's qualifier first, so it is the outer or the inner row.
    return ctx.InnerTableName;
  }

  // The SQL qualifier ("" / "{outerTable}." / "{alias}.") for a row param, or null if it isn't a known one.
  private static string? _qualifierFor(ParameterExpression p, Ctx ctx) {
    if (ReferenceEquals(p, ctx.OuterParam)) {
      return ctx.OuterQualifier;
    }
    if (ctx.InnerParam is not null && ReferenceEquals(p, ctx.InnerParam)) {
      return ctx.InnerAlias + ".";
    }
    return null;
  }

  private static string? _jsonbColumnFor(string container) => container switch {
    "Scope" => "scope",
    "Data" => "data",
    _ => null,
  };

  // Resolve a captured value (literal, captured local/field, or a member chain ending at one) by reading
  // members directly rather than IL-compiling + invoking a lambda — compiling a fresh lambda over a value
  // captured in an async test method is fragile (InvalidProgramException / reflection-invoke NotSupported).
  private static object? _evaluateValue(Expression valueExpr) {
    // Strip framework conversions: Convert nodes (boxing/reference) and user-conversion operators —
    // notably the array → ReadOnlySpan op_Implicit the C# binder inserts when `.Contains` resolves to the
    // span-based MemoryExtensions overload. The underlying captured value is the operand.
    while (true) {
      if (valueExpr is UnaryExpression { NodeType: ExpressionType.Convert } convert) {
        valueExpr = convert.Operand;
        continue;
      }
      if (valueExpr is MethodCallExpression { Method.Name: "op_Implicit" or "op_Explicit", Arguments: [var operand] }) {
        valueExpr = operand;
        continue;
      }
      break;
    }
    if (valueExpr is ConstantExpression c) {
      return c.Value;
    }
    if (valueExpr is MemberExpression m) {
      return _readMember(m);
    }
    if (valueExpr is BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce) {
      return _evaluateValue(coalesce.Left) ?? _evaluateValue(coalesce.Right);
    }

    throw new NotSupportedException(
      $"CollectivePredicateSqlCompiler cannot resolve a value of node kind {valueExpr.NodeType} " +
      "(supported: constant literal, captured local/field).");
  }

  private static object? _readMember(MemberExpression m) {
    var instance = m.Expression is null ? null : _evaluateValue(m.Expression);
    if (m.Member is FieldInfo f) {
      return f.GetValue(instance);
    }
    // Not a field, so it is a property: the expression factory validates that a member access is
    // built over a FieldInfo or a PropertyInfo and rejects anything else, so the cast cannot fail.
    // Writing it as a cast rather than a third switch arm keeps the compiler from demanding a
    // fallback arm no caller can reach.
    return ((PropertyInfo)m.Member).GetValue(instance);
  }
}
