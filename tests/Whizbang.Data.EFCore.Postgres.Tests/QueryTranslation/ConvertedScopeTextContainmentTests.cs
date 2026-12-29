// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// Which translated members <see cref="JsonbContainment.ConvertedScopeContainment"/> builds containment of the scope for
/// (dotnet/efcore#40026, #3297): exactly <c>scope -&gt;&gt; 't'</c>, <c>'u'</c>, <c>'o'</c> and <c>'c'</c>, the provider's
/// text reads of a converted scope's four text members, and nothing else that resembles them.
/// </summary>
/// <remarks>
/// Hand-built, because the near misses come from no query: a translation the library does not control can produce one,
/// and building containment for it would compile a filter that matches the wrong rows.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/JsonbContainment.cs</code-under-test>
[Category("Shard1")]
[SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
  Justification = "PgJsonTraversalExpression and PgBinaryExpression are the provider's expressions the code under test reads and builds.")]
public class ConvertedScopeTextContainmentTests {
  private static readonly NpgsqlSqlExpressionFactory _sql = _factory();

  private static NpgsqlSqlExpressionFactory _factory() {
    using var context = new DbContext(new DbContextOptionsBuilder().UseNpgsql("Host=localhost;Database=scope-text;Username=u;Password=p").Options);
    return (NpgsqlSqlExpressionFactory)context.GetService<ISqlExpressionFactory>();
  }

  private static readonly RelationalTypeMapping _text = new StringTypeMapping("text", System.Data.DbType.String);
  private static readonly RelationalTypeMapping _jsonb = new StringTypeMapping("jsonb", System.Data.DbType.String);

  private static readonly SqlExpression _value = new SqlConstantExpression("tenant-a", typeof(string), _text);

  private static ColumnExpression _column(string name) => new(name, "p", typeof(string), _jsonb, nullable: false);

  private static SqlConstantExpression _key(object key) => new(key, key.GetType(), _text);

  private static PgJsonTraversalExpression _traversal(SqlExpression expression, SqlExpression[] path, bool returnsText = true) =>
    new(expression, path, returnsText, typeof(string), _text);

  [Test]
  [Arguments("t")]
  [Arguments("u")]
  [Arguments("o")]
  [Arguments("c")]
  public async Task ATextMemberOfTheScope_IsContainmentOfTheScopeAsync(string key) {
    var column = _column("scope");

    var built = JsonbContainment.ConvertedScopeContainment(_sql, _traversal(column, [_key(key)]), _value);

    await Assert.That(built).IsTypeOf<PgBinaryExpression>();
    var contains = (PgBinaryExpression)built!;
    await Assert.That(contains.OperatorType).IsEqualTo(PgExpressionType.Contains);
    await Assert.That(contains.Left).IsSameReferenceAs(column);
    await Assert.That(contains.Right).IsTypeOf<SqlFunctionExpression>();
    var document = (SqlFunctionExpression)contains.Right;
    await Assert.That(document.Name).IsEqualTo("jsonb_build_object");
    await Assert.That(((SqlConstantExpression)document.Arguments![0]).Value).IsEqualTo(key);
    await Assert.That(document.Arguments[1]).IsSameReferenceAs(_value);
  }

  [Test]
  public async Task AnotherKeyOfTheScope_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(_sql, _traversal(_column("scope"), [_key("ap")]), _value)).IsNull()
      .Because("only the four text members are stored as strings under their own key");

  [Test]
  public async Task AJsonRead_RatherThanAText_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(
      _sql, _traversal(_column("scope"), [_key("t")], returnsText: false), _value)).IsNull();

  [Test]
  public async Task ATextReadOfAnotherColumn_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(_sql, _traversal(_column("data"), [_key("t")]), _value)).IsNull();

  [Test]
  public async Task ATextReadOfSomethingOtherThanAColumn_IsNotBuiltAsync() {
    var nested = _traversal(_column("scope"), [_key("ex")], returnsText: false);

    await Assert.That(JsonbContainment.ConvertedScopeContainment(_sql, _traversal(nested, [_key("t")]), _value)).IsNull();
  }

  [Test]
  public async Task ADeeperPath_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(
      _sql, _traversal(_column("scope"), [_key("t"), _key("x")]), _value)).IsNull();

  [Test]
  public async Task AnEmptyPath_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(_sql, _traversal(_column("scope"), []), _value)).IsNull();

  [Test]
  public async Task APositionRatherThanAKey_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(_sql, _traversal(_column("scope"), [_key(0)]), _value)).IsNull();

  [Test]
  public async Task AKeyThatIsNotAConstant_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(
      _sql, _traversal(_column("scope"), [_column("k")]), _value)).IsNull();

  [Test]
  public async Task AMemberThatIsNotATraversal_IsNotBuiltAsync() =>
    await Assert.That(JsonbContainment.ConvertedScopeContainment(_sql, _column("scope"), _value)).IsNull();
}
