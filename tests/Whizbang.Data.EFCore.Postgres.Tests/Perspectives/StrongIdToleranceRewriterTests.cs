// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The rewrite that reads a strongly-typed id in either stored form changes only what reads an id (#2518). Driven with
/// hand-built SQL expressions, for the shapes no query in this suite produces.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/StrongIdToleranceRewriter.cs</code-under-test>
[Category("Unit")]
[Category("Shard1")]
[SuppressMessage("Usage", "EF1001:Internal EF Core API usage", Justification = "The containment operator's expression type is the provider's internal one, as in the rewriter under test.")]
public class StrongIdToleranceRewriterTests {
  private static readonly RelationalTypeMapping _text = new StringTypeMapping("text", System.Data.DbType.String);
  private static readonly RelationalTypeMapping _jsonb = new StringTypeMapping("jsonb", System.Data.DbType.String);

  /// <summary>
  /// A containment test whose left side carries no type mapping holds no collection of ids, so it is not given a second
  /// arm for the object form: it comes back as the very expression it was.
  /// </summary>
  [Test]
  public async Task AContainmentWhoseLeftHasNoTypeMapping_IsLeftAsItIsAsync() {
    var left = new SqlConstantExpression("[]", typeof(string), typeMapping: null);
    var right = new SqlFunctionExpression(
      "to_jsonb", [new SqlConstantExpression("x", typeof(string), _text)], nullable: true, argumentsPropagateNullability: [true],
      typeof(string), _jsonb);
    var contains = new PgBinaryExpression(PgExpressionType.Contains, left, right, typeof(bool), BoolTypeMapping.Default);

    var rewritten = new StrongIdToleranceRewriter(_text, _jsonb, BoolTypeMapping.Default).Rewrite(contains);

    await Assert.That(rewritten).IsSameReferenceAs(contains);
  }

  /// <summary>
  /// A cast of a JSON traversal (<c>CAST(data -&gt;&gt; 'OrderId' AS uuid)</c>) produced for a scalar <c>jsonb</c>
  /// column with a value converter is rewritten to read either stored form (#3096).
  /// </summary>
  [Test]
  public async Task AConvertOfJsonTraversalWithWhizbangIdMapping_IsRewrittenToEitherFormAsync() {
    var mapping = WhizbangIdTypeMapping.For(typeof(TestOrderId))!;
    var column = new ColumnExpression("data", "w", typeof(string), _jsonb, nullable: false);
    var traversal = new PgJsonTraversalExpression(
      column, [new SqlConstantExpression("OrderId", typeof(string), _text)], returnsText: true, typeof(string), _text);
    var cast = new SqlUnaryExpression(ExpressionType.Convert, traversal, typeof(TestOrderId), mapping);

    var rewritten = new StrongIdToleranceRewriter(_text, _jsonb, BoolTypeMapping.Default).Rewrite(cast);

    await Assert.That(rewritten).IsTypeOf<SqlFunctionExpression>();
    var fn = (SqlFunctionExpression)rewritten;
    await Assert.That(fn.Name).IsEqualTo("uuid");
    await Assert.That(fn.TypeMapping).IsSameReferenceAs(mapping);
    await Assert.That(fn.Arguments).Count().IsEqualTo(1);
    await Assert.That(fn.Arguments![0]).IsTypeOf<CaseExpression>();
  }

  /// <summary>
  /// A <see cref="PgJsonTraversalExpression"/> carrying <see cref="WhizbangIdTypeMapping"/> directly is rewritten to
  /// read either stored form, while one with another mapping (or a <c>Convert</c> over a non-traversal expression) is
  /// left untouched (#3096).
  /// </summary>
  [Test]
  public async Task AJsonTraversalWithWhizbangIdMapping_IsRewritten_AndPlainNodesAreLeftAsTheyAreAsync() {
    var mapping = WhizbangIdTypeMapping.For(typeof(TestOrderId))!;
    var column = new ColumnExpression("data", "w", typeof(string), _jsonb, nullable: false);
    var mappedTraversal = new PgJsonTraversalExpression(
      column, [new SqlConstantExpression("OrderId", typeof(string), _text)], returnsText: false, typeof(TestOrderId), mapping);
    var plainTraversal = new PgJsonTraversalExpression(
      column, [new SqlConstantExpression("Name", typeof(string), _text)], returnsText: true, typeof(string), _text);
    var nonTraversalCast = new SqlUnaryExpression(
      ExpressionType.Convert, new ColumnExpression("id", "w", typeof(Guid), mapping, nullable: false), typeof(TestOrderId), mapping);
    var nonIdCast = new SqlUnaryExpression(
      ExpressionType.Convert, plainTraversal, typeof(string), _text);
    var nonCastUnary = new SqlUnaryExpression(
      ExpressionType.Not, new SqlConstantExpression(true, typeof(bool), BoolTypeMapping.Default), typeof(bool), BoolTypeMapping.Default);
    var rewriter = new StrongIdToleranceRewriter(_text, _jsonb, BoolTypeMapping.Default);

    var rewrittenTraversal = rewriter.Rewrite(mappedTraversal);
    var unchangedTraversal = rewriter.Rewrite(plainTraversal);
    var unchangedCast = rewriter.Rewrite(nonTraversalCast);
    var unchangedNonIdCast = rewriter.Rewrite(nonIdCast);
    var unchangedUnary = rewriter.Rewrite(nonCastUnary);

    await Assert.That(rewrittenTraversal).IsTypeOf<SqlFunctionExpression>();
    await Assert.That(((SqlFunctionExpression)rewrittenTraversal).Name).IsEqualTo("uuid");
    await Assert.That(unchangedTraversal).IsSameReferenceAs(plainTraversal);
    await Assert.That(unchangedCast).IsSameReferenceAs(nonTraversalCast);
    await Assert.That(unchangedNonIdCast).IsSameReferenceAs(nonIdCast);
    await Assert.That(unchangedUnary).IsSameReferenceAs(nonCastUnary);
  }
}
