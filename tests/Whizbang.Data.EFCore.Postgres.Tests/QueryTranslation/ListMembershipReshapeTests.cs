// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// #3318: which translated list membership tests are reshaped into containment of the root document, asserted against
/// hand-built expressions. Each refusal is a shape where the two forms could answer differently, or one no query a
/// repository writes produces today and a provider version could.
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment#list-membership</docs>
[Category("Shard1")]
public class ListMembershipReshapeTests {
  private const string ALIAS = "w";

  private static readonly NpgsqlSqlExpressionFactory _sql = _factory();

  private static NpgsqlSqlExpressionFactory _factory() {
    using var context = new DbContext(new DbContextOptionsBuilder().UseNpgsql("Host=localhost;Database=lists;Username=u;Password=p").Options);
    return (NpgsqlSqlExpressionFactory)context.GetService<ISqlExpressionFactory>();
  }

  private static readonly RelationalTypeMapping _jsonb = new StringTypeMapping("jsonb", DbType.String);
  private static readonly RelationalTypeMapping _text = StringTypeMapping.Default;

  private static ColumnExpression _data(RelationalTypeMapping? mapping = null) =>
    new("data", ALIAS, typeof(string), mapping ?? _jsonb, nullable: false);

  private static JsonScalarExpression _list(ColumnExpression? column = null, Type? type = null, PathSegment[]? path = null) =>
    new(column ?? _data(), path ?? [new PathSegment("Tags")], type ?? typeof(List<string>), _jsonb, nullable: true);

  private static SqlFunctionExpression _toJsonb(SqlExpression value, string name = "to_jsonb") =>
    new(name, [value], nullable: true, argumentsPropagateNullability: [true], typeof(string), _jsonb);

  private static SqlParameterExpression _parameter(Type? type = null, RelationalTypeMapping? mapping = null) =>
    new("tag", "tag", type ?? typeof(string), true, null, mapping ?? _text);

  /// <summary><c>data @&gt; jsonb_build_object(key..., jsonb_build_array(element))</c>, as the reshape is expected to build it.</summary>
  private static SqlExpression _rootContainment(SqlExpression element, params string[] path) {
    SqlExpression document = new SqlFunctionExpression(
      "jsonb_build_array", [element], nullable: true, argumentsPropagateNullability: [false], typeof(string), _jsonb);
    for (var i = path.Length - 1; i >= 0; i--) {
      document = new SqlFunctionExpression(
        "jsonb_build_object", [new SqlConstantExpression(path[i], typeof(string), StringTypeMapping.Default), document],
        nullable: true, argumentsPropagateNullability: [false, false], typeof(string), _jsonb);
    }

    return _sql.Contains(_data(), document);
  }

  private static SqlExpression? _reshape(SqlExpression expression, bool inScope = true) =>
    ContainmentSqlRewriter.ListMembership(_sql, expression, _ => inScope);

  // ========================================
  // Reshaped
  // ========================================

  /// <summary>A parameter: both forms behind the null test of the value, so the command keeps the one that answers it.</summary>
  [Test]
  public async Task AParameter_IsReshapedBehindTheNullGuardAsync() {
    var parameter = _parameter();
    var test = _sql.Contains(_list(), _toJsonb(parameter));

    var reshaped = _reshape(test);

    await Assert.That(reshaped).IsTypeOf<SqlBinaryExpression>();
    var guard = (SqlBinaryExpression)reshaped!;
    await Assert.That(guard.OperatorType).IsEqualTo(ExpressionType.OrElse);
    var whenNotNull = (SqlBinaryExpression)guard.Left;
    await Assert.That(whenNotNull.Left).IsEqualTo(
      new SqlUnaryExpression(ExpressionType.NotEqual, parameter, typeof(bool), BoolTypeMapping.Default));
    await Assert.That(whenNotNull.Right).IsEqualTo(_rootContainment(_toJsonb(parameter), "Tags"));
    await Assert.That(((SqlBinaryExpression)guard.Right).Right).IsSameReferenceAs(test);
  }

  /// <summary>A literal, cast to its own type as the provider writes it, needs no guard.</summary>
  [Test]
  public async Task ALiteral_IsReshapedWithoutAGuardAsync() {
    var literal = new SqlUnaryExpression(ExpressionType.Convert, new SqlConstantExpression("t7", typeof(string), _text), typeof(string), _text);

    var element = _toJsonb(literal);

    var reshaped = _reshape(_sql.Contains(_list(), element));

    await Assert.That(reshaped).IsEqualTo(_rootContainment(element, "Tags")).Because("a literal is never null, so no guard");
  }

