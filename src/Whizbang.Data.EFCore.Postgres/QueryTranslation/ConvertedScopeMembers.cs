// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Storage.Internal.Mapping;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Query markers for the collections of a perspective row's scope when the scope is one converted jsonb value
/// (dotnet/efcore#40026, #3297), planted by <see cref="ConvertedScopeQueryRewriter"/> and translated by
/// <see cref="JsonbContainmentTranslator"/>.
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/efcore#40026 (https://github.com/dotnet/efcore/issues/40026). A converted value cannot
/// be navigated: the provider still reads a scalar member of it (<c>scope -&gt;&gt; 't'</c>, the same SQL the complex
/// mapping produced), but a query over one of its collections no longer translates. These markers give back the
/// collection queries the library and its consumers write: membership of the allowed principals, and an extension
/// matched by key, by value or by both. Remove this class with the converted scope.
/// </para>
/// <para>
/// An allowed principal and an extension compile to containment of the whole scope (<c>@&gt;</c>), which the scope's GIN
/// index answers (<c>ConvertedScopeIndexUseTests</c>); any of several principals to <c>?|</c> on the extracted array,
/// as <c>AllowedPrincipalsContainsAny</c> always did, which no index covers. The complex mapping compiled the
/// collection predicates to a per-row <c>EXISTS</c> over the array; the rows selected are the same, which
/// <c>ConvertedScopeQueryParityTests</c> checks against a database on both mappings.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs</tests>
internal static class ConvertedScopeMembers {
  /// <summary>The stored key of <see cref="PerspectiveScope.AllowedPrincipals"/>.</summary>
  internal const string ALLOWED_PRINCIPALS = "ap";

  /// <summary>The stored key of <see cref="PerspectiveScope.Extensions"/>.</summary>
  internal const string EXTENSIONS = "ex";

  /// <summary>The stored key of <see cref="ScopeExtension.Key"/>.</summary>
  internal const string EXTENSION_KEY = "k";

  /// <summary>The stored key of <see cref="ScopeExtension.Value"/>.</summary>
  internal const string EXTENSION_VALUE = "v";

  private const string MARKER_ONLY = "ConvertedScopeMembers is a query marker and is only valid inside a LINQ query.";

  /// <summary>Whether any of <paramref name="principals"/> is among the scope's allowed principals.</summary>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static bool AnyAllowedPrincipal(PerspectiveScope? scope, IEnumerable<string> principals) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>Whether <paramref name="principal"/> is among the scope's allowed principals.</summary>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static bool HasAllowedPrincipal(PerspectiveScope? scope, string? principal) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>Whether the scope holds an extension with this key.</summary>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static bool HasExtensionKey(PerspectiveScope? scope, string? key) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>Whether the scope holds an extension with this value.</summary>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static bool HasExtensionValue(PerspectiveScope? scope, string? value) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>Whether the scope holds one extension with both this key and this value.</summary>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static bool HasExtension(PerspectiveScope? scope, string? key, string? value) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>The number of elements in one of the scope's arrays.</summary>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static int Count(PerspectiveScope? scope, string key) => throw new NotSupportedException(MARKER_ONLY);

