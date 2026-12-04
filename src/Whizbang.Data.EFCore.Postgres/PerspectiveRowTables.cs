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

  /// <summary>
  /// The table a write of <typeparamref name="TModel"/>'s rows addresses when a caller names <paramref name="tableName"/>
  /// (#2773): the store the context maps the row to, when <paramref name="tableName"/> is that store's read model;
  /// otherwise <paramref name="tableName"/> as given (a blank one included, which the writer declines). A caller names the read model (its contract view refuses writes),
  /// and a row mapped to a table under the name given keeps it.
  /// </summary>
  /// <typeparam name="TModel">The read model.</typeparam>
  /// <param name="context">The context whose model maps the row.</param>
  /// <param name="tableName">The name the caller gave.</param>
  /// <returns>The table to write.</returns>
  /// <docs>fundamentals/perspectives/read-contract#storage-is-internal</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowTablesTests.cs:StoreOf_AReadModelsName_IsTheStoreItsRowIsMappedTo_AndAnyOtherName_ItselfAsync</tests>
  internal static string StoreOf<TModel>(DbContext context, string tableName) where TModel : class =>
    !string.IsNullOrWhiteSpace(tableName)
      && context.Model.FindEntityType(typeof(Whizbang.Core.Lenses.PerspectiveRow<TModel>)) is { } row
      && TableOf(row) is { } mapped
      && string.Equals(mapped, Whizbang.Core.Perspectives.PerspectiveStoreNames.Of(tableName), StringComparison.Ordinal)
      ? mapped
      : tableName;
}