  /// <summary>An element with no type mapping is a scalar of its type.</summary>
  [Test]
  public async Task AnElementWithoutAMapping_IsReshapedAsync() {
    var constant = new SqlConstantExpression(7, typeof(int), typeMapping: null);

    await Assert.That(_reshape(_sql.Contains(_list(type: typeof(int[])), _toJsonb(constant)))).IsNotNull();
  }

  // ========================================
  // Left as the provider built it
  // ========================================

  /// <summary>Anything but the provider's containment test of a list member.</summary>
  [Test]
  public async Task AnythingButAContainmentTestOfAColumnsList_IsLeftAloneAsync() {
    var parameter = _parameter();

    await Assert.That(_reshape(new SqlConstantExpression(true, typeof(bool), BoolTypeMapping.Default))).IsNull();
    await Assert.That(_reshape(_sql.ContainedBy(_list(), _toJsonb(parameter)))).IsNull().Because("not containment");
    await Assert.That(_reshape(_sql.Contains(_data(), _toJsonb(parameter)))).IsNull().Because("the column itself, not a member");
    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(parameter, "jsonb_build_array")))).IsNull().Because("not the provider's element");
    await Assert.That(_reshape(_sql.Contains(_list(), _parameter(mapping: _jsonb)))).IsNull().Because("not a built element");
  }

  /// <summary>A list read from a source with no mapping, or not from a table of this select.</summary>
  [Test]
  public async Task AListReadFromAnythingButATableInScope_IsLeftAloneAsync() {
    var unmapped = new ColumnExpression("data", ALIAS, typeof(string), null, nullable: false);
    var element = _toJsonb(_parameter());
    var fromAnElement = new JsonScalarExpression(_toJsonb(_parameter()), [new PathSegment("Tags")], typeof(List<string>), _jsonb, nullable: true);

    await Assert.That(_reshape(_sql.Contains(_list(unmapped), element))).IsNull().Because("no mapping to build the document with");
    await Assert.That(_reshape(_sql.Contains(fromAnElement, element))).IsNull().Because("not read from a column");
    await Assert.That(_reshape(_sql.Contains(_list(), element), inScope: false)).IsNull().Because("not a table of this select");
  }

  /// <summary>A member that is text, not a list: containment of a string is not membership.</summary>
  [Test]
  public async Task AMemberThatIsNotAList_IsLeftAloneAsync() =>
    await Assert.That(_reshape(_sql.Contains(_list(type: typeof(string)), _toJsonb(_parameter())))).IsNull();

  /// <summary>
  /// Only a literal's cast to its own type is read through: a cast of a parameter, or another operator over a literal, is
  /// not a value the provider writes for an element.
  /// </summary>
  [Test]
  public async Task AnElementComputedFromAValue_IsLeftAloneAsync() {
    var castParameter = new SqlUnaryExpression(ExpressionType.Convert, _parameter(), typeof(string), _text);
    var negated = new SqlUnaryExpression(ExpressionType.Negate, new SqlConstantExpression(7, typeof(int), IntTypeMapping.Default), typeof(int), IntTypeMapping.Default);

    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(castParameter)))).IsNull();
    await Assert.That(_reshape(_sql.Contains(_list(type: typeof(int[])), _toJsonb(negated)))).IsNull();
  }

  /// <summary>A value read from the row, and a null written into the query.</summary>
  [Test]
  public async Task AValueFromTheRowOrALiteralNull_IsLeftAloneAsync() {
    var otherColumn = new ColumnExpression("title", ALIAS, typeof(string), _text, nullable: false);
    var literalNull = new SqlConstantExpression(null, typeof(string), _text);

    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(otherColumn)))).IsNull().Because("varies per row");
    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(literalNull)))).IsNull().Because("[null] matches a list holding a null");
  }

  /// <summary>An element that is itself a list or a document: inside an array, containment of one is a subset.</summary>
  [Test]
  public async Task AnElementThatIsNotAScalar_IsLeftAloneAsync() {
    var list = _parameter(typeof(List<string>));
    var document = _parameter(mapping: new StringTypeMapping("json", DbType.String));
    var array = _parameter(mapping: new StringTypeMapping("text[]", DbType.String));

    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(list)))).IsNull();
    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(_parameter(mapping: _jsonb))))).IsNull();
    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(document)))).IsNull();
    await Assert.That(_reshape(_sql.Contains(_list(), _toJsonb(array)))).IsNull();
  }

  /// <summary>A path through a position: containment has no key for "the third element".</summary>
  [Test]
  public async Task APathThroughAPosition_IsLeftAloneAsync() {
    var positional = _list(path: [new PathSegment(new SqlConstantExpression(0, typeof(int), IntTypeMapping.Default))]);

    await Assert.That(_reshape(_sql.Contains(positional, _toJsonb(_parameter())))).IsNull();
  }
}
