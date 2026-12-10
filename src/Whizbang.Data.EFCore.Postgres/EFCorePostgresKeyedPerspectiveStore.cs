// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Collective;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The EF Core Postgres store of a keyed perspective (#3013): one stream's many rows, each keyed by the stream
/// (<c>id</c>) and the row-key columns, which together are the table's primary key.
/// </summary>
/// <remarks>
/// <para>
/// A row is written by one atomic <c>INSERT ... ON CONFLICT (id, &lt;key columns&gt;) DO UPDATE</c>, its document and
/// columns prepared by the upsert strategy exactly as an ordinary perspective row's are (the persistence profile, the
/// apply hooks' timestamps, a strongly typed id's stored form). A new row takes the scope it is written with; an
/// existing row keeps its own.
/// </para>
/// <para>
/// A many-row change is one statement limited to the stream: <c>UPDATE ... WHERE id = @stream AND (&lt;predicate&gt;)</c>
/// or <c>DELETE ... WHERE id = @stream AND (&lt;predicate&gt;)</c>. The predicate and the setters are compiled by the
/// collective machinery, so they follow the rules a collective spec does, and a predicate on a key part reads its column.
/// </para>
/// <para>
/// The generator registers one per keyed model (<c>IKeyedPerspectiveStore&lt;TModel&gt;</c>), with its table and its
/// key columns in <c>[RowKey]</c> order.
/// </para>
/// </remarks>
/// <typeparam name="TModel">The row model.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs</tests>
[SuppressMessage("AOT", "IL2026:RequiresUnreferencedCode", Justification = "EF Core data layer inherently uses reflection for query translation")]
[SuppressMessage("AOT", "IL2060:MakeGenericMethod can break functionality when AOT compiling", Justification = "EF Core data layer inherently uses reflection for query translation")]
[SuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "EF Core data layer inherently uses reflection for query translation")]
[SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only the table and column names the generator registered are interpolated, each quoted; every value is a parameter.")]
public sealed class EFCorePostgresKeyedPerspectiveStore<TModel> : IKeyedPerspectiveStore<TModel> where TModel : class {
  private static readonly Expression<Func<PerspectiveRow<TModel>, TModel>> _dataOf = row => row.Data;
  private static readonly System.Reflection.MethodInfo _efProperty = typeof(EF).GetMethod(nameof(EF.Property))!;

  private readonly DbContext _context;
  private readonly string _tableName;
  private readonly string[] _keyColumns;
  private readonly Type[] _keyTypes;
  private readonly Func<object, object>?[] _toColumn;
  private readonly BaseUpsertStrategy _upsertStrategy;

  /// <summary>Creates the store over the model's table and key columns.</summary>
  /// <param name="context">The context that maps <c>PerspectiveRow&lt;TModel&gt;</c> to the table.</param>
  /// <param name="tableName">The table (the model's store), unqualified.</param>
  /// <param name="keyColumns">The row-key columns, in <c>[RowKey]</c> order.</param>
  /// <param name="upsertStrategy">
  /// Prepares a row's document and columns: the given strategy when it is a <see cref="BaseUpsertStrategy"/>, as every
  /// strategy the framework ships is, otherwise the Postgres one.
  /// </param>
  /// <param name="keyTypes">
  /// The row-key parts' CLR types, in <c>[RowKey]</c> order, which the rows are ordered by; null to order by the columns as
  /// they are (a part the model maps through a conversion, an enumeration or a strongly typed id, needs its type).
  /// </param>
  /// <param name="keyToColumn">
  /// For each part, how its value becomes the value its column holds (an enumeration's number, a strongly typed id's
  /// <c>Value</c>), or null for a part stored as it is; null for every part stored as it is.
  /// </param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:New_RefusesWhatItCannotWriteWithAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveKeyTypesIntegrationTests.cs</tests>
  public EFCorePostgresKeyedPerspectiveStore(
      DbContext context, string tableName, IReadOnlyList<string> keyColumns, IDbUpsertStrategy? upsertStrategy = null,
      IReadOnlyList<Type>? keyTypes = null, IReadOnlyList<Func<object, object>?>? keyToColumn = null) {
    ArgumentNullException.ThrowIfNull(context);
    ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
    ArgumentNullException.ThrowIfNull(keyColumns);
    if (keyColumns.Count == 0) {
      throw new ArgumentException("A keyed perspective's table has at least one row-key column.", nameof(keyColumns));
    }
    _context = context;
    _tableName = tableName;
    _keyColumns = [.. keyColumns];
    if ((keyTypes is not null && keyTypes.Count != keyColumns.Count) || (keyToColumn is not null && keyToColumn.Count != keyColumns.Count)) {
      throw new ArgumentException("A keyed perspective's key types and conversions name one entry per row-key column.", nameof(keyColumns));
    }
    _keyTypes = keyTypes is null ? [.. keyColumns.Select(static _ => typeof(object))] : [.. keyTypes];
    _toColumn = keyToColumn is null ? new Func<object, object>?[keyColumns.Count] : [.. keyToColumn];
    // Every strategy the framework ships is a BaseUpsertStrategy; its preparation is the one an ordinary row is written from.
    _upsertStrategy = upsertStrategy as BaseUpsertStrategy ?? new PostgresUpsertStrategy();
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:TheTypedLookups_ReadByStreamAndByFullKeyAsync</tests>
  public async Task<TModel?> GetAsync(Guid streamId, KeyedRowKey key, CancellationToken cancellationToken = default) =>
    (await _readRowAsync(streamId, key, cancellationToken).ConfigureAwait(false)) is { } row
      ? PerspectiveDataCoalescer.CoalescedData(row)
      : null;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveRebuildIntegrationTests.cs:ReadForApplyAsync_ReturnsTheRowAndTheEventThatLastChangedItAsync</tests>
  public async Task<KeyedStoredRow<TModel>?> ReadForApplyAsync(Guid streamId, KeyedRowKey key, CancellationToken cancellationToken = default) =>
    (await _readRowAsync(streamId, key, cancellationToken).ConfigureAwait(false)) is { } row
      ? new KeyedStoredRow<TModel>(PerspectiveDataCoalescer.CoalescedData(row)!, row.Metadata)
      : null;

  private async Task<PerspectiveRow<TModel>?> _readRowAsync(Guid streamId, KeyedRowKey key, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(key);
    if (key.Count != _keyColumns.Length) {
      throw new ArgumentException(
        $"{TypeNameFormatter.ForLog(typeof(TModel))} is keyed by {_keyColumns.Length} part(s), not {key.Count}.", nameof(key));
    }
    Expression<Func<PerspectiveRow<TModel>, bool>> ofStream = row => row.Id == streamId;
    var body = ofStream.Body;
    for (var i = 0; i < _keyColumns.Length; i++) {
      // EF.Property<TPart>(row, "column") == holder.Value: the column, compared with a parameter of the part's type.
      var partType = key[i].GetType();
      var column = Expression.Call(_efProperty.MakeGenericMethod(partType), ofStream.Parameters[0], Expression.Constant(_keyColumns[i]));
      var value = Expression.Convert(
        Expression.Property(Expression.Constant(new KeyPart(key[i])), nameof(KeyPart.Value)), partType);
      body = Expression.AndAlso(body, Expression.Equal(column, value));
    }
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    return await _rows()
      .Where(Expression.Lambda<Func<PerspectiveRow<TModel>, bool>>(body, ofStream.Parameters))
      .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:TheTypedLookups_ReadByStreamAndByFullKeyAsync</tests>
  public async Task<IReadOnlyList<TModel>> ListAsync(Guid streamId, CancellationToken cancellationToken = default) {
    var rows = _rows().Where(row => row.Id == streamId);
    for (var i = 0; i < _keyColumns.Length; i++) {
      // Queryable.OrderBy / ThenBy over EF.Property<TPart>(row, "column"): typed, so a converted part orders by its column.
      var row = Expression.Parameter(typeof(PerspectiveRow<TModel>), "row");
      var key = Expression.Lambda(
        Expression.Call(_efProperty.MakeGenericMethod(_keyTypes[i]), row, Expression.Constant(_keyColumns[i])), row);
      rows = rows.Provider.CreateQuery<PerspectiveRow<TModel>>(Expression.Call(
        typeof(Queryable), i == 0 ? nameof(Queryable.OrderBy) : nameof(Queryable.ThenBy),
        [typeof(PerspectiveRow<TModel>), _keyTypes[i]], rows.Expression, Expression.Quote(key)));
    }
    return await _readAsync(rows, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:ARouteOneEvent_CreatesThenUpdatesExactlyOneRowAsync</tests>
  public async Task UpsertAsync(KeyedRowWrite<TModel> row, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(row);
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    var columns = new Dictionary<string, object?>(StringComparer.Ordinal);
    for (var i = 0; i < _keyColumns.Length; i++) {
      columns[_keyColumns[i]] = _toColumn[i] is { } toColumn ? toColumn(row.Key[i]) : row.Key[i];
    }
    var prepared = _upsertStrategy.PreparePendingWrite(_context, new BaseUpsertStrategy.UpsertRowArgs<TModel>(
        _tableName, row.StreamId, row.Model, row.Metadata, row.Scope, columns, ForceUpdateScope: false, PerspectiveRowVersion.Unchecked))
      ?? throw new InvalidOperationException(
        $"Keyed perspective rows of {TypeNameFormatter.ForLog(typeof(TModel))} are written with the PostgreSQL atomic upsert, which could not prepare this row " +
        "(a provider other than Npgsql, or a model the persistence profile cannot serialize).");
    var values = prepared.Row!;
    var table = prepared.Table;

    var columnList = new StringBuilder();
    var valueList = new StringBuilder();
    var conflict = new StringBuilder("id");
    for (var i = 0; i < values.PhysicalValues.Count; i++) {
      var quoted = PgIdentifier.QuoteFolded(values.PhysicalValues[i].Column);
      columnList.Append(", ").Append(quoted);
      valueList.Append(", @pf_").Append(i);
    }
    foreach (var column in _keyColumns) {
      conflict.Append(", ").Append(PgIdentifier.QuoteFolded(column));
    }
    var hasExpiry = values.ExpiresAt.HasValue;
    var sql = $"""
      INSERT INTO {table} (id, data, metadata, scope, created_at, updated_at, sys_created_at, sys_updated_at, version{(hasExpiry ? ", expires_at" : "")}{columnList})
      VALUES (@id, @data::jsonb, @metadata::jsonb, @scope::jsonb, @wb_created, @wb_updated, @wb_now, @wb_now, 1{(hasExpiry ? ", @wb_expires" : "")}{valueList})
      ON CONFLICT ({conflict}) DO UPDATE SET
        data = EXCLUDED.data,
        metadata = EXCLUDED.metadata,
        updated_at = CASE WHEN @wb_suppressactivity THEN {table}.updated_at ELSE EXCLUDED.updated_at END,
        sys_updated_at = EXCLUDED.sys_updated_at,{(hasExpiry ? " expires_at = EXCLUDED.expires_at," : "")}
        version = {table}.version + @wb_versionbump
      WHERE {PerspectiveRowVersionCommands.OrderingGuard(table, "EXCLUDED.metadata", isVersionedTarget: false)}
      """;
    var parameters = new List<NpgsqlParameter> {
      new("id", row.StreamId),
      new("data", values.Data),
      new("metadata", values.Metadata),
      new("scope", values.Scope),
      new("wb_created", values.CreatedAt),
      new("wb_updated", values.UpdatedAt),
      new("wb_now", DateTime.UtcNow),
      new("wb_suppressactivity", values.SuppressActivity),
      new("wb_versionbump", values.BumpVersion ? 1 : 0),
    };
    if (hasExpiry) {
      parameters.Add(new NpgsqlParameter("wb_expires", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = values.ExpiresAt!.Value });
    }
    for (var i = 0; i < values.PhysicalValues.Count; i++) {
      parameters.Add(PerspectiveWriteSql.PhysicalParameter("pf_" + i, values.PhysicalValues[i]));
    }
    await _executeAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:ARouteManyUpdate_ChangesTheMatchingRowsOfItsStreamOnlyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:ARouteManyDelete_RemovesTheMatchingRowsOfItsStreamOnlyAsync</tests>
  public async Task<int> ApplyChangeAsync(
      Guid streamId, RowsChange<TModel> change, PerspectiveMetadata metadata, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(change);
    ArgumentNullException.ThrowIfNull(metadata);
    var (table, schema) = PerspectiveRowTable.Resolve(
      _context.Model, typeof(PerspectiveRow<TModel>), TypeNameFormatter.SimpleName(typeof(TModel)),
      "the keyed perspective's model is not registered in this DbContext.");
    var qualified = PgIdentifier.Qualify(schema, table);
    var where = CollectivePredicateSqlCompiler<TModel>.Compile(_overRow(change.Where), parameterPrefix: "where", outerTableName: table);
    var parameters = new List<NpgsqlParameter> {
      new("wb_stream", streamId),
      new("wb_event", NpgsqlTypes.NpgsqlDbType.Text) { Value = metadata.EventId },
      new("wb_sequence", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = metadata.CommitSequence is { } sequence ? sequence : DBNull.Value },
    };
    // A predicate's value of a converted key part (a strongly typed id) binds as the scalar its column holds.
    parameters.AddRange(where.Parameters.Select(p => new NpgsqlParameter(p.Key, _asColumnValue(p.Value) ?? DBNull.Value)));
    // A row that already records this event, or a later one by commit sequence, is not changed again: a batch replayed
    // after a crash finds the rows its change reached recording it (the idempotency filter ordinary rows are read with).
    var notYet = $"""
      NOT (COALESCE({qualified}.metadata->>'EventId' = @wb_event, false)
        OR COALESCE(({qualified}.metadata->>'CommitSequence')::bigint >= @wb_sequence, false))
      """;

    string sql;
    if (change.Kind == RowsChangeKind.Delete) {
      sql = $"DELETE FROM {qualified} WHERE id = @wb_stream AND ({where.SqlFragment}) AND {notYet}";
    } else {
      await Perspectives.StrongIdDocumentTarget.ResolveAsync(_context, cancellationToken).ConfigureAwait(false);
      IReadOnlyList<CollectiveSettersRewriter.CollectiveSetterAssignment> assignments;
      using (Perspectives.StrongIdDocumentTarget.Of(_context, schema)) {
        assignments = CollectiveSettersRewriter.CollectAssignments(change.Setters!);
      }
      var (setList, setParameters) = EFCoreCollectiveAdapter<TModel>.CompileSetList([.. assignments]);
      parameters.AddRange(setParameters.Select(static p => new NpgsqlParameter(p.Key, p.Value)));
      parameters.Add(new NpgsqlParameter("wb_metadata", _serialize(metadata)));
      parameters.Add(new NpgsqlParameter("wb_updated", metadata.Timestamp));
      parameters.Add(new NpgsqlParameter("wb_now", DateTime.UtcNow));
      sql = $"""
        UPDATE {qualified} SET {setList},
          metadata = @wb_metadata::jsonb, updated_at = @wb_updated, sys_updated_at = @wb_now, version = {qualified}.version + 1
        WHERE id = @wb_stream AND ({where.SqlFragment}) AND {notYet}
        """;
    }
    return await _executeAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveRebuildIntegrationTests.cs:RebuildingOneStream_ReproducesTheLiveRows_AndLeavesOtherStreamsAloneAsync</tests>
  public async Task<int> DeleteStreamAsync(Guid streamId, CancellationToken cancellationToken = default) {
    var (table, schema) = PerspectiveRowTable.Resolve(
      _context.Model, typeof(PerspectiveRow<TModel>), TypeNameFormatter.SimpleName(typeof(TModel)),
      "the keyed perspective's model is not registered in this DbContext.");
    return await _executeAsync(
      $"DELETE FROM {PgIdentifier.Qualify(schema, table)} WHERE id = @wb_stream", [new NpgsqlParameter("wb_stream", streamId)],
      cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <remarks>
  /// The fences are the ones an ordinary row write carries in its statement (#2556, #2788), taken once for the batch at
  /// its start: the stream's partition held at its claimed epoch (<see cref="PartitionOwnershipLostException"/> when it
  /// moved on) and, for a strict perspective, its cursor held at the generation in scope
  /// (<see cref="PerspectiveCursorMovedException"/> when it moved on). Both are held until the transaction commits.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:OneRowThenManyRowThenOneRow_InOneBatch_ApplyInStreamOrderAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:ABatchThatFails_WritesNoneOfItsRowsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveRebuildIntegrationTests.cs:ABatchUnderAMovedCursor_WritesNothingAsync</tests>
  public async Task RunInTransactionAsync(Guid streamId, Func<CancellationToken, Task> work, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(work);
    if (_context.Database.CurrentTransaction is not null) {
      await _fencedAsync(streamId, work, cancellationToken).ConfigureAwait(false);
      return;
    }
    await _context.Database.CreateExecutionStrategy().ExecuteAsync(async ct => {
      await using var transaction = await _context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
      await _fencedAsync(streamId, work, ct).ConfigureAwait(false);
      await transaction.CommitAsync(ct).ConfigureAwait(false);
    }, cancellationToken).ConfigureAwait(false);
  }

  private async Task _fencedAsync(Guid streamId, Func<CancellationToken, Task> work, CancellationToken cancellationToken) {
    await EFCorePerspectiveWriteFence.HoldAsync(_context, streamId, cancellationToken).ConfigureAwait(false);
    await EFCorePerspectiveWriteFence.HoldCursorAsync(_context, streamId, cancellationToken).ConfigureAwait(false);
    await work(cancellationToken).ConfigureAwait(false);
  }

  // The model predicate as a predicate over the row, which the collective compiler reads (row.Data.X).
  private static Expression<Func<PerspectiveRow<TModel>, bool>> _overRow(Expression<Func<TModel, bool>> predicate) {
    var body = new ParameterSwap(predicate.Parameters[0], _dataOf.Body).Visit(predicate.Body);
    return Expression.Lambda<Func<PerspectiveRow<TModel>, bool>>(body, _dataOf.Parameters);
  }

  private object? _asColumnValue(object? value) {
    if (value is null) {
      return null;
    }
    var index = Array.IndexOf(_keyTypes, value.GetType());
    return index >= 0 && _toColumn[index] is { } toColumn ? toColumn(value) : value;
  }

  private static string _serialize(PerspectiveMetadata metadata) =>
    System.Text.Json.JsonSerializer.Serialize(
      metadata,
      Perspectives.PerspectiveDocumentSerialization.Options.GetTypeInfo(typeof(PerspectiveMetadata)));

  private IQueryable<PerspectiveRow<TModel>> _rows() => _context.Set<PerspectiveRow<TModel>>().AsNoTracking();

  private async Task<List<TModel>> _readAsync(IQueryable<PerspectiveRow<TModel>> query, CancellationToken cancellationToken) {
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    var rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
    return [.. rows.Select(static row => PerspectiveDataCoalescer.CoalescedData(row)!)];
  }

  private async Task<int> _executeAsync(string sql, IEnumerable<NpgsqlParameter> parameters, CancellationToken cancellationToken) =>
    await _context.Database.ExecuteSqlRawAsync(sql, [.. parameters], cancellationToken).ConfigureAwait(false);

  // A key part read through a member, so EF Core binds it as a parameter rather than inlining a literal.
  private sealed class KeyPart(object value) {
    public object Value { get; } = value;
  }

  private sealed class ParameterSwap(ParameterExpression from, Expression to) : ExpressionVisitor {
    protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
  }
}
