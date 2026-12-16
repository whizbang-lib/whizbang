// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The row-version reads behind a per-stream apply's lost-update guard (issue #928). A perspective row's
/// version is its PostgreSQL <c>xmin</c>: the id of the transaction that wrote the row's current version.
/// Every <c>UPDATE</c> produces a new row version with a new <c>xmin</c>, whichever path issued it (a
/// per-stream write, a collective apply on either driver, a consumer's own SQL) and whether or not it bumped
/// the <c>version</c> column, which apply hooks may leave alone or set explicitly. So no writer has to
/// cooperate, the column needs no migration, and existing rows are covered as they stand.
/// </summary>
/// <remarks>
/// <para>
/// A locking read (<c>FOR SHARE</c>, <c>FOR UPDATE</c>) does not move <c>xmin</c>, a rolled-back update does
/// not either (the old version stays current), and <c>VACUUM</c>, freezing and table rewrites preserve it.
/// Two different transactions never share an id within the 2^32-transaction wraparound horizon, far beyond
/// the milliseconds between an apply's read and its write.
/// </para>
/// <para>
/// Every read here runs on the context's own connection and joins its ambient transaction, like the atomic
/// upsert, so a caller that wrapped its writes together reads its own writes.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowVersionSqlTests.cs</tests>
internal static class PerspectiveRowVersionSql {
  /// <summary>
  /// True when <paramref name="context"/> talks to PostgreSQL, the only provider whose rows carry a version
  /// this guard can read. Any other provider (the InMemory test provider) is unchecked.
  /// </summary>
  internal static bool Supports(DbContext context) =>
    context.Database.ProviderName!.Contains("Npgsql", StringComparison.Ordinal);

  /// <summary>
  /// The quoted, schema-qualified table <c>PerspectiveRow&lt;TModel&gt;</c> is mapped to in the context's model.
  /// The model is the authority on where the rows live, so the version is read from the same table the
  /// model itself is read from.
  /// </summary>
  /// <exception cref="InvalidOperationException">The context does not map the perspective to a table.</exception>
  /// <remarks>
  /// A blue-green rebuild redirects the table in its own flow (<see cref="PerspectiveTableRedirect"/>); the
  /// shadow table it names is in the same schema.
  /// </remarks>
  internal static string QualifiedTable<TModel>(DbContext context) where TModel : class {
    var (schema, table) = _mapped<TModel>(context);
    return PgIdentifier.QualifyPrefix(schema) + PgIdentifier.Quote(PerspectiveTableRedirect.Resolve(table));
  }

  /// <summary>
  /// The quoted, schema-qualified shadow table a blue-green rebuild redirected <c>PerspectiveRow&lt;TModel&gt;</c>
  /// to in this flow, or null when this flow reads and writes the mapped table.
  /// </summary>
  internal static string? RedirectedTable<TModel>(DbContext context) where TModel : class {
    var (schema, table) = _mapped<TModel>(context);
    var target = PerspectiveTableRedirect.Resolve(table);
    return target == table ? null : PgIdentifier.QualifyPrefix(schema) + PgIdentifier.Quote(target);
  }

  /// <summary>The live table <typeparamref name="TModel"/>'s rows are mapped to, schema-qualified and quoted.</summary>
  internal static string MappedTable<TModel>(DbContext context) where TModel : class {
    var (schema, table) = _mapped<TModel>(context);
    return PgIdentifier.QualifyPrefix(schema) + PgIdentifier.Quote(table);
  }

  /// <summary>
  /// The live table a write to <paramref name="namedTable"/> keeps its soft-deleted records beside and keys them by
  /// (#3063): the table the context maps <c>PerspectiveRow&lt;TModel&gt;</c> to, which a blue-green rebuild's shadow
  /// table shares, or the named table itself when the context maps none. The atomic upsert writes a table by its name,
  /// so a context need not map the row at all, and with no mapping the named table is the only store there is.
  /// </summary>
  internal static string StoreTable<TModel>(DbContext context, string namedTable) where TModel : class =>
    _tryMapped<TModel>(context) is var (schema, table)
      ? PgIdentifier.QualifyPrefix(schema) + PgIdentifier.Quote(table)
      : namedTable;

  private static (string? Schema, string Table) _mapped<TModel>(DbContext context) where TModel : class =>
    _tryMapped<TModel>(context) ?? throw new InvalidOperationException(
      $"PerspectiveRow<{TypeNameFormatter.ForLog(typeof(TModel))}> is not mapped to a table in {TypeNameFormatter.ForLog(context.GetType())}, so its row version cannot be read.");

  private static (string? Schema, string Table)? _tryMapped<TModel>(DbContext context) where TModel : class {
    var entityType = context.Model.FindEntityType(typeof(PerspectiveRow<TModel>));
    return entityType is not null && PerspectiveRowTables.TableOf(entityType) is { } table ? (entityType.GetSchema(), table) : null;
  }

