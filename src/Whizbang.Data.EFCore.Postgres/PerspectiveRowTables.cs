// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The table a perspective row's own SQL addresses (#2629). A row with a <c>[VectorField(Shared = true)]</c> field is
/// mapped to its read view, which reads the vector where it is; the framework's statements (a version read, a set-based
/// write, a rebuild's redirect, a stored-form rewrite) address the table under it, which the generated configuration
/// records as an annotation. Every other row's table is its mapped one.
/// </summary>
/// <remarks>
/// The one place a perspective row's table is read from the EF Core model: <c>PerspectiveRowTablesTests</c> fails when
/// framework code asks the model for <c>GetTableName()</c> anywhere else, since that would name the view.
/// </remarks>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowTablesTests.cs</tests>
internal static class PerspectiveRowTables {
  /// <summary>The annotation the generated configuration records a shared row's table under.</summary>
  internal const string TABLE_ANNOTATION = "Whizbang:PerspectiveTable";

  /// <summary>The table the framework's SQL addresses for <paramref name="entityType"/>, or null when it maps none.</summary>
  internal static string? TableOf(IReadOnlyEntityType entityType) =>
    entityType.FindAnnotation(TABLE_ANNOTATION)?.Value as string ?? entityType.GetTableName();
}
