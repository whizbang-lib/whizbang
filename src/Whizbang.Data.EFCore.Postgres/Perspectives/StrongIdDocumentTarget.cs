// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Names the database schema a framework write targets, so a strongly-typed id in the documents it serializes takes the
/// form that schema's gate allows rather than the process's (#2518, <see cref="WhizbangIdDocumentForm.WritingTo"/>).
/// </summary>
/// <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveUpsertStrongIdFormTests.cs</tests>
internal static class StrongIdDocumentTarget {
  /// <summary>
  /// Targets the schema a table lives in, in the database the context's connection reaches, as the server names it
  /// (<see cref="PostgresServerDatabase"/>); until that name is known, a provisional one no gate opens, so the write takes
  /// the object form every release reads.
  /// </summary>
  /// <param name="context">The context that writes.</param>
  /// <param name="schema">The table's schema; null is <c>public</c>.</param>
  /// <returns>The scope; disposing it restores the target before.</returns>
  internal static IDisposable Of(DbContext context, string? schema) =>
    WhizbangIdDocumentForm.WritingTo(
      context.Database.IsRelational() ? PostgresServerDatabase.KeyOf(context.Database.GetDbConnection()) : null, schema);

  /// <summary>
  /// Targets every schema the context's next save writes into: the tables of each tracked entity it does not delete. The
  /// save writes a strongly-typed id as its UUID string only while every one of their gates is open, so one schema's form
  /// never reaches another's rows (#2518). Call <see cref="ResolveAsync"/> first, so the database is known by the name the
  /// server gives it.
  /// </summary>
  /// <remarks>
  /// The entries are read from the state manager, which neither scans for changes nor builds an <c>EntityEntry</c> per
  /// row, so naming the schemas is not a second scan before the save's own and costs the same however many rows are
  /// tracked; each entity type's schema is read once. An entity changed since the last scan is then still
  /// <c>Unchanged</c>, which is why every entry not being deleted counts, not only the added and modified ones: a schema
  /// of a row the save will not write only keeps the form every release reads.
  /// </remarks>
  /// <param name="context">The context about to save.</param>
  /// <returns>The scope; disposing it restores the target before.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdTrackedSaveFormTests.cs:FlushAsync_ScansForChangesOnceAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdTrackedSaveFormTests.cs:FlushAsync_ARowOfAHeldSchemaChangedButNotYetDetected_StillHoldsTheFormAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdDocumentTargetAllocationTests.cs:NamingTheTrackedSchemas_AllocatesTheSame_WhateverTheRowCountAsync</tests>
  [SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
    Justification = "The state manager is the only reader of the tracked entries that neither scans for changes nor allocates per row; the flush path runs it on every save.")]
  [SuppressMessage("Minor Code Smell", "S3267:Loops should be simplified with \"LINQ\" expressions",
    Justification = "A loop, so naming the schemas on every save allocates nothing per tracked row.")]
  internal static IDisposable OfTracked(DbContext context) {
    var types = new HashSet<IEntityType>();
    var schemas = new List<string?>();
    foreach (var entry in context.GetService<IStateManager>().Entries) {
      if (entry.EntityState is not (EntityState.Deleted or EntityState.Detached) && types.Add(entry.EntityType)
          && !schemas.Contains(entry.EntityType.GetSchema())) {
        schemas.Add(entry.EntityType.GetSchema());
      }
    }
    return WhizbangIdDocumentForm.WritingTo(
      context.Database.IsRelational() ? PostgresServerDatabase.KeyOf(context.Database.GetDbConnection()) : null, schemas);
  }

  /// <summary>
  /// Asks the server for the name of the database the context's connection reaches, unless this process knows it: once for
  /// each host and requested database, opening the connection for it if it is closed. Awaited before a scope is taken,
  /// since a scope set inside an async method would not reach its caller.
  /// </summary>
  /// <param name="context">The context.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes once the name is known.</returns>
  internal static async ValueTask ResolveAsync(DbContext context, CancellationToken cancellationToken) {
    if (!context.Database.IsRelational()) {
      return;
    }
    var connection = context.Database.GetDbConnection();
    if (!PostgresServerDatabase.KeyOf(connection).StartsWith('?')) {
      return;
    }
    await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    try {
      await PostgresServerDatabase.ResolveAsync(connection, cancellationToken).ConfigureAwait(false);
    } finally {
      await context.Database.CloseConnectionAsync().ConfigureAwait(false);
    }
  }
}