  /// <summary>
  /// Read the row's version together with the metadata the runner's idempotency filter needs, in one
  /// statement: <see cref="PerspectiveRowVersion.Absent"/> when there is no row.
  /// </summary>
  internal static async Task<PerspectiveApplyRead> ReadForApplyAsync(
      DbContext context, string qualifiedTable, Guid id, string livePredicate, CancellationToken cancellationToken) {
    // The statement and the mapping are the shared ones, so both drivers read a version the same way.
    return await _withCommandAsync(context, PerspectiveRowVersionCommands.ReadForApplySql(qualifiedTable) + livePredicate, id,
      async command => {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await PerspectiveRowVersionCommands.ReadApplyAsync(reader, cancellationToken).ConfigureAwait(false);
      }, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// <see cref="ReadForApplyAsync"/> for many rows in one statement (<c>id = ANY</c>): the batched row read of a
  /// set-based batch (#2246). An absent row is left out.
  /// </summary>
  internal static async Task<IReadOnlyDictionary<Guid, PerspectiveApplyRead>> ReadForApplyManyAsync(
      DbContext context, string qualifiedTable, Guid[] ids, string livePredicate, CancellationToken cancellationToken) {
    var connection = context.Database.GetDbConnection();
    var openedHere = connection.State != System.Data.ConnectionState.Open;
    if (openedHere) {
      await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    }
    IReadOnlyDictionary<Guid, PerspectiveApplyRead> result;
    try {
      await using var command = connection.CreateWhizbangCommand();
#pragma warning disable S2077, CA2100 // The table is a quoted identifier from the EF model; the ids are a parameter.
      command.CommandText = PerspectiveRowVersionCommands.ReadForApplyManySql(qualifiedTable) + livePredicate;
#pragma warning restore S2077, CA2100
      command.Transaction = context.Database.CurrentTransaction?.GetDbTransaction();
      command.Parameters.Add(new NpgsqlParameter(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      result = await PerspectiveRowVersionCommands.ReadApplyManyAsync(reader, cancellationToken).ConfigureAwait(false);
    } finally {
      if (openedHere) {
        await connection.CloseAsync().ConfigureAwait(false);
      }
    }
    return result;
  }

  /// <summary>
  /// Read the row's current version. With <paramref name="lockRow"/>, the row is locked for the rest of the
  /// caller's transaction (<c>FOR UPDATE</c>), so no writer can move it between this check and the write
  /// that follows: a collective arriving meanwhile waits, then applies on top of the row that write leaves.
  /// </summary>
  internal static Task<PerspectiveRowVersion> ReadVersionAsync(
      DbContext context, string qualifiedTable, Guid id, bool lockRow, CancellationToken cancellationToken) =>
    ReadVersionAsync(context, qualifiedTable, id, lockRow, string.Empty, cancellationToken);

  /// <summary>The read of <see cref="ReadVersionAsync(DbContext, string, Guid, bool, CancellationToken)"/>, narrowed to the live record (#3063).</summary>
  internal static Task<PerspectiveRowVersion> ReadVersionAsync(
      DbContext context, string qualifiedTable, Guid id, bool lockRow, string livePredicate, CancellationToken cancellationToken) {
    return _withCommandAsync(context, PerspectiveRowVersionCommands.ReadVersionSql(qualifiedTable, lockRow, livePredicate), id,
      async command =>
      await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is uint xmin
        ? PerspectiveRowVersion.Of(xmin)
        : PerspectiveRowVersion.Absent,
      cancellationToken);
  }

  /// <summary>
  /// Read one stored document column of the row as text, or null when there is no row or the column is null.
  /// Used only to explain a read that already failed (<see cref="Perspectives.MappedDocumentReadFailure"/>).
  /// </summary>
  internal static Task<string?> ReadDocumentTextAsync(
      DbContext context, string qualifiedTable, string column, Guid id, string livePredicate, CancellationToken cancellationToken) =>
    _withCommandAsync(context, $"SELECT {PgIdentifier.Quote(column)}::text FROM {qualifiedTable} WHERE id = @id{livePredicate}", id,
      async command => await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string,
      cancellationToken);

  /// <summary>
  /// The parameter a conditional write binds its expected version to. <c>xmin</c> is an <c>xid</c>; the
  /// version stored its unsigned value.
  /// </summary>
  internal static NpgsqlParameter ExpectedVersionParameter(string name, PerspectiveRowVersion expected) =>
    PerspectiveRowVersionCommands.ExpectedVersionParameter(name, expected);

  private static async Task<T> _withCommandAsync<T>(
      DbContext context, string sql, Guid id, Func<DbCommand, Task<T>> body, CancellationToken cancellationToken) {
    var connection = context.Database.GetDbConnection();
    var openedHere = connection.State != System.Data.ConnectionState.Open;
    if (openedHere) {
      await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    }
    // The result is returned after the try: a return inside a try whose finally awaits leaves a
    // compiler-emitted sequence point no test can reach.
    T result;
    try {
      await using var command = connection.CreateWhizbangCommand();
      command.CommandText = sql;
      command.Transaction = context.Database.CurrentTransaction?.GetDbTransaction();
      command.Parameters.Add(new NpgsqlParameter(nameof(id), id));
      result = await body(command).ConfigureAwait(false);
    } finally {
      if (openedHere) {
        await connection.CloseAsync().ConfigureAwait(false);
      }
    }
    return result;
  }
}