  /// <summary>The scope column as jsonb text, the argument a scope table function takes.</summary>
  [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "A query marker: the parameters are read by its translation.")]
  internal static string Column(PerspectiveScope? scope) => throw new NotSupportedException(MARKER_ONLY);

  internal static readonly MethodInfo ColumnMethod = ((Func<PerspectiveScope?, string>)Column).Method;
  internal static readonly MethodInfo AnyAllowedPrincipalMethod = ((Func<PerspectiveScope?, IEnumerable<string>, bool>)AnyAllowedPrincipal).Method;
  internal static readonly MethodInfo HasAllowedPrincipalMethod = ((Func<PerspectiveScope?, string?, bool>)HasAllowedPrincipal).Method;
  internal static readonly MethodInfo HasExtensionKeyMethod = ((Func<PerspectiveScope?, string?, bool>)HasExtensionKey).Method;
  internal static readonly MethodInfo HasExtensionValueMethod = ((Func<PerspectiveScope?, string?, bool>)HasExtensionValue).Method;
  internal static readonly MethodInfo HasExtensionMethod = ((Func<PerspectiveScope?, string?, string?, bool>)HasExtension).Method;
  internal static readonly MethodInfo CountMethod = ((Func<PerspectiveScope?, string, int>)Count).Method;

  /// <summary>The type a traversal into the scope and a built document carry: jsonb.</summary>
  [SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
    Justification = "The provider's jsonb mapping has no public constructor surface; JsonbDocument builds its documents the same way.")]
  private static readonly RelationalTypeMapping _jsonb = new NpgsqlJsonTypeMapping("jsonb", typeof(string), null);

  /// <summary>The scope column itself, typed as jsonb text for a table function's argument.</summary>
  internal static SqlExpression EmitColumn(IReadOnlyList<SqlExpression> args) =>
    args[0] is ColumnExpression column
      ? new ColumnExpression(column.Name, column.TableAlias, typeof(string), _jsonb, column.IsNullable)
      : new SqlUnaryExpression(System.Linq.Expressions.ExpressionType.Convert, args[0], typeof(string), _jsonb);

  /// <summary><c>COALESCE((scope -&gt; 'ap') ?| principals, false)</c>.</summary>
  /// <remarks>Built by the provider's public factory, as the stored scope's own any-principal translation is (#3317).</remarks>
  internal static SqlExpression EmitAnyAllowedPrincipal(NpgsqlSqlExpressionFactory sql, IReadOnlyList<SqlExpression> args) =>
    _falseWhenNull(sql.MakePostgresBinary(PgExpressionType.JsonExistsAny, _member(args[0], ALLOWED_PRINCIPALS), args[1]));

  /// <summary>
  /// <c>scope @&gt; jsonb_build_object('ap', jsonb_build_array(principal))</c>: containment of the whole scope, which its
  /// GIN index answers, rather than an operator on the extracted array, which no index covers.
  /// </summary>
  /// <remarks>Built by the provider's public factory, as every containment test is (#3317).</remarks>
  internal static SqlExpression EmitHasAllowedPrincipal(NpgsqlSqlExpressionFactory sql, IReadOnlyList<SqlExpression> args) {
    var array = new SqlFunctionExpression(
      "jsonb_build_array", [args[1]], nullable: false, argumentsPropagateNullability: _one, typeof(string), _jsonb);
    var document = new SqlFunctionExpression(
      "jsonb_build_object", [_text(ALLOWED_PRINCIPALS), array], nullable: false,
      argumentsPropagateNullability: _two, typeof(string), _jsonb);
    return sql.Contains(args[0], document);
  }

  /// <summary><c>scope @&gt; jsonb_build_object('ex', jsonb_build_array(jsonb_build_object('k', key)))</c>.</summary>
  internal static SqlExpression EmitHasExtensionKey(NpgsqlSqlExpressionFactory sql, IReadOnlyList<SqlExpression> args) =>
    _containsExtension(sql, args[0], [EXTENSION_KEY, args[1]]);

  /// <summary><c>scope @&gt; jsonb_build_object('ex', jsonb_build_array(jsonb_build_object('v', value)))</c>.</summary>
  internal static SqlExpression EmitHasExtensionValue(NpgsqlSqlExpressionFactory sql, IReadOnlyList<SqlExpression> args) =>
    _containsExtension(sql, args[0], [EXTENSION_VALUE, args[1]]);

  /// <summary><c>scope @&gt; jsonb_build_object('ex', jsonb_build_array(jsonb_build_object('k', key, 'v', value)))</c>.</summary>
  internal static SqlExpression EmitHasExtension(NpgsqlSqlExpressionFactory sql, IReadOnlyList<SqlExpression> args) =>
    _containsExtension(sql, args[0], [EXTENSION_KEY, args[1], EXTENSION_VALUE, args[2]]);

  /// <summary><c>jsonb_array_length(scope -&gt; key)</c>.</summary>
  internal static SqlExpression EmitCount(IReadOnlyList<SqlExpression> args) =>
    new SqlFunctionExpression(
      "jsonb_array_length", [_member(args[0], (string)((SqlConstantExpression)args[1]).Value!)], nullable: true,
      argumentsPropagateNullability: _one, typeof(int), IntTypeMapping.Default);

  /// <summary>
  /// Containment of the element document, built by the provider's public factory (#3317): each name a constant key, each
  /// other entry the value under the key before it.
  /// </summary>
  private static SqlExpression _containsExtension(NpgsqlSqlExpressionFactory sql, SqlExpression scope, object[] pairs) {
    var arguments = new SqlExpression[pairs.Length];
    for (var i = 0; i < pairs.Length; i++) {
      arguments[i] = pairs[i] is string key ? _text(key) : (SqlExpression)pairs[i];
    }

    var element = new SqlFunctionExpression(
      "jsonb_build_object", arguments, nullable: false,
      argumentsPropagateNullability: new bool[arguments.Length], typeof(string), _jsonb);
    var array = new SqlFunctionExpression(
      "jsonb_build_array", [element], nullable: false, argumentsPropagateNullability: _one, typeof(string), _jsonb);
    var document = new SqlFunctionExpression(
      "jsonb_build_object", [_text(EXTENSIONS), array], nullable: false,
      argumentsPropagateNullability: _two, typeof(string), _jsonb);
    return sql.Contains(scope, document);
  }

  /// <summary><c>scope -&gt; key</c>, as jsonb.</summary>
  /// <remarks>
  /// The provider's public factory has no single-key <c>-&gt;</c> of its own (its JSON traversal is the expression a
  /// complex property's member is, which the library's other rewrites read as one), so this is the arbitrary-operator
  /// expression, as <see cref="StoredScopeMember"/>'s <c>-&gt;&gt;</c> is.
  /// </remarks>
  [SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
    Justification = "PgUnknownBinaryExpression is the provider's seam for an operator its public factory cannot build, as StoredScopeMember uses it.")]
  private static PgUnknownBinaryExpression _member(SqlExpression scope, string key) =>
    new PgUnknownBinaryExpression(scope, _text(key), "->", typeof(string), _jsonb);

  private static SqlFunctionExpression _falseWhenNull(SqlExpression predicate) =>
    new SqlFunctionExpression(
      "COALESCE", [predicate, new SqlConstantExpression(false, typeof(bool), BoolTypeMapping.Default)], nullable: false,
      argumentsPropagateNullability: _two, typeof(bool), BoolTypeMapping.Default);

  private static SqlConstantExpression _text(string value) => new(value, typeof(string), StringTypeMapping.Default);

  private static readonly bool[] _one = [false];
  private static readonly bool[] _two = [false, false];
}
