// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordExists_UpdatesExistingRecordAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_IncrementsVersionNumber_OnEachUpdateAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:Constructor_WithNullContext_ThrowsArgumentNullExceptionAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:Constructor_WithNullTableName_ThrowsArgumentNullExceptionAsync</tests>
/// EF Core implementation of <see cref="IPerspectiveStore{TModel}"/> for PostgreSQL.
/// Provides write operations for perspective data with automatic versioning and timestamp management.
/// Uses database-specific upsert strategies for optimal single-roundtrip performance.
/// </summary>
/// <typeparam name="TModel">The model type stored in the perspective</typeparam>
/// <remarks>
/// Initializes a new instance of <see cref="EFCorePostgresPerspectiveStore{TModel}"/>.
/// </remarks>
/// <param name="context">The EF Core DbContext</param>
/// <param name="tableName">The table name for this perspective (for SQL generation)</param>
/// <param name="upsertStrategy">The database-specific upsert strategy (optional, defaults to PostgresUpsertStrategy)</param>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:Constructor_WithNullContext_ThrowsArgumentNullExceptionAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:Constructor_WithNullTableName_ThrowsArgumentNullExceptionAsync</tests>
public class EFCorePostgresPerspectiveStore<TModel>(
    DbContext context,
    string tableName,
    IDbUpsertStrategy? upsertStrategy = null) : IPerspectiveStore<TModel>
    where TModel : class {

  private readonly DbContext _context = context ?? throw new ArgumentNullException(nameof(context));
  // A caller that names the read model writes its store (#2773); the context's mapping says which store that is.
  private readonly string _tableName = PerspectiveRowTables.StoreOf<TModel>(
    context, tableName ?? throw new ArgumentNullException(nameof(tableName)));
  private readonly IDbUpsertStrategy _upsertStrategy = upsertStrategy ?? new PostgresUpsertStrategy();

  private static PerspectiveMetadata _defaultMetadata => new() {
    EventType = "Unknown",
    EventId = Guid.NewGuid().ToString(),
    Timestamp = DateTime.UtcNow
  };

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByStreamIdAsync_WhenRecordExists_ReturnsModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByStreamIdAsync_WhenRecordDoesNotExist_ReturnsNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByStreamIdAsync_WithStrongTypedId_ReturnsModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SplitPhysicalFieldReloadTests.cs:GetByStreamIdAsync_ReturnsThePromotedFieldsFromTheirColumnsAsync</tests>
  public Task<TModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    _loadAsync(streamId, cancellationToken);

  /// <summary>
  /// Reads the row from the shadow table a blue-green rebuild redirected this flow to
  /// (<see cref="PerspectiveTableRedirect"/>): its document, its metadata and, for a Split model, its promoted
  /// columns. With SQL, because EF Core cannot map a JSON complex property over a raw query; the document is read
  /// with the persistence options the atomic upsert wrote it with.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
    Justification = "The only text is a quoted table identifier from the EF model and the rebuild's own shadow-table name, and quoted column identifiers the generator registered; the id is a parameter.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
    Justification = "The only text is a quoted table identifier from the EF model and the rebuild's own shadow-table name, and quoted column identifiers the generator registered; the id is a parameter.")]
  private async Task<(TModel? Model, PerspectiveMetadata? Metadata)> _readRedirectedAsync(
      string shadow, Guid id, CancellationToken cancellationToken) {
    SplitPhysicalFieldRegistry.TryGet<TModel>(out var split);
    var columns = split?.Columns ?? [];
    var connection = (Npgsql.NpgsqlConnection)_context.Database.GetDbConnection();
    // A shared vector (#2629), or one turned off still converting (#2631), is read from the vector table its reference
    // names, which is the live table's.
    var live = columns.Any(c => c.IsVector) ? PerspectiveRowVersionSql.MappedTable<TModel>(_context) : null;
    var physical = string.Concat(columns.Select(c => ", " + _selectColumn(c, connection.Database, live)));
    var opened = connection.State != System.Data.ConnectionState.Open;
    if (opened) {
      await connection.OpenAsync(cancellationToken);
    }
    await using var closer = new ConnectionCloser(connection, opened);
    await using var cmd = connection.CreateWhizbangCommand();
    // The promoted columns follow the document, where the shared column reader expects them; metadata comes last.
    cmd.CommandText = "SELECT data::text" + physical + ", metadata::text FROM " + shadow + " WHERE id = @id"
      + EFCorePerspectiveLives.LivePredicate<TModel>(_context);
    cmd.Transaction = (Npgsql.NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction();
    cmd.Parameters.AddWithValue(nameof(id), id);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken)) {
      return (null, null);
    }
    // #3139: the document is read as this context's model writes it, aligned keys included.
    var options = Perspectives.DocumentKeyAgreement.DocumentOptionsFor(_context.Model);
    var stored = reader.GetString(0);
    // #2918: the keys a protected model's sealed members name are cached before the synchronous converter reads them.
    await Whizbang.Core.DataProtection.ProtectedDocuments.PrefetchStoredKeysAsync(typeof(TModel), stored, cancellationToken);
    var model = (TModel?)System.Text.Json.JsonSerializer.Deserialize(stored, options.GetTypeInfo(typeof(TModel)));
    var metadata = (PerspectiveMetadata?)System.Text.Json.JsonSerializer.Deserialize(
      reader.GetString(1 + columns.Count), options.GetTypeInfo(typeof(PerspectiveMetadata)));
    if (model is not null && split is not null) {
      model = split.Hydrate(model, new Whizbang.Data.Postgres.Perspectives.NpgsqlPhysicalColumnReader(reader, columns, options));
    }
    return (model, metadata);
  }

  /// <summary>
  /// A promoted column as the redirected read selects it: a vector as its components, a shared one by its reference,
  /// and quoted, so a column named by a reserved word reads (#2670).
  /// </summary>
  private static string _selectColumn(SplitPhysicalColumn column, string database, string? liveTable) =>
    column.IsVector
      ? Whizbang.Data.Postgres.Perspectives.SharedVectorColumns.SelectVector(column, database, liveTable!)
      : Whizbang.Data.Postgres.PgIdentifier.QuoteFolded(column.Name);

  /// <summary>Closes a connection this store opened, and leaves one it found open as it was.</summary>
  private readonly struct ConnectionCloser(System.Data.Common.DbConnection connection, bool opened) : IAsyncDisposable {
    public async ValueTask DisposeAsync() {
      if (opened) {
        await connection.CloseAsync();
      }
    }
  }

  /// <summary>
  /// Deletes the row from the shadow table when a blue-green rebuild redirected this flow, and says whether it did;
  /// the mapped table is never touched by a rebuild. With <paramref name="archived"/>, the stream's archived deleted
  /// records go too (#3063): at once, or, for a row a staging load holds or never wrote, at the load's next flush, so
  /// the purge sends nothing of its own (#2248).
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
    Justification = "The only text is the rebuild's own shadow-table name, a quoted identifier from the EF model; the id is a parameter.")]
  private async Task<bool> _purgeRedirectedAsync(Guid id, bool archived, CancellationToken cancellationToken) {
    if (!PerspectiveTableRedirect.IsActive || PerspectiveRowVersionSql.RedirectedTable<TModel>(_context) is not { } shadow) {
      return false;
    }
    // A row a staging load holds, or never wrote, is not in the table: dropping it from the load is the purge (#2248).
    if (PerspectiveStagingLoad.For(shadow) is { } load && load.StateOf(id) != PerspectiveStagedRowState.Loaded) {
      if (archived) {
        load.DeferPurge(id, _purgeArchivedAsync);
      } else {
        load.Unstage(id);
      }
      return true;
    }
    var sql = "DELETE FROM " + shadow + " WHERE id = @id";
    await _context.Database.ExecuteSqlRawAsync(sql, [new Npgsql.NpgsqlParameter(nameof(id), id)], cancellationToken);
    if (archived) {
      await _purgeArchivedAsync([id], cancellationToken);
    }
    return true;
  }

  /// <summary>
  /// #2788: deletes the row, after holding its cursor when a strict perspective's fence is in scope (nothing otherwise);
  /// a cursor that moved on throws <see cref="PerspectiveCursorMovedException"/> and nothing is deleted.
  /// </summary>
  private async Task _deleteHeldAsync(Guid id, CancellationToken cancellationToken) {
    await EFCorePerspectiveWriteFence.HoldCursorAsync(_context, id, cancellationToken);
    await _context.Set<PerspectiveRow<TModel>>()
        .Where(r => r.Id == id)
        .ExecuteDeleteAsync(cancellationToken);
    await _purgeArchivedAsync([id], cancellationToken);
    await _purgeCollectiveStateAsync([id], cancellationToken);
  }

  /// <summary>
  /// #3028 (D15, H48): removes the purged records' collective stamps and absences, in the purge's transaction when it has
  /// one: a purged record is out of its model's dataset for good.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
    Justification = "The only text is the collective tables' names in the schema of the table the EF model maps; the values are parameters.")]
  private async Task _purgeCollectiveStateAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken) {
    // The row's own table is mapped, or the purge above could not have run.
    var schema = _context.Model.FindEntityType(typeof(PerspectiveRow<TModel>))!.GetSchema();
    var sql = "WITH " + Whizbang.Data.Postgres.Collective.CollectivePurgeSql.Ctes(schema, "= ANY(@ids)") + " SELECT 1";
    await _context.Database.ExecuteSqlRawAsync(sql, [
        new Npgsql.NpgsqlParameter(nameof(ids), ids.ToArray()),
        Whizbang.Data.Postgres.Collective.CollectivePurgeSql.ModelParameter(
          Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(TModel))),
      ], cancellationToken);
  }

  /// <summary>
  /// #3063: removes the streams' deleted records archived apart from them, in the purge's transaction when it has one.
  /// The archive is the store's own table's, whichever table a blue-green rebuild redirects this flow to.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S2077:Formatting SQL queries is security-sensitive",
    Justification = "The only text is the archive's name in the schema of the table the EF model maps; the values are parameters.")]
  private async Task _purgeArchivedAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken) {
    var store = PerspectiveRowVersionSql.MappedTable<TModel>(_context);
    var sql = Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.PurgeArchivedSql(store, "ANY(@ids)", "@t", hold: null);
    await _context.Database.ExecuteSqlRawAsync(sql, [
      new Npgsql.NpgsqlParameter(nameof(ids), ids.ToArray()),
      new Npgsql.NpgsqlParameter("t", Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.ArchiveKeyOf(store)),
    ], cancellationToken);
  }

  /// <summary>
  /// Reads the model stored under <paramref name="id"/>, with its promoted fields when it is stored Split.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A Split field lives only in its column, which EF Core maps as a shadow property: a no-tracking read
  /// discards it, and the model the next event is applied to would carry its default, which the write that
  /// follows would store over the column (issue #977). A model with a generated
  /// <see cref="SplitPhysicalFieldMap{TModel}"/> is therefore read tracked, its columns are copied from the
  /// entry into the model, and the row is detached so nothing stays tracked for the write.
  /// </para>
  /// <para>
  /// A row the context already holds unchanged is let go first, so the read materializes it afresh rather
  /// than returning the held instance, whose document may be the one a write stripped. A row held with a
  /// pending change is returned as it is and stays tracked for its write. A row that comes back detached was
  /// hydrated as it was tracked, by the lens hydrator a shared context can carry, and is returned as it is:
  /// its columns are no longer on an entry to read.
  /// </para>
  /// <para>
  /// Both reads go through <see cref="_readRowAsync"/>, so a document EF Core cannot materialize is reported
  /// with its path either way (issue #985).
  /// </para>
  /// </remarks>
  private async Task<TModel?> _loadAsync(Guid id, CancellationToken cancellationToken) {
    // #2918: the model's protected members open with the service's keys, whoever reads through the store.
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    if (PerspectiveTableRedirect.IsActive && PerspectiveRowVersionSql.RedirectedTable<TModel>(_context) is { } shadow) {
      return await _absentFromStagingAsync(shadow, id, cancellationToken)
        ? null
        : (await _readRedirectedAsync(shadow, id, cancellationToken)).Model;
    }
    if (!SplitPhysicalFieldRegistry.TryGet<TModel>(out var split)) {
      var document = await _readRowAsync(id, tracked: false, cancellationToken);
      // upstream-workaround: dotnet/efcore#38625: this and the other CoalescedData calls in this file.
      return PerspectiveDataCoalescer.CoalescedData(document); // WORKAROUND(dotnet/efcore#38625)
    }

    var held = _context.Set<PerspectiveRow<TModel>>().Local.FirstOrDefault(r => r.Id == id && !r.IsDeleted);
    if (held is not null && _context.Entry(held).State == EntityState.Unchanged) {
      _context.Entry(held).State = EntityState.Detached;
    }

    var row = await _readRowAsync(id, tracked: true, cancellationToken);
    // Unchanged is a row this read materialized. A held row with a pending change came back as it is, and
    // stays tracked for its write.
    var entry = row is null ? null : _context.Entry(row);
    if (entry?.State == EntityState.Unchanged) {
      row!.Data = split.Hydrate(row.Data, new EntityEntryPhysicalColumnReader(entry));
      entry.State = EntityState.Detached;
    }

    return PerspectiveDataCoalescer.CoalescedData(row); // WORKAROUND(dotnet/efcore#38625)
  }

  /// <summary>
  /// Reads one row, explaining a failed read of its stored documents as the refusal it is.
  /// </summary>
  /// <remarks>
  /// Entity Framework's materializer raises a bare reader error, with no path, for a stored value of
  /// the wrong JSON type. <see cref="Perspectives.MappedDocumentReadFailure"/> finds the value and
  /// raises it as a <see cref="System.Text.Json.JsonException"/>, which is what lets the worker
  /// classify the stream as holding a stored document no reader takes, announce it once with the path,
  /// and park it. Any other failure is rethrown as it was raised. A Split model is read
  /// <paramref name="tracked"/>, so its promoted columns are on the entry to copy from.
  /// </remarks>
  private async Task<PerspectiveRow<TModel>?> _readRowAsync(Guid id, bool tracked, CancellationToken cancellationToken) {
    PerspectiveRow<TModel>? row = null;
    Exception? failure = null;
    try {
      var rows = _context.Set<PerspectiveRow<TModel>>();
      // #3063: a read by stream reads the stream's live record.
      row = await EFCorePerspectiveLives.Live(tracked ? rows : rows.AsNoTracking(), _context)
          .OrderBy(r => r.Id)
          .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
    } catch (Exception raised) when (Perspectives.MappedDocumentReadFailure.MayBeDocumentRead(raised)) {
      // Explained after the catch rather than inside it: an await in a catch that also rethrows makes the
      // compiler move the handler out of the catch region, and the rethrow's sequence point lands where
      // nothing reaches it.
      failure = raised;
    }
    var explained = failure is null
        ? null
        : await Perspectives.MappedDocumentReadFailure.ExplainAsync<TModel>(_context, id, failure, cancellationToken);
    // Awaiting a faulted task rethrows through ExceptionDispatchInfo, so a failure the document does not
    // explain keeps the stack it was raised with.
    await (failure is null ? Task.CompletedTask : Task.FromException(explained ?? failure));
    return row;
  }

  /// <inheritdoc/>
  /// <remarks>
  /// Read only when the context maps the row's life (the generated configuration does); its version, metadata and scope
  /// are read with the same statement a live record's are, narrowed to the deleted record.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:ReadLatestDeletedLife_ReadsTheMostRecentlyDeletedRecordAsync</tests>
  public async Task<PerspectiveStoredLife<TModel>?> ReadLatestDeletedLifeAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (!_readsLives()) {
      return null;
    }
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    var split = SplitPhysicalFieldRegistry.TryGet<TModel>(out var map) ? map : null;
    var rows = _context.Set<PerspectiveRow<TModel>>();
    var row = await EFCorePerspectiveLives.Deleted(split is null ? rows.AsNoTracking() : rows, _context)
        .Where(r => r.Id == streamId)
        .OrderByDescending(r => r.DeletedAt)
        .ThenByDescending(r => EF.Property<Guid>(r, PerspectiveLives.KEY_MEMBER))
        .FirstOrDefaultAsync(cancellationToken);
    if (row is null) {
      // #3063: a stream whose deleted records were all archived apart from it continues its most recent archived one.
      var archived = await _withConnectionAsync((connection, transaction) =>
        _readArchivedAsync(connection, transaction, streamId, latestOnly: true, cancellationToken), cancellationToken);
      return archived is [var (life, lifeRead)]
        ? new PerspectiveStoredLife<TModel>(life.DeletedId, life.DeletedAt, life.Model, lifeRead)
        : null;
    }
    if (split is not null && _context.Entry(row) is { State: EntityState.Unchanged } entry) {
      row.Data = split.Hydrate(row.Data, new EntityEntryPhysicalColumnReader(entry));
      entry.State = EntityState.Detached;
    }
    var deletedId = row.DeletedId!.Value;
    var read = await PerspectiveRowVersionSql.ReadForApplyAsync(
      _context, PerspectiveRowVersionSql.QualifiedTable<TModel>(_context), streamId,
      $" AND deleted_id = '{deletedId:D}'::uuid", cancellationToken);
    return new PerspectiveStoredLife<TModel>(deletedId, row.DeletedAt!.Value, PerspectiveDataCoalescer.CoalescedData(row)!, read);
  }

  /// <summary>
  /// Whether this store reads a stream's deleted records (#3063): its model maps the life columns, its provider is
  /// PostgreSQL, and no blue-green rebuild redirects the flow to a shadow table, which a rebuild fills on its own.
  /// </summary>
  private bool _readsLives() => _keepsLives() && !PerspectiveTableRedirect.IsActive;

  /// <summary>Whether this store keeps a stream's lives (#3063): its model maps the life columns, on PostgreSQL.</summary>
  private bool _keepsLives() => EFCorePerspectiveLives.Maps<TModel>(_context) && PerspectiveRowVersionSql.Supports(_context);

  /// <summary>Runs <paramref name="work"/> on the context's connection, opened for it when it is closed, in its transaction.</summary>
  private async Task<T> _withConnectionAsync<T>(
      Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction?, Task<T>> work, CancellationToken cancellationToken) {
    var connection = (Npgsql.NpgsqlConnection)_context.Database.GetDbConnection();
    var opened = connection.State != System.Data.ConnectionState.Open;
    if (opened) {
      await connection.OpenAsync(cancellationToken);
    }
    await using var closer = new ConnectionCloser(connection, opened);
    return await work(connection, (Npgsql.NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
  }

  /// <inheritdoc/>
  /// <remarks>Read from the archive of the table the model maps, whichever table a rebuild redirects this flow to.</remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:ReadArchivedLives_ReadsTheStreamsArchivedRecords_NewestDeletionFirstAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SplitPhysicalFieldReloadTests.cs:ReadArchivedLives_OfASplitModel_ReturnsThePromotedFieldsFromTheArchivedRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:AStoreThatKeepsNoLives_ArchivesNothing_AndAsksNothingAsync</tests>
  public async Task<IReadOnlyList<PerspectiveArchivedLife<TModel>>> ReadArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (!_keepsLives()) {
      return [];
    }
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    var archived = await _withConnectionAsync((connection, transaction) =>
      _readArchivedAsync(connection, transaction, streamId, latestOnly: false, cancellationToken), cancellationToken);
    return [.. archived.Select(static a => a.Life)];
  }

  /// <summary>The stream's archived records, read over the mapped table's shape, its promoted columns as this store reads them.</summary>
  private Task<List<(PerspectiveArchivedLife<TModel> Life, PerspectiveApplyRead Read)>> _readArchivedAsync(
      Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? transaction, Guid streamId, bool latestOnly,
      CancellationToken cancellationToken) {
    var store = PerspectiveRowVersionSql.MappedTable<TModel>(_context);
    return Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.ReadArchivedAsync<TModel>(
      connection, transaction, store, streamId, Perspectives.DocumentKeyAgreement.DocumentOptionsFor(_context.Model),
      c => _selectColumn(c, connection.Database, store), latestOnly, cancellationToken);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:ArchivedLivesAmong_NamesTheStreamsArchivedDeletingEvents_AndRemoveTakesThemAllAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:AStoreThatKeepsNoLives_ArchivesNothing_AndAsksNothingAsync</tests>
  public async Task<IReadOnlySet<Guid>> ArchivedLivesAmongAsync(
      Guid streamId, IReadOnlyCollection<Guid> deletedIds, CancellationToken cancellationToken = default) {
    if (!_keepsLives()) {
      return new HashSet<Guid>();
    }
    return await _withConnectionAsync((connection, transaction) =>
      Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.ArchivedAmongAsync(
        connection, transaction, PerspectiveRowVersionSql.MappedTable<TModel>(_context), streamId, deletedIds, cancellationToken),
      cancellationToken);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:ArchivedLivesAmong_NamesTheStreamsArchivedDeletingEvents_AndRemoveTakesThemAllAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:AStoreThatKeepsNoLives_ArchivesNothing_AndAsksNothingAsync</tests>
  public async Task RemoveArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (!_keepsLives()) {
      return;
    }
    await _withConnectionAsync((connection, transaction) =>
      Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.RemoveArchivedAsync(
        connection, transaction, PerspectiveRowVersionSql.MappedTable<TModel>(_context), streamId, cancellationToken),
      cancellationToken);
  }

  /// <inheritdoc/>
  /// <remarks>Removed from the table this flow writes: the shadow table while a blue-green rebuild redirects it.</remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:RemoveDeletedLives_RemovesTheNamedLives_OrEveryOne_AndNeverTheLiveRecordAsync</tests>
  public async Task RemoveDeletedLivesAsync(Guid streamId, IReadOnlyCollection<Guid>? deletedIds, CancellationToken cancellationToken = default) {
    if (!_keepsLives()) {
      return;
    }
    var table = PerspectiveRowVersionSql.RedirectedTable<TModel>(_context) ?? PerspectiveRowVersionSql.QualifiedTable<TModel>(_context);
    var connection = (Npgsql.NpgsqlConnection)_context.Database.GetDbConnection();
    var opened = connection.State != System.Data.ConnectionState.Open;
    if (opened) {
      await connection.OpenAsync(cancellationToken);
    }
    await using var closer = new ConnectionCloser(connection, opened);
    await Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.RemoveDeletedAsync(
      connection, (Npgsql.NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction(), table, streamId, deletedIds,
      cancellationToken);
  }

  /// <inheritdoc/>
  /// <remarks>
  /// Asked of the live table, as <see cref="ReadLatestDeletedLifeAsync"/> reads it; a store that reads no lives there
  /// cannot answer, and each stream's own read then finds none without a query.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync</tests>
  public async Task<IReadOnlySet<Guid>?> DeletedAmongAsync(IReadOnlyCollection<Guid> streamIds, CancellationToken cancellationToken = default) {
    if (!_readsLives()) {
      return null;
    }
    var connection = (Npgsql.NpgsqlConnection)_context.Database.GetDbConnection();
    var opened = connection.State != System.Data.ConnectionState.Open;
    if (opened) {
      await connection.OpenAsync(cancellationToken);
    }
    await using var closer = new ConnectionCloser(connection, opened);
    return await Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.DeletedAmongAsync(
      connection, (Npgsql.NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction(),
      PerspectiveRowVersionSql.QualifiedTable<TModel>(_context), PerspectiveRowVersionSql.MappedTable<TModel>(_context), streamIds,
      cancellationToken);
  }

  /// <inheritdoc/>
  public async Task<PerspectiveMetadata?> GetMetadataByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (PerspectiveTableRedirect.IsActive && PerspectiveRowVersionSql.RedirectedTable<TModel>(_context) is { } shadow) {
      return await _absentFromStagingAsync(shadow, streamId, cancellationToken)
        ? null
        : (await _readRedirectedAsync(shadow, streamId, cancellationToken)).Metadata;
    }
    var row = await EFCorePerspectiveLives.Live(_context.Set<PerspectiveRow<TModel>>().AsNoTracking(), _context)
        .OrderBy(r => r.Id)
        .FirstOrDefaultAsync(r => r.Id == streamId, cancellationToken);

    return row?.Metadata;
  }

  /// <inheritdoc/>
  /// <remarks>
  /// On PostgreSQL the version is the row's <c>xmin</c>, read in one statement with the metadata the runner's
  /// idempotency filter needs (so the runner no longer reads the row a second time for it). Any other provider
  /// reports <see cref="PerspectiveApplyRead.Unchecked"/> and reads nothing.
  /// </remarks>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:ReadForApplyAsync_ReportsAbsence_ThenTheRowsVersionAndMetadata_AndSeesACollectiveAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:Upsert_WithACheckedVersion_OnANonPostgresProvider_IsNotCheckedAsync</tests>
  public async Task<PerspectiveApplyRead> ReadForApplyAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (!PerspectiveRowVersionSql.Supports(_context)) {
      return PerspectiveApplyRead.Unchecked;
    }
    if (PerspectiveTableRedirect.IsActive && PerspectiveRowVersionSql.RedirectedTable<TModel>(_context) is { } shadow
        && await _absentFromStagingAsync(shadow, streamId, cancellationToken)) {
      return new PerspectiveApplyRead(PerspectiveRowVersion.Absent, null);
    }
    return await PerspectiveRowVersionSql.ReadForApplyAsync(
      _context, PerspectiveRowVersionSql.QualifiedTable<TModel>(_context), streamId,
      EFCorePerspectiveLives.LivePredicate<TModel>(_context), cancellationToken);
  }

  /// <summary>
  /// Whether a staging load writes <paramref name="shadow"/> and has not written the row (#2248): the table is empty
  /// but for what the load wrote, so the row is absent and no read is sent. A row the load holds is loaded first and
  /// read from the table like any other.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/BlueGreenRebuildIntegrationTests.Staging.cs</tests>
  private static async Task<bool> _absentFromStagingAsync(string shadow, Guid id, CancellationToken cancellationToken) {
    if (PerspectiveStagingLoad.For(shadow) is not { } load) {
      return false;
    }
    var state = load.StateOf(id);
    if (state == PerspectiveStagedRowState.Staged) {
      await load.FlushAsync(cancellationToken);
    }
    return state == PerspectiveStagedRowState.Absent;
  }

  /// <inheritdoc/>
  /// <remarks>
  /// Two statements for the whole batch, whatever its size: the versions, metadata and scopes with one
  /// <c>id = ANY</c> read (the per-stream read's own columns), then the models of the rows it found with one Entity
  /// Framework query, materialized exactly as <see cref="GetByStreamIdAsync"/> materializes one (a Split model read
  /// tracked, hydrated from its promoted columns and let go). Null, so each stream is read on its own, for a provider
  /// other than Npgsql and while a blue-green rebuild redirects this flow to its shadow table.
  /// </remarks>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.StateSource.cs</tests>
  public async Task<IReadOnlyDictionary<Guid, PerspectiveStoredRow<TModel>>?> ReadForApplyManyAsync(
      IReadOnlyCollection<Guid> streamIds, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streamIds);
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    if (!PerspectiveRowVersionSql.Supports(_context)) {
      return null;
    }
    if (PerspectiveTableRedirect.IsActive) {
      return _absentFromStaging(streamIds);
    }
    var rows = new Dictionary<Guid, PerspectiveStoredRow<TModel>>(streamIds.Count);
    var ids = streamIds.Distinct().ToArray();
    if (ids.Length == 0) {
      return rows;
    }
    // The versions first, then the models: no model is older than the version its write is checked against.
    var reads = await PerspectiveRowVersionSql.ReadForApplyManyAsync(
      _context, PerspectiveRowVersionSql.QualifiedTable<TModel>(_context), ids,
      EFCorePerspectiveLives.LivePredicate<TModel>(_context), cancellationToken);
    if (reads.Count == 0) {
      return rows;
    }
    var models = await _loadManyAsync([.. reads.Keys], cancellationToken);
    foreach (var (id, read) in reads) {
      rows[id] = new PerspectiveStoredRow<TModel>(read, models.GetValueOrDefault(id));
    }
    return rows;
  }

  /// <summary>
  /// The batched read of rows a blue-green rebuild's staging load answers without a statement (#2513): every row absent
  /// when the load has written none of them, as the per-stream read answers each. Null, so each row is read on its own,
  /// when there is no staging load (a catch-up pass) or it holds one of the rows.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/BlueGreenRebuildIntegrationTests.BatchedReads.cs:Rebuild_SendsTheSameStatementsForTheSameBatches_WhateverTheirStreamCountAsync</tests>
  private Dictionary<Guid, PerspectiveStoredRow<TModel>>? _absentFromStaging(IReadOnlyCollection<Guid> streamIds) =>
    PerspectiveRowVersionSql.RedirectedTable<TModel>(_context) is { } shadow
      && PerspectiveStagingLoad.For(shadow) is { } load
      && streamIds.All(id => load.StateOf(id) == PerspectiveStagedRowState.Absent)
        ? []
        : null;

  /// <summary>
  /// Reads the models of many rows in one query, each as <see cref="_loadAsync"/> reads one.
  /// </summary>
  private async Task<Dictionary<Guid, TModel>> _loadManyAsync(Guid[] ids, CancellationToken cancellationToken) {
    var set = _context.Set<PerspectiveRow<TModel>>();
    var models = new Dictionary<Guid, TModel>(ids.Length);
    if (!SplitPhysicalFieldRegistry.TryGet<TModel>(out var split)) {
      foreach (var row in await EFCorePerspectiveLives.Live(set.AsNoTracking(), _context).Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken)) {
        models[row.Id] = PerspectiveDataCoalescer.CoalescedData(row)!; // WORKAROUND(dotnet/efcore#38625)
      }
      return models;
    }
    // A row the context holds unchanged is let go first, so the read materializes it afresh (see _loadAsync).
    foreach (var held in set.Local.Where(r => ids.Contains(r.Id) && !r.IsDeleted).ToList()) {
      if (_context.Entry(held).State == EntityState.Unchanged) {
        _context.Entry(held).State = EntityState.Detached;
      }
    }
    foreach (var row in await EFCorePerspectiveLives.Live(set, _context).Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken)) {
      var entry = _context.Entry(row);
      if (entry.State == EntityState.Unchanged) {
        row.Data = split.Hydrate(row.Data, new EntityEntryPhysicalColumnReader(entry));
        entry.State = EntityState.Detached;
      }
      models[row.Id] = PerspectiveDataCoalescer.CoalescedData(row)!; // WORKAROUND(dotnet/efcore#38625)
    }
    return models;
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordExists_UpdatesExistingRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_IncrementsVersionNumber_OnEachUpdateAsync</tests>
  public Task UpsertAsync(Guid streamId, TModel model, CancellationToken cancellationToken = default) =>
    _upsertStrategy.UpsertPerspectiveRowAsync(
        _context, _tableName, streamId, model, _defaultMetadata, new PerspectiveScope(), cancellationToken);

  /// <inheritdoc/>
  public Task UpsertAsync(Guid streamId, TModel model, PerspectiveScope scope, CancellationToken cancellationToken = default) =>
    _upsertStrategy.UpsertPerspectiveRowAsync(
        _context, _tableName, streamId, model, _defaultMetadata, scope, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertAsync(Guid streamId, TModel model, PerspectiveScope scope, bool forceUpdateScope, CancellationToken cancellationToken = default) =>
    _upsertStrategy.UpsertPerspectiveRowAsync(
        _context, _tableName, streamId, model, _defaultMetadata, scope, forceUpdateScope, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertAsync(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      CancellationToken cancellationToken = default) =>
    UpsertAsync(streamId, model, scope, forceUpdateScope, metadata, PerspectiveRowVersion.Unchecked, cancellationToken);

  /// <inheritdoc/>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:Upsert_WithAVersionReadBeforeACollective_IsRefused_AndTheCollectiveSurvivesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:CollectiveCommittedBetweenReadAndWrite_IsNotOverwritten_FinalRowReflectsBothAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Implements the versioned IPerspectiveStore overload, whose shape is fixed by the interface.")]
  public Task UpsertAsync(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) =>
    TryUpsertAsync(streamId, model, scope, forceUpdateScope, metadata, expectedVersion, cancellationToken);

  /// <inheritdoc/>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:RebuildStreamsAsync_WhenTheStoreRefusesTheWrite_DoesNotCountTheStreamAsProcessedAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Implements the reporting IPerspectiveStore overload, whose shape is fixed by the interface.")]
  public async Task<bool> TryUpsertAsync(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) {
    // #2918: every write funnels through here; the model's protected members are sealed with the service's keys.
    Perspectives.ProtectedDocumentMembers.UseKeysOf(_context);
    try {
      return await _upsertStrategy.TryUpsertPerspectiveRowAsync(
          _context, _tableName, streamId, model, metadata, scope, forceUpdateScope, expectedVersion, cancellationToken);
    } catch (Exception failure) {
      // Every write funnels through here, so this is the one place a refusal can be explained in
      // terms of the model rather than of a SQL state. Anything unrecognized (a row-version conflict
      // included) is rethrown as it stands: see PerspectiveWriteErrors for why only a value with no
      // representation at all is worth reshaping.
      var translated = PerspectiveWriteErrors.Translate<TModel>(failure);
      if (ReferenceEquals(translated, failure)) {
        throw;
      }

      throw translated;
    }
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByPartitionKeyAsync_WhenRecordExists_ReturnsModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByPartitionKeyAsync_WhenRecordDoesNotExist_ReturnsNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByPartitionKeyAsync_WithStringPartitionKey_ReturnsModelAsync</tests>
  public Task<TModel?> GetByPartitionKeyAsync<TPartitionKey>(
      TPartitionKey partitionKey,
      CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    // Convert partition key to Guid for storage (supports Guid, string, int, etc.); the row's Id stores it.
    _loadAsync(_convertPartitionKeyToGuid(partitionKey), cancellationToken);

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertByPartitionKeyAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertByPartitionKeyAsync_WhenRecordExists_UpdatesExistingRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertByPartitionKeyAsync_IncrementsVersionNumber_OnEachUpdateAsync</tests>
  public Task UpsertByPartitionKeyAsync<TPartitionKey>(
      TPartitionKey partitionKey,
      TModel model,
      CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    _upsertStrategy.UpsertPerspectiveRowAsync(
        _context, _tableName, _convertPartitionKeyToGuid(partitionKey), model,
        _defaultMetadata, new PerspectiveScope(), cancellationToken);

  /// <inheritdoc/>
  public Task UpsertByPartitionKeyAsync<TPartitionKey>(
      TPartitionKey partitionKey,
      TModel model,
      PerspectiveScope scope,
      CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    _upsertStrategy.UpsertPerspectiveRowAsync(
        _context, _tableName, _convertPartitionKeyToGuid(partitionKey), model,
        _defaultMetadata, scope, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertByPartitionKeyAsync<TPartitionKey>(
      TPartitionKey partitionKey,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      CancellationToken cancellationToken = default)
      where TPartitionKey : notnull =>
    _upsertStrategy.UpsertPerspectiveRowAsync(
        _context, _tableName, _convertPartitionKeyToGuid(partitionKey), model,
        _defaultMetadata, scope, forceUpdateScope, cancellationToken);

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
  private static Guid _convertPartitionKeyToGuid<TPartitionKey>(TPartitionKey partitionKey)
      where TPartitionKey : notnull {

    // If already a Guid, return as-is
    if (partitionKey is Guid guid) {
      return guid;
    }

    // If string, create deterministic Guid from hash
    if (partitionKey is string str) {
      var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(str));
      return new Guid(hash);
    }

    // For other types (int, long, etc.), convert to string then to Guid
    var stringValue = partitionKey.ToString()!;
    var hashOther = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(stringValue));
    return new Guid(hashOther);
  }

  /// <summary>
  /// Insert or update a read model with physical field values.
  /// Physical fields are stored in shadow properties configured by the EF Core model.
  /// Creates new row if id doesn't exist, updates if it does.
  /// Automatically increments version for optimistic concurrency.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) to store model for</param>
  /// <param name="model">The read model data to store (full model or filtered for Split mode)</param>
  /// <param name="physicalFieldValues">Dictionary of column name to value for physical fields</param>
  /// <param name="scope">The perspective scope (tenant/user context) from event hops</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PhysicalFieldUpsertStrategyTests.cs:UpsertWithPhysicalFields_WhenRecordDoesNotExist_CreatesShadowPropertiesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PhysicalFieldUpsertStrategyTests.cs:UpsertWithPhysicalFields_WhenRecordExists_UpdatesShadowPropertiesAsync</tests>
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope = null,
      CancellationToken cancellationToken = default) =>
    _upsertStrategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
        _context, _tableName, streamId, model, _defaultMetadata, scope ?? new PerspectiveScope(),
        physicalFieldValues, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      CancellationToken cancellationToken = default) =>
    _upsertStrategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
        _context, _tableName, streamId, model, _defaultMetadata, scope ?? new PerspectiveScope(),
        physicalFieldValues, forceUpdateScope, cancellationToken);

  /// <inheritdoc/>
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      CancellationToken cancellationToken = default) =>
    _upsertStrategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
        _context, _tableName, streamId, model, metadata, scope ?? new PerspectiveScope(),
        physicalFieldValues, forceUpdateScope, cancellationToken);

  /// <inheritdoc/>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyCoverageTests.cs:UpsertWithPhysicalFieldsAsync_OnTheVersionItRead_WritesTheColumns_AndARowThatMovedIsRefusedAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Implements the versioned IPerspectiveStore overload, whose shape is fixed by the interface.")]
  public Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) =>
    TryUpsertWithPhysicalFieldsAsync(streamId, model, physicalFieldValues, scope, forceUpdateScope, metadata, expectedVersion, cancellationToken);

  /// <inheritdoc/>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Implements the reporting IPerspectiveStore overload, whose shape is fixed by the interface.")]
  public Task<bool> TryUpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) =>
    _upsertStrategy.TryUpsertPerspectiveRowWithPhysicalFieldsAsync(
        _context, _tableName, streamId, model, metadata, scope ?? new PerspectiveScope(),
        physicalFieldValues, forceUpdateScope, expectedVersion, cancellationToken);

  /// <inheritdoc/>
  /// <remarks>
  /// Prepared by the upsert strategy's own preparation (<see cref="BaseUpsertStrategy"/>), the one the per-stream
  /// atomic upsert writes from, so both paths store the same bytes. Null for a strategy that is not one, and wherever
  /// that preparation declines (a provider other than Npgsql, a name that is not a plain identifier, a model the
  /// persistence profile cannot serialize). The write is keyed to the sink of this store's context
  /// (<see cref="PendingPerspectiveWrite.SinkKey"/>), so a batch writes it through that context.
  /// </remarks>
  /// <docs>fundamentals/perspectives/write-modes#prepare-and-commit</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStorePrepareTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Implements the preparing IPerspectiveStore member, whose shape is fixed by the interface.")]
  public PendingPerspectiveWrite? PrepareWrite(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      IDictionary<string, object?>? physicalFieldValues) =>
    _upsertStrategy is BaseUpsertStrategy strategy
      ? strategy.PreparePendingWrite(_context, new BaseUpsertStrategy.UpsertRowArgs<TModel>(
          _tableName, streamId, model, metadata, scope, physicalFieldValues, forceUpdateScope, expectedVersion))
        ?.ForSink(_context.GetType())
      : null;

  /// <inheritdoc/>
  /// <remarks>
  /// The row's mapped table, or the shadow table a blue-green rebuild redirected this flow to, as
  /// <see cref="PurgeAsync"/> deletes from. Null for a provider other than Npgsql.
  /// </remarks>
  /// <docs>fundamentals/perspectives/write-modes#prepare-and-commit</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStorePrepareTests.cs</tests>
  public PendingPerspectiveWrite? PreparePurge(Guid streamId) =>
    PerspectiveRowVersionSql.Supports(_context)
      ? PendingPerspectiveWrite.Purge(PerspectiveRowVersionSql.QualifiedTable<TModel>(_context), streamId).ForSink(_context.GetType())
      : null;

  /// <inheritdoc/>
  public async Task FlushAsync(CancellationToken cancellationToken = default) {
    // For EF Core, ensure all tracked changes are committed to the database
    // This is critical for PostPerspectiveInline lifecycle stage which guarantees
    // data is persisted and queryable before receptors fire. A strongly-typed id in the documents it writes takes the
    // form the gates of every schema the save writes into allow, whichever perspectives' rows it holds (#2518).
    await Perspectives.StrongIdDocumentTarget.ResolveAsync(_context, cancellationToken);
    using (Perspectives.StrongIdDocumentTarget.OfTracked(_context)) {
      await _context.SaveChangesAsync(cancellationToken);
    }
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeAsync_WhenRecordExists_RemovesRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeAsync_WhenRecordDoesNotExist_DoesNotThrowAsync</tests>
  public async Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (await _purgeRedirectedAsync(streamId, archived: true, cancellationToken)) {
      return;
    }
    // Use ExecuteDeleteAsync to bypass change tracker JSON serialization,
    // which fails on entities with complex collections in deleted state (EF Core bug with Npgsql JSON columns)
    if (_context.Database.IsRelational()) {
      // #2788: a strict perspective's purge holds its cursor at the generation the worker read, in the delete's
      // transaction; with no transaction of the caller's it opens one under the context's execution strategy.
      if (PerspectiveCursorFences.For(streamId) is not null && _context.Database.CurrentTransaction is null) {
        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async ct => {
          await using var transaction = await _context.Database.BeginTransactionAsync(ct);
          await _deleteHeldAsync(streamId, ct);
          await transaction.CommitAsync(ct);
        }, cancellationToken);
        return;
      }
      await _deleteHeldAsync(streamId, cancellationToken);
    } else {
      var row = await _context.Set<PerspectiveRow<TModel>>()
          .OrderBy(r => r.Id)
          .FirstOrDefaultAsync(r => r.Id == streamId, cancellationToken);
      if (row != null) {
        _context.Set<PerspectiveRow<TModel>>().Remove(row);
        await _context.SaveChangesAsync(cancellationToken);
      }
    }
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeByPartitionKeyAsync_WhenRecordExists_RemovesRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeByPartitionKeyAsync_WhenRecordDoesNotExist_DoesNotThrowAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeByPartitionKeyAsync_WithStringPartitionKey_RemovesRecordAsync</tests>
  public async Task PurgeByPartitionKeyAsync<TPartitionKey>(
      TPartitionKey partitionKey,
      CancellationToken cancellationToken = default)
      where TPartitionKey : notnull {

    // Convert partition key to Guid for storage
    var partitionGuid = _convertPartitionKeyToGuid(partitionKey);

    if (await _purgeRedirectedAsync(_convertPartitionKeyToGuid(partitionKey), archived: false, cancellationToken)) {
      return;
    }
    // Use ExecuteDeleteAsync to bypass change tracker JSON serialization,
    // which fails on entities with complex collections in deleted state (EF Core bug with Npgsql JSON columns)
    if (_context.Database.IsRelational()) {
      await _context.Set<PerspectiveRow<TModel>>()
          .Where(r => r.Id == partitionGuid)
          .ExecuteDeleteAsync(cancellationToken);
    } else {
      var row = await _context.Set<PerspectiveRow<TModel>>()
          .OrderBy(r => r.Id)
          .FirstOrDefaultAsync(r => r.Id == partitionGuid, cancellationToken);
      if (row != null) {
        _context.Set<PerspectiveRow<TModel>>().Remove(row);
        await _context.SaveChangesAsync(cancellationToken);
      }
    }
  }
}
