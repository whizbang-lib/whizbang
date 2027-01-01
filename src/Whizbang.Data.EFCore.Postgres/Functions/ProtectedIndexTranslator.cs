// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.EFCore.Postgres.Functions;

/// <summary>
/// Translates <see cref="ProtectedIndex.Stored"/> over a document member to the hash the member stores beside its sealed
/// value: <c>jsonb_extract_path_text(data, 'Member', 'h')</c>, the expression the member's hash index is built over
/// (#2918).
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#hashed-lookups</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedProjectionsTests.cs</tests>
public sealed class ProtectedIndexTranslator(ISqlExpressionFactory sqlExpressionFactory, IRelationalTypeMappingSource typeMappingSource)
    : IMethodCallTranslator {
  private static readonly MethodInfo _stored = typeof(ProtectedIndex).GetMethod(nameof(ProtectedIndex.Stored))!;

  /// <summary>The name of the property a sealed value's hash is stored under.</summary>
  public const string HASH_PROPERTY = "h";

  /// <inheritdoc/>
  public SqlExpression? Translate(
      SqlExpression? instance,
      MethodInfo method,
      IReadOnlyList<SqlExpression> arguments,
      IDiagnosticsLogger<DbLoggerCategory.Query> logger) {
    if (!method.Equals(_stored)) {
      return null;
    }
    // The rewrite boxes the member (Stored takes an object); a reference-typed member named directly arrives unboxed.
    var member = arguments[0] is SqlUnaryExpression { OperatorType: System.Linq.Expressions.ExpressionType.Convert } convert
      ? convert.Operand
      : arguments[0];
    if (member is not JsonScalarExpression { Json: var document } scalar) {
      throw new InvalidOperationException(
        "A hashed lookup reads the hash a perspective document member stores; only a member of the document has one.");
    }
    var text = typeMappingSource.FindMapping(typeof(string))!;
    List<SqlExpression> path = [document, .. scalar.Path.Select(s => sqlExpressionFactory.Constant(s.PropertyName!, text)),
      sqlExpressionFactory.Constant(HASH_PROPERTY, text)];
    return sqlExpressionFactory.Function(
      "jsonb_extract_path_text", path, nullable: true, argumentsPropagateNullability: path.Select(static _ => true), typeof(string), text);
  }
}

/// <summary>Contributes <see cref="ProtectedIndexTranslator"/> to Entity Framework's method translators.</summary>
/// <docs>fundamentals/security/subject-data-protection#hashed-lookups</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedProjectionsTests.cs</tests>
public sealed class ProtectedIndexTranslatorPlugin(ISqlExpressionFactory sqlExpressionFactory, IRelationalTypeMappingSource typeMappingSource)
    : IMethodCallTranslatorPlugin {
  /// <inheritdoc/>
  public IEnumerable<IMethodCallTranslator> Translators { get; } = [new ProtectedIndexTranslator(sqlExpressionFactory, typeMappingSource)];
}
