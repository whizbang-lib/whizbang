// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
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
}
