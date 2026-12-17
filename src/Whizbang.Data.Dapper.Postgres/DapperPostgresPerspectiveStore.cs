// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// Dapper/Npgsql implementation of <see cref="IPerspectiveStore{TModel}"/> for PostgreSQL.
/// Uses raw SQL with INSERT ON CONFLICT for atomic upserts.
/// Scope is set only on INSERT by default; excluded from UPDATE unless forceUpdateScope is true.
/// </summary>
/// <typeparam name="TModel">The read model type stored in the perspective</typeparam>
/// <docs>fundamentals/perspectives/perspectives</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperPostgresPerspectiveStoreTests.cs</tests>
public sealed class DapperPostgresPerspectiveStore<TModel>(
    string connectionString,
    string tableName,
    JsonSerializerOptions jsonOptions) : IPerspectiveStore<TModel>
    where TModel : class {

  /// <summary>
  /// The table this statement uses: the store's own, or the shadow table a blue-green rebuild redirected it to in
  /// this flow (see <see cref="PerspectiveTableRedirect"/>).
  /// </summary>
  private string _table => PerspectiveTableRedirect.Resolve(_store);

  // The read model's store (#2773): the table name given is the read model's, whose contract view refuses writes.
  private readonly string _store = PerspectiveStoreNames.Of(tableName);

  /// <inheritdoc/>
  /// <remarks>
  /// A <see cref="FieldStorageMode.Split"/> model's promoted fields live only in their columns, so they are
  /// selected with the document and copied into the model by its generated
  /// <see cref="SplitPhysicalFieldMap{TModel}"/>. Without them the model the next event is applied to would
  /// carry their defaults, and the write that follows would store those over the columns (issue #977).
  /// </remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSplitPhysicalFieldReloadTests.cs</tests>
  public async Task<TModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) {
    SplitPhysicalFieldRegistry.TryGet<TModel>(out var split);
    // Validated before anything is opened: a column name goes into the statement text.
    await using var conn = new NpgsqlConnection(connectionString);
    var physicalSelect = string.Concat((split?.Columns ?? []).Select(c => $", {_selectColumn(c, conn.Database, tableName)}"));
    await conn.OpenAsync(cancellationToken);
    // #3063: a read by stream reads the stream's live record.
    var live = PerspectiveLifeKeys.LivePredicate(await PerspectiveLifeKeys.ShapeAsync(conn, null, _table, cancellationToken));

    var sql = $"SELECT data{physicalSelect} FROM {_table} WHERE id = @p_id{live}";
    await using var cmd = new WhizbangNpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("p_id", streamId);

    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) {
      return null;
    }

    var json = reader.GetString(0);
    // #2918: the keys a protected model's sealed members name are cached before the synchronous converter reads them.
    await Whizbang.Core.DataProtection.ProtectedDocuments.PrefetchStoredKeysAsync(typeof(TModel), json, cancellationToken);
    var typeInfo = jsonOptions.GetTypeInfo(typeof(TModel));
    var model = (TModel?)JsonSerializer.Deserialize(json, typeInfo);
    return model is null || split is null
      ? model
      : split.Hydrate(model, new NpgsqlPhysicalColumnReader(reader, split.Columns, jsonOptions));
  }

  /// <summary>
  /// A promoted column as it is selected. A vector is read as its components, the form the model holds; it is
  /// written as text the column's type parses, so reading it back needs the cast.
  /// </summary>
  /// <remarks>
  /// A shared vector (#2629), or one turned off whose rows are still being given their vectors back (#2631), is read from
  /// the row or else the vector table its reference names, the live table's.
  /// </remarks>
  private static string _selectColumn(SplitPhysicalColumn column, string database, string liveTable) {
    if (!_isPlainIdentifier(column.Name)) {
      throw new InvalidOperationException($"'{column.Name}' is not a plain column name.");
    }
    return column.IsVector ? SharedVectorColumns.SelectVector(column, database, liveTable) : PgIdentifier.QuoteFolded(column.Name);
  }

  /// <inheritdoc/>
  /// <remarks>
  /// Implemented rather than left to the interface default, which reports
  /// <see cref="PerspectiveApplyRead.Unchecked"/> and reads nothing. A store that reports unchecked is
  /// telling the runner not to condition its write on anything, and a per-stream apply computed from a
  /// stale read could then overwrite a concurrent collective write here while the same apply was
  /// refused under Entity Framework.
  /// </remarks>
  public async Task<PerspectiveApplyRead> ReadForApplyAsync(
      Guid streamId, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    var live = PerspectiveLifeKeys.LivePredicate(await PerspectiveLifeKeys.ShapeAsync(conn, null, _table, cancellationToken));
    await using var cmd = new WhizbangNpgsqlCommand(PerspectiveRowVersionCommands.ReadForApplySql(_table) + live, conn);
    cmd.Parameters.AddWithValue("id", streamId);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    return await PerspectiveRowVersionCommands.ReadApplyAsync(reader, cancellationToken);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSoftDeleteStoreTests.cs:LifeWrites_MoveTheRecordBetweenLives_AndAReadByStreamReadsTheLiveOneAsync</tests>
  public async Task<PerspectiveStoredLife<TModel>?> ReadLatestDeletedLifeAsync(Guid streamId, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    if (await PerspectiveLifeSql.ReadLatestDeletedAsync(conn, null, _table, streamId, cancellationToken) is not { } read) {
      // #3063: a stream whose deleted records were all archived apart from it continues its most recent archived one.
      var archived = await PerspectiveLifeSql.ReadArchivedAsync<TModel>(
      conn, null, _store, streamId, jsonOptions, c => _selectColumn(c, conn.Database, tableName), latestOnly: true, cancellationToken);
      return archived is [var (life, lifeRead)]
        ? new PerspectiveStoredLife<TModel>(life.DeletedId, life.DeletedAt, life.Model, lifeRead)
        : null;
    }
    await Whizbang.Core.DataProtection.ProtectedDocuments.PrefetchStoredKeysAsync(typeof(TModel), read.Data, cancellationToken);
    var model = (TModel)JsonSerializer.Deserialize(read.Data, jsonOptions.GetTypeInfo(typeof(TModel)))!;
    return new PerspectiveStoredLife<TModel>(read.DeletedId, read.DeletedAt, model, read.Read);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSoftDeleteStoreTests.cs:ANewLife_IsInsertedBesideTheDeletedRecord_AndRemoveAndPurgeTakeTheLivesAsync</tests>
  public async Task RemoveDeletedLivesAsync(Guid streamId, IReadOnlyCollection<Guid>? deletedIds, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    await PerspectiveLifeSql.RemoveDeletedAsync(conn, null, _table, streamId, deletedIds, cancellationToken);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperSoftDeleteStoreTests.cs:DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync</tests>
  public async Task<IReadOnlySet<Guid>?> DeletedAmongAsync(IReadOnlyCollection<Guid> streamIds, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    return await PerspectiveLifeSql.DeletedAmongAsync(conn, null, _table, _store, streamIds, cancellationToken);
  }

  /// <inheritdoc/>
  /// <remarks>Read from the archive of the store's own table, whichever table a rebuild redirects this flow to.</remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:ReadArchivedLives_ReadsTheStreamsArchivedRecords_NewestDeletionFirstAsync</tests>
  public async Task<IReadOnlyList<PerspectiveArchivedLife<TModel>>> ReadArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    var archived = await PerspectiveLifeSql.ReadArchivedAsync<TModel>(
      conn, null, _store, streamId, jsonOptions, c => _selectColumn(c, conn.Database, tableName), latestOnly: false, cancellationToken);
    return [.. archived.Select(static a => a.Life)];
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:ArchivedLivesAmong_NamesTheArchivedDeletingEvents_AndRemoveTakesThemAllAsync</tests>
  public async Task<IReadOnlySet<Guid>> ArchivedLivesAmongAsync(
      Guid streamId, IReadOnlyCollection<Guid> deletedIds, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    return await PerspectiveLifeSql.ArchivedAmongAsync(conn, null, _store, streamId, deletedIds, cancellationToken);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:ArchivedLivesAmong_NamesTheArchivedDeletingEvents_AndRemoveTakesThemAllAsync</tests>
  public async Task RemoveArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);
    await PerspectiveLifeSql.RemoveArchivedAsync(conn, null, _store, streamId, cancellationToken);
  }

  /// <inheritdoc/>
  public Task UpsertAsync(Guid streamId, TModel model, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, new PerspectiveScope(), false, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertAsync(Guid streamId, TModel model, PerspectiveScope scope, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope, false, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertAsync(Guid streamId, TModel model, PerspectiveScope scope, bool forceUpdateScope, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope, forceUpdateScope, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  /// <remarks>
  /// Implemented EXPLICITLY rather than left to the interface default. The default body drops
  /// <paramref name="metadata"/> and delegates to the metadata-less overload, so a store that
  /// does not override it silently writes an empty metadata object on every row — losing the
  /// event type, id, correlation, causation, commit sequence, and the event timestamp that
  /// business time is derived from. Default interface methods are not virtual dispatch; the
  /// omission produces no compiler error and no runtime failure.
  /// </remarks>
  public Task UpsertAsync(
      Guid streamId, TModel model, PerspectiveScope scope, bool forceUpdateScope,
      PerspectiveMetadata metadata, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope, forceUpdateScope, metadata, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  /// <remarks>
  /// The checked write. Implemented rather than left to the interface default, whose body drops the
  /// version and writes unconditionally -- which is the overwrite this exists to refuse.
  /// </remarks>
  public Task UpsertAsync(
      Guid streamId, TModel model, PerspectiveScope scope, bool forceUpdateScope,
      PerspectiveMetadata metadata, PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope, forceUpdateScope, metadata, expectedVersion, cancellationToken);

  /// <inheritdoc/>
  /// <remarks>The checked write, reporting whether it landed: false when the ordering guard refused it (#1342).</remarks>
  public Task<bool> TryUpsertAsync(
      Guid streamId, TModel model, PerspectiveScope scope, bool forceUpdateScope,
      PerspectiveMetadata metadata, PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope, forceUpdateScope, metadata, expectedVersion, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId, TModel model, IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope = null, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope ?? new PerspectiveScope(), false, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken, physicalFieldValues);

  /// <inheritdoc/>
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId, TModel model, IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope, bool forceUpdateScope, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope ?? new PerspectiveScope(), forceUpdateScope, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken, physicalFieldValues);

  /// <inheritdoc/>
  /// <remarks>Implemented explicitly for the same reason as the metadata overload without physical fields:
  /// the interface default drops <paramref name="metadata"/>.</remarks>
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId, TModel model, IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope, bool forceUpdateScope, PerspectiveMetadata metadata, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope ?? new PerspectiveScope(), forceUpdateScope, metadata,
      PerspectiveRowVersion.Unchecked, cancellationToken, physicalFieldValues);

  /// <inheritdoc/>
  /// <remarks>The checked write's physical-fields twin: the same guard, with the physical columns in the same statement.</remarks>
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId, TModel model, IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope, bool forceUpdateScope, PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope ?? new PerspectiveScope(), forceUpdateScope, metadata,
      expectedVersion, cancellationToken, physicalFieldValues);

  /// <inheritdoc/>
  /// <remarks>The physical-fields twin of the reporting checked write.</remarks>
  public Task<bool> TryUpsertWithPhysicalFieldsAsync(
      Guid streamId, TModel model, IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope, bool forceUpdateScope, PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion, CancellationToken cancellationToken = default) =>
    _upsertCoreAsync(streamId, model, scope ?? new PerspectiveScope(), forceUpdateScope, metadata,
      expectedVersion, cancellationToken, physicalFieldValues);

  /// <inheritdoc/>
  public async Task<TModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    await GetByStreamIdAsync(_convertPartitionKeyToGuid(partitionKey), cancellationToken);

  /// <inheritdoc/>
  public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, TModel model, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    _upsertCoreAsync(_convertPartitionKeyToGuid(partitionKey), model, new PerspectiveScope(), false, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, TModel model, PerspectiveScope scope, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    _upsertCoreAsync(_convertPartitionKeyToGuid(partitionKey), model, scope, false, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, TModel model, PerspectiveScope scope, bool forceUpdateScope, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    _upsertCoreAsync(_convertPartitionKeyToGuid(partitionKey), model, scope, forceUpdateScope, metadata: null, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  public Task FlushAsync(CancellationToken cancellationToken = default) =>
    Task.CompletedTask; // Dapper commits immediately, no pending changes

  /// <inheritdoc/>
  /// <remarks>#3063: the stream's deleted records archived apart from it go in the same statement, under the same hold; so do
  /// its collective stamps (#3028).</remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:APurge_RemovesTheArchivedRecords_AndUnderAStaleFenceRemovesNothingAsync</tests>
  public async Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);

    // #2788: a strict perspective's purge lands only while its cursor holds the generation the worker read.
    var fence = PerspectiveCursorFences.For(streamId);
    var hold = fence is null ? null : _hold("@p_id");
    // #3028 (D15, H48): the record's collective stamps and absences go with it; a stale fence fails the whole statement.
    var sql = "WITH wb_archived AS (" + PerspectiveLifeSql.PurgeArchivedSql(_store, "@p_id", "@p_store", hold) + "), "
      + CollectivePurgeSql.Ctes(schema: null, "= @p_id") + " "
      + $"DELETE FROM {_table} WHERE id = @p_id" + (hold is null ? "" : " AND " + hold);
    await using var cmd = new WhizbangNpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("p_id", streamId);
    cmd.Parameters.Add(CollectivePurgeSql.ModelParameter(Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(TModel))));
    cmd.Parameters.Add(new NpgsqlParameter("p_store", NpgsqlDbType.Text) { Value = PerspectiveLifeSql.ArchiveKeyOf(_store) });
    await _executeFencedAsync(cmd, streamId, fence, cancellationToken);
  }

  /// <summary>#2788: an upsert's id expression and update predicate under the fence in scope, or the plain ones.</summary>
  private static (string Id, string UpdatePredicate) _fencedRowSql(PerspectiveCursorFence? fence) =>
    fence is null
      ? ("@p_id", "")
      : (PerspectiveCursorFenceSql.HeldId("", "@p_id", "@p_cn", "@p_cg", "@p_ch"), " AND " + _hold("@p_id"));

  /// <summary>#2788: the cursor hold of a row write, by the search path the table is named by.</summary>
  private static string _hold(string id) => PerspectiveCursorFenceSql.Hold("", id, "@p_cn", "@p_cg", "@p_ch");

  /// <summary>
  /// #2788: runs a row write with its cursor fence bound, when one is in scope; a write the fence stopped throws
  /// <see cref="PerspectiveCursorMovedException"/>, and the worker redoes the stream. Returns the rows affected.
  /// </summary>
  private static async Task<int> _executeFencedAsync(
      NpgsqlCommand cmd, Guid streamId, PerspectiveCursorFence? fence, CancellationToken cancellationToken) {
    if (fence is not { } held) {
      return await _executeAsync(cmd, cancellationToken);
    }
    cmd.Parameters.Add(PerspectiveCursorFenceSql.PerspectiveParameter("p_cn", held));
    cmd.Parameters.Add(PerspectiveCursorFenceSql.GenerationParameter("p_cg", held));
    cmd.Parameters.Add(PerspectiveCursorFenceSql.HolderParameter("p_ch", held));
    try {
      return await _executeAsync(cmd, cancellationToken);
    } catch (PostgresException ex) when (PerspectiveCursorFenceSql.IsMoved(ex)) {
      throw new PerspectiveCursorMovedException(streamId, held.PerspectiveName, ex);
    }
  }

  // The ordering guard, and, for a replay write that consults its row's change point (#3028 I3), the clause that lets it
  // lower the recorded position to a frontier at or above that point.
  private string _guard(string incoming, bool ordersOnEventId, string? historyPerspective) {
    var ordering = PerspectiveRowVersionCommands.OrderingGuard(_table, incoming, ordersOnEventId);
    return historyPerspective is null
      ? ordering
      : $"({ordering}) OR " + PerspectiveRowVersionCommands.HistoryChangeGuard("", "@p_id", "@p_hcp", incoming, ordersOnEventId);
  }


  private static void _bindHistoryChange(NpgsqlCommand cmd, string? historyPerspective) {
    if (historyPerspective is not null) {
      cmd.Parameters.Add(new NpgsqlParameter("p_hcp", NpgsqlDbType.Text) { Value = historyPerspective });
    }
  }

  // The rows a statement affected: its own count, or, for one that writes decisions too (#3028 I3), the count it selects.
  private static async Task<int> _executeAsync(NpgsqlCommand cmd, CancellationToken cancellationToken) =>
    CollectiveDecisionSql.IsBound(cmd) || CollectiveAbsenceSql.IsBound(cmd)
      ? (int)(await cmd.ExecuteScalarAsync(cancellationToken))!
      : await cmd.ExecuteNonQueryAsync(cancellationToken);

  /// <summary>
  /// The row write, with the decisions a rewind made again on the row (#3028 I3) and the absence it records (A.7) when it
  /// carries them: written in the row's own statement, only when the row write lands. A replay that leaves the record
  /// deleted writes the decisions made on it with that record, on its own life (H43).
  /// </summary>
  private (string Sql, CollectiveRowDecisionSet? Decisions, CollectiveRowAbsenceChange? Absence) _withDecisions(
      string sql, Guid id, PerspectiveLifeKeyShape shape) {
    var absence = CollectiveRowAbsences.For(id);
    if (CollectiveRowDecisions.For(id) is not { } decisions) {
      return (absence is null ? sql : CollectiveAbsenceSql.Wrap(sql, schema: null), null, absence);
    }
    var lives = CollectiveApplyStamping.For(schema: null, shape != PerspectiveLifeKeyShape.NoLives, _table).LifeExpression;
    return (CollectiveDecisionSql.Wrap(sql, schema: null, lives, "p_id", recordsAbsence: absence is not null), decisions, absence);
  }

  /// <inheritdoc/>
  public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    PurgeAsync(_convertPartitionKeyToGuid(partitionKey), cancellationToken);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The single implementation behind the perspective-store interface's upsert overload matrix: the row identity and model, the scope decision, the incoming metadata, the expected version and the physical columns. Every overload supplies some subset, so the parameters already are the write; a request type would exist only to be unpacked on the first line.")]
  private async Task<bool> _upsertCoreAsync(
      Guid id, TModel model, PerspectiveScope scope, bool forceUpdateScope,
      PerspectiveMetadata? metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken,
      IDictionary<string, object?>? physicalFieldValues = null) {
    // #3179: a write given no physical values writes the row the model's runner writes, promoted columns filled.
    if (physicalFieldValues is null) {
      (model, var rowValues) = PerspectiveRowForms.RowOf(model);
      physicalFieldValues = rowValues;
    }
    // Validated before anything is opened: a column name goes into the statement text.
    var physical = _physicalColumns(physicalFieldValues, jsonOptions);
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync(cancellationToken);

    var dataTypeInfo = jsonOptions.GetTypeInfo(typeof(TModel));
    var scopeTypeInfo = jsonOptions.GetTypeInfo(typeof(PerspectiveScope));

    // Per-event apply hooks: resolve once, mutate the data object (SetProperty) in place before serialization,
    // and take the updated_at / version-bump decision from the plan. The default whizbang.timestamps hook yields
    // updated_at = now + a version bump — identical to the prior hardcoded stamping, now overridable.
    var now = DateTime.UtcNow;
    var hookPlan = PerEventApplyHooks.Resolve(new ApplyHookContext {
      ModelType = typeof(TModel),
      Scope = scope,
      ApplyTimestamp = new DateTimeOffset(now, TimeSpan.Zero),
    });
    if (hookPlan.ModelFieldSetters.Count > 0) {
      PerEventApplyHooks.ApplyModelSetters(model, hookPlan.ModelFieldSetters);
    }
    var updatedAt = hookPlan.UpdatedAt?.UtcDateTime ?? now;
    var versionBump = hookPlan.BumpVersion ? 1 : 0;

    var dataJson = JsonSerializer.Serialize(model, dataTypeInfo);
    var scopeJson = JsonSerializer.Serialize(scope, scopeTypeInfo);
    // Persist the applied event's metadata when the caller supplied it. Callers on the
    // metadata-less overloads (direct upserts, purges by partition key) legitimately have none,
    // and those rows keep an empty object as before.
    var metadataJson = "{}";
    if (metadata is not null) {
      var metadataTypeInfo = jsonOptions.GetTypeInfo(typeof(PerspectiveMetadata));
      metadataJson = JsonSerializer.Serialize(metadata, metadataTypeInfo);
    }

    // Build SET clause based on forceUpdateScope. updated_at + the version bump come from the hook plan.
    var setClause = forceUpdateScope
        ? $"""
            data = EXCLUDED.data,
            metadata = EXCLUDED.metadata,
            scope = EXCLUDED.scope,
            updated_at = EXCLUDED.updated_at,
            version = {_table}.version + @p_versionbump
          """
        : $"""
            data = EXCLUDED.data,
            metadata = EXCLUDED.metadata,
            updated_at = EXCLUDED.updated_at,
            version = {_table}.version + @p_versionbump
          """;

    // Physical columns are written on insert and rewritten on update, like the document they copy.
    var physicalColumns = string.Concat(physical.Select(p => $", {p.Column}"));
    var physicalValues = string.Concat(physical.Select(p => $", @{p.Parameter.ParameterName}"));
    var physicalSet = string.Concat(physical.Select(p => $",\n        {p.Column} = EXCLUDED.{p.Column}"));

    // The ordering guard, so an event the row has already moved past is skipped rather than applied
    // backwards. Written against EXCLUDED.metadata in the upsert forms and against the bound
    // parameter in the conditional update, the only place the incoming metadata differs. A rebuild's
    // write is not ordered on the event id even for a versioned model (#1819).
    var ordersOnEventId = PerspectiveRowVersionCommands.OrdersOnEventId(
      typeof(IVersionedApplyTarget).IsAssignableFrom(typeof(TModel)), ProcessingModeAccessor.Current);
    // #3028 I3: a replay write that consults its row's change point lowers the recorded position to a frontier at or
    // above it, while a removal's rewind flag is set; every other write keeps the guard as it is.
    var historyPerspective = PerspectiveRowHistoryChange.For(id);
    string guard(string incoming) => _guard(incoming, ordersOnEventId, historyPerspective);

    // A checked write lands only on the version the apply read. An existing row is updated in place
    // on that exact version -- an UPDATE, not an upsert, so a row deleted meanwhile is not brought
    // back. A row that was absent is inserted only while it is still absent. Either affects no row
    // when the row moved, which the refusal below reads as a conflict. The unchecked form is the
    // statement this store always issued, so the common path still costs one statement.
    var physicalUpdate = string.Concat(physical.Select(pf => $", {pf.Column} = @{pf.Parameter.ParameterName}"));
    // #2788: a strict perspective's row is written only while its cursor holds the generation the worker read: the
    // insert's id holds it (before any conflict is resolved), and the update's predicate does.
    var fence = PerspectiveCursorFences.For(id);
    var (heldId, heldUpdate) = _fencedRowSql(fence);
    // #3063: the write lands on the live record unless the runner named another life; the conflict target and the live
    // predicate follow the table's key shape.
    var (life, shape, lifeColumns, lifeValues) = await _lifeOfAsync(conn, id, cancellationToken);
    // #3063: an undelete of a record archived apart from its stream puts it back first, so the move finds it; it is put
    // back from the archive rather than started anew, because a rebuild replays the same Undelete onto the same record, so
    // the live result and the rebuild's agree.
    await PerspectiveLifeSql.RestoreArchivedAsync(conn, null, _table, _store, id, life, cancellationToken);
    var live = PerspectiveLifeKeys.LivePredicate(shape, _table + ".");
    var insert = $"""
      INSERT INTO {_table} (id, data, metadata, scope, created_at, updated_at, version{lifeColumns}{physicalColumns})
      VALUES ({heldId}, @p_data::jsonb, @p_metadata::jsonb, @p_scope::jsonb, @p_created, @p_updated, 1{lifeValues}{physicalValues})
      """;
    var conflictTarget = PerspectiveLifeKeys.ConflictTarget(shape);
    var liveSql = expectedVersion.State switch {
      PerspectiveRowVersionState.Present => $"""
        UPDATE {_table} SET
          data = @p_data::jsonb,
          metadata = @p_metadata::jsonb,
          updated_at = @p_updated,
          version = {_table}.version + @p_versionbump{(forceUpdateScope ? ", scope = @p_scope::jsonb" : "")}{physicalUpdate}
        WHERE {_table}.id = @p_id{live} AND {_table}.xmin = @p_expectedversion
          AND ({guard("@p_metadata::jsonb")}){heldUpdate}
        """,
      // The separator is explicit: a raw string literal keeps no trailing newline, so concatenating
      // onto `insert` without one would run ON CONFLICT straight into the VALUES list.
      PerspectiveRowVersionState.Absent =>
        insert + "\n      ON CONFLICT " + conflictTarget + " DO NOTHING",
      _ => insert + "\n" + $"""
        ON CONFLICT {conflictTarget} DO UPDATE SET
          {setClause}{physicalSet}
        WHERE {guard("EXCLUDED.metadata")}
        """,
    };
    var sql = life is { } moving ? _lifeSql(moving, insert, forceUpdateScope, physicalUpdate, expectedVersion, heldUpdate) : liveSql;
    var (written, decisions, absence) = _withDecisions(sql, id, shape);
    sql = written;

    await using var cmd = new WhizbangNpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("p_id", id);
    cmd.Parameters.Add(new NpgsqlParameter("p_data", NpgsqlDbType.Jsonb) { Value = dataJson });
    cmd.Parameters.Add(new NpgsqlParameter("p_metadata", NpgsqlDbType.Jsonb) { Value = metadataJson });
    cmd.Parameters.Add(new NpgsqlParameter("p_scope", NpgsqlDbType.Jsonb) { Value = scopeJson });
    cmd.Parameters.AddWithValue("p_created", now);
    cmd.Parameters.AddWithValue("p_updated", updatedAt);
    cmd.Parameters.AddWithValue("p_versionbump", versionBump);
    foreach (var (_, parameter) in physical) {
      cmd.Parameters.Add(parameter);
    }

    if (expectedVersion.State == PerspectiveRowVersionState.Present) {
      cmd.Parameters.Add(PerspectiveRowVersionCommands.ExpectedVersionParameter("p_expectedversion", expectedVersion));
    }
    PerspectiveLifeSql.BindLife(cmd, life, "p_life");
    CollectiveDecisionSql.Bind(cmd, decisions);
    CollectiveAbsenceSql.Bind(cmd, absence);
    _bindHistoryChange(cmd, historyPerspective);

    var affected = await _executeLifeAwareAsync(conn, cmd, id, fence, life, expectedVersion, cancellationToken);
    if (affected is not { } count) {
      // The table's key was swapped since its shape was read: it is read again and the write made again.
      return await _upsertCoreAsync(id, model, scope, forceUpdateScope, metadata, expectedVersion, cancellationToken, physicalFieldValues);
    }
    if (count == 0 && expectedVersion.IsChecked) {
      await _explainRefusedWriteAsync(conn, id, expectedVersion, cancellationToken);
    }
    // No row affected and no conflict thrown: the ordering guard refused the write (#1342).
    return count > 0;
  }

  /// <summary>
  /// The life this write lands on (#3063), the table's key shape, and the columns and values an insert adds for it: none
  /// for the live record staying live.
  /// </summary>
  private async Task<(PerspectiveLifeWrite? Life, PerspectiveLifeKeyShape Shape, string Columns, string Values)> _lifeOfAsync(
      NpgsqlConnection conn, Guid id, CancellationToken cancellationToken) {
    if (PerspectiveRowLife.For(id) is not { } life) {
      return (null, await PerspectiveLifeKeys.ShapeAsync(conn, null, _table, cancellationToken), "", "");
    }
    var shape = await PerspectiveLifeSql.RequireLivesAsync(conn, null, _table, id, cancellationToken);
    return shape == PerspectiveLifeKeyShape.NoLives
      ? (null, shape, "", "")
      : (life, shape, ", deleted_id, deleted_at", ", @p_lifeto, @p_lifeat");
  }

  /// <summary>
  /// Runs an upsert, explaining what a life write's failure means (#3063): a unique violation of a record the write
  /// inserts is the single-record key (pending) or a stream that moved (a conflict), and a move that changed no record
  /// is a conflict. Null when the statement named a conflict target the table's key swap made stale; the shape is
  /// forgotten so the caller writes again.
  /// </summary>
  private async Task<int?> _executeLifeAwareAsync(
      NpgsqlConnection conn, NpgsqlCommand cmd, Guid id, PerspectiveCursorFence? fence, PerspectiveLifeWrite? life,
      PerspectiveRowVersion expectedVersion, CancellationToken cancellationToken) {
    int affected;
    try {
      affected = await _executeFencedAsync(cmd, id, fence, cancellationToken);
    } catch (PostgresException ex) when (life is { Inserts: true } && ex.SqlState == PostgresErrorCodes.UniqueViolation) {
      throw await PerspectiveLifeSql.ExplainInsertViolationAsync(conn, null, _table, id, typeof(TModel), ex, cancellationToken);
    } catch (PostgresException ex) when (life is null && PerspectiveLifeKeys.IsStaleConflictTarget(ex)) {
      PerspectiveLifeKeys.Forget(conn, _table);
      return null;
    }
    if (life is not null && affected == 0) {
      // A move whose record changed or went since the batch read it.
      throw new PerspectiveRowConflictException(typeof(TModel), id, expectedVersion, PerspectiveRowVersion.Unchecked);
    }
    return affected;
  }

  /// <summary>
  /// The statement of a write that moves a record between lives (#3063): a record the runner inserts (a new life, or a
  /// life a rebuild reproduces) is inserted at its key with no conflict target, so a record already there is a unique
  /// violation the caller explains; a record that changes life is updated from the key it had, on the version the batch
  /// read when it read one.
  /// </summary>
  private string _lifeSql(
      PerspectiveLifeWrite life, string insert, bool forceUpdateScope, string physicalUpdate,
      PerspectiveRowVersion expectedVersion, string heldUpdate) {
    if (life.Inserts) {
      return insert;
    }
    var scope = forceUpdateScope ? ", scope = @p_scope::jsonb" : "";
    var version = expectedVersion.State == PerspectiveRowVersionState.Present ? $" AND {_table}.xmin = @p_expectedversion" : "";
    return $"""
      UPDATE {_table} SET
        deleted_id = @p_lifeto,
        deleted_at = @p_lifeat,
        data = @p_data::jsonb,
        metadata = @p_metadata::jsonb,
        updated_at = @p_updated,
        version = {_table}.version + @p_versionbump{scope}{physicalUpdate}
      WHERE {_table}.id = @p_id AND {_table}.deleted_id = @p_lifefrom{version}{heldUpdate}
      """;
  }

  /// <summary>
  /// A checked write affected no row. Either the row moved since the apply read it, which is a
  /// conflict and nothing was written, or it is still at the expected version and the ordering guard
  /// refused the write, which is the quiet skip it always was.
  /// </summary>
  /// <remarks>
  /// Runs only after a refused write, never on the common path, so a checked write that lands still
  /// costs the one statement it always did.
  /// </remarks>
  private async Task _explainRefusedWriteAsync(
      NpgsqlConnection conn, Guid streamId, PerspectiveRowVersion expected, CancellationToken cancellationToken) {
    var live = PerspectiveLifeKeys.LivePredicate(await PerspectiveLifeKeys.ShapeAsync(conn, null, _table, cancellationToken));
    await using var cmd = new WhizbangNpgsqlCommand(PerspectiveRowVersionCommands.ReadVersionSql(_table, lockRow: false) + live, conn);
    cmd.Parameters.AddWithValue("id", streamId);
    var actual = await cmd.ExecuteScalarAsync(cancellationToken) is uint xmin
      ? PerspectiveRowVersion.Of(xmin)
      : PerspectiveRowVersion.Absent;
    if (expected.State == PerspectiveRowVersionState.Present && actual == expected) {
      return;
    }
    throw new PerspectiveRowConflictException(typeof(TModel), streamId, expected, actual);
  }

  /// <summary>
  /// One parameter per physical column. A column name must be a plain identifier; it is written folded and quoted,
  /// the column the table's DDL declares, so one named by a reserved word is written too (#2670).
  /// </summary>
  private static List<(string Column, NpgsqlParameter Parameter)> _physicalColumns(
      IDictionary<string, object?>? values, JsonSerializerOptions jsonOptions) {
    var columns = new List<(string, NpgsqlParameter)>();
    foreach (var (column, value) in values ?? new Dictionary<string, object?>()) {
      if (!_isPlainIdentifier(column)) {
        throw new ArgumentException($"'{column}' is not a plain column name.", nameof(values));
      }
      var name = $"p_pf{columns.Count}";
      columns.Add((PgIdentifier.QuoteFolded(column), PerspectivePhysicalFieldRegistry.IsJsonbColumn(typeof(TModel), column)
        ? _jsonbParameter(name, value, jsonOptions)
        : _physicalParameter(name, value, jsonOptions)));
    }
    return columns;
  }

  private static bool _isPlainIdentifier(string name) =>
    name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

  /// <summary>
  /// The driver sends the common types natively. An instant is sent in UTC, which is the same instant. An
  /// enumeration is sent as its underlying number, the form its column holds (see
  /// <see cref="PerspectivePhysicalValues"/>). A column registered as jsonb is bound by <see cref="_jsonbParameter"/>
  /// instead. A collection the JSON options can describe (a keyed list) is sent as its JSON text. Anything else (a vector, a value object a column type parses) is sent as
  /// its text form. Both text forms go with no declared type, so the column's own type parses them, exactly as it
  /// would parse a literal.
  /// </summary>
  private static NpgsqlParameter _physicalParameter(string name, object? value, JsonSerializerOptions jsonOptions) => value switch {
    null => new NpgsqlParameter(name, DBNull.Value),
    DateTimeOffset instant => new NpgsqlParameter(name, instant.ToUniversalTime()),
    Enum => new NpgsqlParameter(name, PerspectivePhysicalValues.ToColumnScalar(value)),
    string or Guid or bool or short or int or long or float or double or decimal
      or DateTime or DateOnly or TimeOnly or TimeSpan or Array => new NpgsqlParameter(name, value),
    System.Collections.IEnumerable when jsonOptions.TryGetTypeInfo(value.GetType(), out var typeInfo) =>
      new NpgsqlParameter(name, NpgsqlDbType.Unknown) { Value = JsonSerializer.Serialize(value, typeInfo) },
    _ => new NpgsqlParameter(name, NpgsqlDbType.Unknown) { Value = value.ToString() },
  };

  /// <summary>
  /// A jsonb column's value as JSON text under the store's options, the same options the document is written
  /// with. Sent by its runtime type's metadata, so an object, a record, an array or a dictionary is written as
  /// the JSON it is rather than as a native array or its type's name.
  /// </summary>
  private static NpgsqlParameter _jsonbParameter(string name, object? value, JsonSerializerOptions jsonOptions) =>
    value is null
      ? new NpgsqlParameter(name, NpgsqlDbType.Jsonb) { Value = DBNull.Value }
      : new NpgsqlParameter(name, NpgsqlDbType.Jsonb) {
        Value = JsonSerializer.Serialize(value, jsonOptions.GetTypeInfo(value.GetType())),
      };

  /// <summary>
  /// The perspective row id for a partition key: a <see cref="Guid"/> key is the id as-is; any other key is the MD5 of
  /// its <see cref="object.ToString"/> in UTF-8, read as a <see cref="Guid"/>.
  /// </summary>
  /// <remarks>
  /// The id is persisted row identity, so changing the algorithm (or the text a key type renders) is a versioned
  /// migration that re-keys every existing row, not a code change. MD5 has no security role: the id locates a row,
  /// authenticates nothing and protects no secret. Two keys that hashed alike would share a row; an MD5 collision has
  /// to be crafted, and both colliding values would have to be accepted as keys of the same perspective, so a
  /// perspective keyed by text taken verbatim from untrusted input should key by a <see cref="Guid"/> instead. The
  /// Dapper and EF Core stores derive the same id from the same key.
  /// </remarks>
  /// <docs>fundamentals/identity/whizbang-ids#hash-derived-ids</docs>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
    Justification = "MD5 maps a partition key to the perspective row's id; it authenticates nothing and protects no secret, so its " +
      "collision resistance is not what keeps the data safe. The id is persisted row identity: changing the algorithm is a " +
      "versioned migration that re-keys every existing row, never a lint fix (fundamentals/identity/whizbang-ids#hash-derived-ids, #2797).")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S4790:Using weak hashing algorithms is security-sensitive",
    Justification = "MD5 maps a partition key to the perspective row's id; it authenticates nothing and protects no secret, so its " +
      "collision resistance is not what keeps the data safe. The id is persisted row identity: changing the algorithm is a " +
      "versioned migration that re-keys every existing row, never a lint fix (fundamentals/identity/whizbang-ids#hash-derived-ids, #2797).")]
  private static Guid _convertPartitionKeyToGuid<TPartitionKey>(TPartitionKey partitionKey) where TPartitionKey : notnull {
    if (partitionKey is Guid guid) {
      return guid;
    }
    var bytes = MD5.HashData(Encoding.UTF8.GetBytes(partitionKey.ToString()!));
    return new Guid(bytes);
  }
}
