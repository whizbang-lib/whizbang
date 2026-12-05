// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using ArchiveStatus = Whizbang.Core.Archival.ArchiveStatus;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The Postgres drivers' archive coordinator (#2503, first shipped as the Azure Blob store in WS-3 S8): archived events
/// leave the database as Brotli-compressed JSON lines in an <see cref="IArchiveObjectStore"/>, one object per chunk of at
/// most <see cref="ArchiveObjectStoreSettings.MaxEventsPerChunk"/> events, listed in the service database's
/// <c>wh_archive_manifest</c> (migration 268). The storage provider only moves objects; the database transaction is this
/// coordinator's.
/// </summary>
/// <remarks>
/// <para>
/// A write runs in one database transaction. <c>wh_archive_stream</c> (the table store's SQL, with every guard it has)
/// moves the batch into <c>wh_event_archive</c> and leaves the tombstone; the coordinator puts the staged rows as objects,
/// writes one manifest row per object, removes the staged rows and only then commits. A failure anywhere before the
/// commit rolls the whole archive back, so the stream stays fully hot; an object already put is named by no manifest row,
/// and a retry finds the same bytes under the same name (the name carries the content hash).
/// </para>
/// <para>
/// #2367: an object is written once and never updated, and the coordinator never purges, so a database and its storage can
/// be restored to the same point in time. Every object write is create-only; the one delete is the provider's plain
/// delete, so with soft delete on a deleted object stays recoverable for the retention period. For storage without soft
/// delete, <see cref="ArchiveObjectStoreSettings.DeleteAfter"/> delays every queued deletion and turns on the orphan sweep.
/// </para>
/// <para>
/// A read, a restore and a delete go through the manifest only, never a listing of the container, and every object is
/// checked against its recorded length and SHA-256 before it is decoded. Events archived by the Postgres-table store
/// before this store was registered stay readable, restorable and deletable: the store reads them from
/// <c>wh_event_archive</c> alongside its own objects, and the next write of the stream moves them into an object.
/// </para>
/// <para>
/// Configuration drives every operation (#2137, migration 353). Each manifest row names its location
/// (<c>wh_archive_locations</c>: provider, account endpoint, logical connection name, container) by id and holds only
/// the object's path from its stream. A read, a restore and a delete compare every row's location with
/// <see cref="ConfiguredLocation"/> first and throw <see cref="ArchiveLocationMismatchException"/> on any difference,
/// before a request reaches storage, and a write of a stream whose objects are recorded elsewhere is refused the same
/// way, so a stream never spans two locations; the deletion queue is drained only for the configured location. A record
/// never redirects an operation, and nothing is deleted outside the configured location. Locations are compared in
/// normalized form (#2141). Where infrastructure controls the location, a service sets
/// <see cref="ArchiveObjectStoreSettings.LocationMismatch"/> to Warning or Info (the operation goes ahead in the configured
/// location and the mismatch is logged at that level) or Ignore (no comparison, no log).
/// </para>
/// <para>
/// Nothing stored changed when the coordinator moved out of the storage package (#2503): the locator, the object names,
/// the manifest and location rows and every SQL function are the ones the Azure Blob store wrote, so archives written
/// before stay readable and an instance of the previous release keeps working beside this one during a rolling deploy.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/archive-store#object-stores-and-the-coordinator</docs>
/// <docs>operations/deployment/restoring-an-environment-with-an-archive#why-it-is-consistent</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveCoordinatorTests.cs</tests>
/// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs</tests>
/// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreImmutabilityTests.cs</tests>
/// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreDeleteAfterTests.cs</tests>
public sealed partial class PostgresObjectArchiveStore : IArchiveObjectCoordinator {
  /// <summary>
  /// The name of the object that claims a container for one database (#2367): written create-only by the first write,
  /// holding the database's <c>archive_database_id</c>, and never updated. Only the orphan sweep depends on it.
  /// </summary>
  public const string OWNER_MARKER_NAME = "whizbang-archive-owner";

  /// <summary>Why an orphan sweep refused to run: the <c>reason</c> tag of the refusal metric and the log.</summary>
  public static class SweepRefusal {
    /// <summary>The database never wrote to the configured location, so it names nothing there.</summary>
    public const string UNKNOWN_LOCATION = "unknown_location";

    /// <summary>The container's owner marker names another database.</summary>
    public const string FOREIGN_MARKER = "foreign_marker";

    /// <summary>The container has no owner marker this database could claim, or its marker could not be read.</summary>
    public const string MARKER_UNCLAIMABLE = "marker_unclaimable";
  }

  // The emit chains', the direct append's and the table store's per-stream key (262), so nothing is appended to a
  // stream while its archive moves, and a restore or delete never interleaves with a write of the same stream.
  private const string STREAM_LOCK_PREFIX = "wh_event_store:";

  private const string STAGED_COLUMNS =
    "event_id, stream_id, version, event_type, event_data::text, metadata::text, scope::text, aggregate_id, aggregate_type, " +
    "created_at, flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, " +
    "derivation_fingerprint";

  private readonly PostgresArchiveConnection _database;
  private readonly IArchiveObjectStore _objects;
  private readonly int _quality;
  private readonly int _maxEventsPerChunk;
  private readonly PostgresTableArchiveStore _table;
  private readonly string _prefix;
  private readonly ILogger _logger;
  private readonly ArchiveLocationMismatchHandling _onMismatch;
  private readonly TimeSpan? _deleteAfter;
  private readonly TimeProvider _clock;
  private int _containerReady;
  private long _lastSweepTicks = long.MinValue;
  // #2708: where the position read-back's walk continues; null starts it over. One reference, swapped whole.
  private IndexCursor? _indexAfter;

  private sealed record IndexCursor(Guid Stream, long FirstVersion);

  // Reads, restores and deletes look the configured location up and never create it; a write creates it.
  private const bool CREATE = true;
  private const bool LOOK_UP = false;

  /// <summary>Creates the coordinator.</summary>
  /// <param name="database">The service's database, where the manifest and the staged rows live.</param>
  /// <param name="objects">The object store the archive is written through; its settings set the quality, the chunk size,
  /// the location check and the deletion delay.</param>
  /// <param name="logger">Logs each outcome, and each object a restore or delete could not remove.</param>
  /// <param name="timeProvider">The clock a deletion delay and the orphan sweep measure age on; the system clock when
  /// <see langword="null"/>.</param>
  /// <param name="metrics">Where the orphan sweep counts its refusals, or <see langword="null"/>.</param>
  /// <exception cref="ArgumentOutOfRangeException">The store's settings are ones the coordinator cannot run with
  /// (<see cref="ArchiveObjectStoreSettings.Refusal"/>), a location-mismatch handling that is not defined included.</exception>
  /// <exception cref="ArgumentException">The store's location names no endpoint, or a connection name that is empty or
  /// whitespace, or contains <c>;</c> or <c>=</c>.</exception>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveCoordinatorTests.cs:Coordinator_RefusesSettingsAndLocationsItCannotRunWithAsync</tests>
  public PostgresObjectArchiveStore(
      PostgresArchiveConnection database,
      IArchiveObjectStore objects,
      ILogger<PostgresObjectArchiveStore>? logger = null,
      TimeProvider? timeProvider = null,
      ArchiveSweepMetrics? metrics = null) {
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(objects);
    var settings = objects.Settings;
    if (settings.Refusal() is { } refusal) {
      throw new ArgumentOutOfRangeException(nameof(objects), refusal);
    }
    var location = objects.Location;
    if (string.IsNullOrWhiteSpace(location.Endpoint)) {
      throw new ArgumentException("The archive object store's location names no endpoint, so its records could not be checked.", nameof(objects));
    }
    if (!_isLogicalName(location.ConnectionName)) {
      // Never echoed: a value that looks like a connection string may be one.
      throw new ArgumentException("ConnectionName is a logical name: not empty, and without ';' or '='.", nameof(objects));
    }
    _database = database;
    _objects = objects;
    _quality = settings.CompressionLevel;
    _maxEventsPerChunk = settings.MaxEventsPerChunk;
    _table = new PostgresTableArchiveStore(database.Open, database.Schema);
    _prefix = database.Schema is null ? string.Empty : "\"" + database.Schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\".";
    _logger = logger ?? (ILogger)NullLogger.Instance;
    _onMismatch = settings.LocationMismatch;
    _deleteAfter = settings.DeleteAfter;
    _clock = timeProvider ?? TimeProvider.System;
    Metrics = metrics;
    // #2141: the pin is stored and compared normalized, so the same location written another way is not a mismatch.
    ConfiguredLocation = location.Normalize();
  }

  /// <summary>
  /// The location this coordinator reads, restores, deletes and writes in: its object store's
  /// (<see cref="IArchiveObjectStore.Location"/>), named by the store's configuration and never a key, a signature or a
  /// connection string. Every archive record is checked against it.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#archive-locations</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveCoordinatorTests.cs</tests>
  public ArchiveLocation ConfiguredLocation { get; }

  /// <inheritdoc />
  public IArchiveObjectStore Objects => _objects;

  /// <summary>The clock a deletion delay and the orphan sweep measure age on.</summary>
  internal TimeProvider Clock => _clock;

  /// <summary>Where the sweep counts its refusals, when the host registers <c>WhizbangMetrics</c>.</summary>
  internal ArchiveSweepMetrics? Metrics { get; }

  /// <summary>
  /// Acknowledges that the objects of a location now live where this store is configured (a database copied or
  /// restored to another environment, disaster recovery to another account, a container renamed): the location row
  /// <paramref name="fromLocationId"/> is updated to <see cref="ConfiguredLocation"/>, or, when that location already
  /// exists, its records join it. No record's path is rewritten and no object is moved or deleted; copy the objects
  /// first if they are not there yet.
  /// </summary>
  /// <param name="fromLocationId">The location to repoint: <see cref="ArchiveLocationMismatchException.RecordedLocationId"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The id of the location the records now name.</returns>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromLocationId"/> is below 1.</exception>
  /// <exception cref="ArgumentException">No location has the id <paramref name="fromLocationId"/>.</exception>
  /// <docs>fundamentals/events/archive-store#repointing-an-environment</docs>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:RepointLocation_MakesAMismatchedDatabaseConsistent_ForAnotherContainerAsync</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:RepointLocation_AfterTheCopyArchivedItsOwnStreams_MergesTheSourceLocationAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveCoordinatorTests.cs:RepointLocation_RefusesAnIdThatCannotNameARow_AndOneNoRowHasAsync</tests>
  public async Task<long> RepointLocationAsync(long fromLocationId, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfLessThan(fromLocationId, 1);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand($"SELECT {_prefix}wh_repoint_archive_location($1, $2, $3, $4, $5)", connection);
    command.Parameters.AddWithValue(fromLocationId);
    _addLocation(command, ConfiguredLocation);
    var location = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long?
      ?? throw new ArgumentException($"No archive location {fromLocationId} exists to repoint.", nameof(fromLocationId));
    LogRepoint(_logger, fromLocationId, location, ConfiguredLocation.ToString());
    return location;
  }

  /// <summary>
  /// The locator a stream's tombstone records: <c>{provider}://{stream}?codec=brotli&amp;format=1</c>, with the object
  /// store's provider name (<c>azure-blob</c> for Azure Blob Storage, as before #2503). It says which store archived the
  /// stream and names no container or account, so it never goes stale when a location is repointed: each object is found
  /// by its manifest row's location and path from the stream (#2137), in <see cref="ConfiguredLocation"/> only.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <returns>The locator.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveCoordinatorTests.cs</tests>
  public ArchiveLocator LocatorFor(Guid streamId) =>
    new(ConfiguredLocation.Provider, streamId.ToString("D"), ArchiveCompression.Brotli);

  // Not empty or whitespace (it would normalize to nothing), without ';' or '=' (#2141).
  private static bool _isLogicalName(string? name) => !string.IsNullOrWhiteSpace(name) && name.IndexOfAny([';', '=']) < 0;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Write_WholeStream_ThenRead_ReturnsTheEventsByteIdenticalInVersionOrderAsync</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Write_TheUploadFails_TheStreamStaysFullyHot_AndNothingIsListedAsync</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Write_ACrashAfterTheUploadBeforeTheCommit_IsRetriedWithoutADuplicateAsync</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Write_OfAStreamWhoseObjectsAreElsewhere_ThrowsTheMismatch_AndWritesNothing_UntilRepointedAsync</tests>
  /// <exception cref="ArchiveLocationMismatchException">The stream's earlier objects are recorded in a location other
  /// than <see cref="ConfiguredLocation"/>; nothing is written.</exception>
  public async Task<ArchiveWriteResult> WriteAsync(ArchiveBatch batch, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(batch);
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    // #2137: a stream never spans two locations. One whose objects are recorded anywhere but the configured location is
    // refused before anything moves and before any request reaches storage, under the stream's lock (the same key
    // wh_archive_stream takes, so a restore or delete cannot change its manifest in between).
    await _lockStreamAsync(connection, transaction, batch.StreamId, cancellationToken).ConfigureAwait(false);
    var recorded = await _manifestAsync(connection, transaction, batch.StreamId, fromVersion: 0, cancellationToken).ConfigureAwait(false);
    await _checkLocationAsync(connection, transaction, batch.StreamId, "write", recorded, cancellationToken).ConfigureAwait(false);
    await _ensureLocationAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

    var moved = await _moveIntoStagingAsync(connection, transaction, batch, cancellationToken).ConfigureAwait(false);
    if (!moved.Archived) {
      // A refusal, nothing to archive, or debug mode: nothing moved, and the transaction ends with nothing to keep.
      LogWrite(_logger, batch.StreamId, batch.ThroughVersion, moved.Status, 0, 0);
      return moved;
    }

    var location = (long)(await _locationScalarAsync(connection, transaction, CREATE, cancellationToken).ConfigureAwait(false))!;
    var objects = await _uploadStagedAsync(connection, transaction, batch.StreamId, cancellationToken).ConfigureAwait(false);
    await _recordManifestAsync(connection, transaction, batch.StreamId, location, objects, moved.OriginGeneration, cancellationToken)
      .ConfigureAwait(false);
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

    LogWrite(_logger, batch.StreamId, batch.ThroughVersion, moved.Status, moved.EventsArchived, objects.Count);
    return moved with { Locator = LocatorFor(batch.StreamId) };
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Write_WholeStream_ThenRead_ReturnsTheEventsByteIdenticalInVersionOrderAsync</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Read_EventsTheTableStoreArchived_ComeBackInVersionOrderWithTheObjectsAsync</tests>
  public async IAsyncEnumerable<ArchivedEvent> ReadAsync(
      Guid streamId, long fromVersion = 0, [EnumeratorCancellation] CancellationToken cancellationToken = default) {
    // Objects first, then rows the table store holds. Every archive takes a stream's lowest hot versions, and every
    // write of this store moves the table store's rows into its objects, so a row still in the table is either the
    // whole archive (written before this store was registered) or above every object (written since, through the
    // coordinator's own archiving truncate). Either way this order is version order.
    await foreach (var archived in _readObjectsAsync(streamId, fromVersion, cancellationToken).ConfigureAwait(false)) {
      yield return archived;
    }
    await foreach (var archived in _table.ReadAsync(streamId, fromVersion, cancellationToken).ConfigureAwait(false)) {
      yield return archived;
    }
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Restore_PutsTheStreamBackExactly_AndRemovesItsObjectsAsync</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Restore_AVersionConflict_KeepsTheArchiveAndItsObjectsAsync</tests>
  public async Task<ArchiveRestoreResult> RestoreAsync(Guid streamId, CancellationToken cancellationToken = default) {
    List<ManifestRow> objects;
    ArchiveRestoreResult result;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
      await _lockStreamAsync(connection, transaction, streamId, cancellationToken).ConfigureAwait(false);
      objects = await _manifestAsync(connection, transaction, streamId, fromVersion: 0, cancellationToken).ConfigureAwait(false);
      await _checkLocationAsync(connection, transaction, streamId, "restore", objects, cancellationToken).ConfigureAwait(false);
      foreach (var row in objects) {
        var lines = await _downloadAsync(streamId, row, cancellationToken).ConfigureAwait(false);
        await _stageAsync(connection, transaction, lines, cancellationToken).ConfigureAwait(false);
      }
      await _executeAsync(connection, transaction, $"DELETE FROM {_prefix}wh_archive_manifest WHERE stream_id = $1", streamId,
        cancellationToken).ConfigureAwait(false);
      result = await _restoreStagedAsync(connection, transaction, streamId, cancellationToken).ConfigureAwait(false);
      if (!string.Equals(result.Status, ArchiveStatus.RESTORED, StringComparison.Ordinal)) {
        // version_conflict or nothing_archived: the transaction ends unkept, so the manifest and the objects stay.
        LogRestore(_logger, streamId, result.Status, 0, 0);
        return result;
      }
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
    // The manifest rows' removal queued the objects (269); delete them now, under the stream's lock. One that cannot be
    // deleted stays queued for the maintenance step.
    _ = await _drainAsync(streamId, int.MaxValue, cancellationToken).ConfigureAwait(false);
    LogRestore(_logger, streamId, result.Status, result.EventsRestored, objects.Count);
    return result;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Delete_RemovesTheObjectsAndTheManifest_TheTombstoneStaysAsync</tests>
  public async Task<long> DeleteAsync(Guid streamId, CancellationToken cancellationToken = default) {
    List<ManifestRow> objects;
    long tableEvents;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
      await _lockStreamAsync(connection, transaction, streamId, cancellationToken).ConfigureAwait(false);
      objects = await _manifestAsync(connection, transaction, streamId, fromVersion: 0, cancellationToken).ConfigureAwait(false);
      await _checkLocationAsync(connection, transaction, streamId, "delete", objects, cancellationToken).ConfigureAwait(false);
      await _executeAsync(connection, transaction, $"DELETE FROM {_prefix}wh_archive_manifest WHERE stream_id = $1", streamId,
        cancellationToken).ConfigureAwait(false);
      await using (var command = new NpgsqlCommand($"SELECT {_prefix}wh_delete_stream_archive($1)", connection, transaction)) {
        command.Parameters.AddWithValue(streamId);
        tableEvents = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
      }
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
    _ = await _drainAsync(streamId, int.MaxValue, cancellationToken).ConfigureAwait(false);
    var deleted = tableEvents + objects.Sum(o => (long)o.EventCount);
    LogDelete(_logger, streamId, deleted, objects.Count);
    return deleted;
  }

  // ── Writing ──────────────────────────────────────────────────────────────────────────────────────────

  // The location, prepared when it does not exist, and claimed for this database by its owner marker (#2367). A write
  // never depends on the marker: a location another database claimed, or one that cannot be claimed, is logged and the
  // write goes on; only the orphan sweep is refused.
  private async Task _ensureLocationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken) {
    if (Volatile.Read(ref _containerReady) == 0) {
      await _objects.PrepareAsync(cancellationToken).ConfigureAwait(false);
      var databaseId = await _databaseIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
      if (await _claimAsync(databaseId, cancellationToken).ConfigureAwait(false) is { } refusal) {
        LogContainerNotClaimed(_logger, ConfiguredLocation.Container, refusal);
      }
      Volatile.Write(ref _containerReady, 1);
    }
  }

  // ── The owner marker (#2367) ─────────────────────────────────────────────────────────────────────────

  // The id migration 465 gave this database. A copy or a restore of the database carries it; a database migrated on its
  // own has its own.
  private async Task<string> _databaseIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(
      $"SELECT setting_value FROM {_prefix}wh_settings WHERE setting_key = 'archive_database_id'", connection, transaction);
    return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // Claims the container for the database (a create-only marker holding its id), or reads the marker already there and
  // compares. Null when the container is this database's; otherwise why it cannot be shown to be. Never updates a marker.
  private async Task<string?> _claimAsync(string databaseId, CancellationToken cancellationToken) {
    try {
      if (await _objects.PutAsync(OWNER_MARKER_NAME, System.Text.Encoding.UTF8.GetBytes(databaseId), cancellationToken).ConfigureAwait(false)) {
        return null;
      }
      // Claimed already: by this database (an earlier write or process), or by another.
    } catch (ArchiveObjectStoreException ex) {
      LogMarkerUnavailable(_logger, ex, ConfiguredLocation.Container);
      return SweepRefusal.MARKER_UNCLAIMABLE;
    }
    try {
      var owner = System.Text.Encoding.UTF8.GetString(await _objects.GetAsync(OWNER_MARKER_NAME, cancellationToken).ConfigureAwait(false));
      return string.Equals(owner, databaseId, StringComparison.Ordinal) ? null : SweepRefusal.FOREIGN_MARKER;
    } catch (ArchiveObjectStoreException ex) {
      LogMarkerUnavailable(_logger, ex, ConfiguredLocation.Container);
      return SweepRefusal.MARKER_UNCLAIMABLE;
    }
  }

  private void _refuseSweep(string reason) {
    LogSweepRefused(_logger, ConfiguredLocation.Container, reason);
    Metrics?.SweepsRefused.Add(1, new KeyValuePair<string, object?>("reason", reason));
  }

  // wh_archive_stream (262): the guards, the copy into wh_event_archive, the truncate, the generation bump and the
  // tombstone, all inside this transaction. The locator it records is this store's.
  private async Task<ArchiveWriteResult> _moveIntoStagingAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, ArchiveBatch batch, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(
      $"SELECT archive_status, events_archived, last_version, origin_generation FROM {_prefix}wh_archive_stream($1, $2, $3)",
      connection, transaction);
    command.Parameters.AddWithValue(batch.StreamId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)batch.ThroughVersion ?? DBNull.Value });
    command.Parameters.AddWithValue(LocatorFor(batch.StreamId).ToString());
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new ArchiveWriteResult(
      reader.GetString(0),
      reader.GetInt64(1),
      await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt64(2),
      Locator: null,
      reader.GetInt64(3));
  }

  // Every staged row of the stream, in version order, one object per chunk: the batch just moved, and any row the
  // table store archived earlier, so the stream's archive ends in objects only.
  private async Task<List<ManifestRow>> _uploadStagedAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, CancellationToken cancellationToken) {
    var objects = new List<ManifestRow>();
    var chunk = new List<ArchiveChunkLine>(Math.Min(_maxEventsPerChunk, 1024));
    await using var command = new NpgsqlCommand(
      $"SELECT {STAGED_COLUMNS} FROM {_prefix}wh_event_archive WHERE stream_id = $1 ORDER BY version", connection, transaction);
    command.Parameters.AddWithValue(streamId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      chunk.Add(_line(reader));
      if (chunk.Count == _maxEventsPerChunk) {
        objects.Add(await _uploadAsync(streamId, chunk, cancellationToken).ConfigureAwait(false));
        chunk.Clear();
      }
    }
    if (chunk.Count > 0) {
      objects.Add(await _uploadAsync(streamId, chunk, cancellationToken).ConfigureAwait(false));
    }
    return objects;
  }

  private async Task<ManifestRow> _uploadAsync(Guid streamId, List<ArchiveChunkLine> chunk, CancellationToken cancellationToken) {
    var bytes = ArchiveChunk.Encode(chunk, ArchiveCompression.Brotli, _quality);
    var sha256 = ArchiveChunk.Sha256(bytes);
    var name = ArchiveChunk.ObjectName(streamId, chunk[0].Version, chunk[^1].Version, sha256, ArchiveCompression.Brotli);
    var row = new ManifestRow(chunk[0].Version, chunk[^1].Version, chunk.Count, name, bytes.LongLength, sha256, LocationId: null, Recorded: null);
    // #2367: create only. An archived object is written once and never updated, so a database and its storage can be
    // restored to the same point in time: the object store refuses the put when any object already holds the name.
    if (!await _objects.PutAsync(name, bytes, cancellationToken).ConfigureAwait(false)) {
      // The name carries the content hash, so the object already there is these bytes, left by an earlier attempt whose
      // transaction never committed, or by the same events archived before a restore whose delete has not run. It is
      // kept as it is and checked against the bytes this write encoded (the hash covers the length): anything else under
      // the name refuses the write.
      var existing = await _objects.GetAsync(name, cancellationToken).ConfigureAwait(false);
      var existingSha256 = ArchiveChunk.Sha256(existing);
      if (!string.Equals(existingSha256, sha256, StringComparison.Ordinal)) {
        throw ArchiveObjectCorruptedException.ForExistingObject(streamId, name, bytes.LongLength, existing.LongLength, sha256, existingSha256);
      }
    }
    return row;
  }

  // One row per object: its location and its path from the stream (353), never a locator naming a container.
  private async Task _recordManifestAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, long location, List<ManifestRow> objects,
      long originGeneration, CancellationToken cancellationToken) {
    await using (var command = new NpgsqlCommand(
        $"INSERT INTO {_prefix}wh_archive_manifest " +
        "(stream_id, first_version, last_version, event_count, location_id, relative_path, byte_length, sha256, origin_generation) " +
        "SELECT $1, m.first_version, m.last_version, m.event_count, $9, m.relative_path, m.byte_length, m.sha256, $8 " +
        "FROM unnest($2::bigint[], $3::bigint[], $4::int[], $5::text[], $6::bigint[], $7::text[]) " +
        "AS m(first_version, last_version, event_count, relative_path, byte_length, sha256)",
        connection, transaction)) {
      command.Parameters.AddWithValue(streamId);
      command.Parameters.AddWithValue(objects.Select(o => o.FirstVersion).ToArray());
      command.Parameters.AddWithValue(objects.Select(o => o.LastVersion).ToArray());
      command.Parameters.AddWithValue(objects.Select(o => o.EventCount).ToArray());
      command.Parameters.AddWithValue(objects.Select(o => o.RelativePath).ToArray());
      command.Parameters.AddWithValue(objects.Select(o => o.ByteLength).ToArray());
      command.Parameters.AddWithValue(objects.Select(o => o.Sha256).ToArray());
      command.Parameters.AddWithValue(originGeneration);
      command.Parameters.AddWithValue(location);
      _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    // #2701: the position of each event written here, kept against the object that now holds it, so this service still
    // answers a receiver's position request for it once the staged rows are gone.
    await _executeAsync(connection, transaction, $"SELECT {_prefix}_wh_index_archived_event_positions($1)", streamId,
      cancellationToken).ConfigureAwait(false);
    await _executeAsync(connection, transaction, $"DELETE FROM {_prefix}wh_event_archive WHERE stream_id = $1", streamId,
      cancellationToken).ConfigureAwait(false);
    // The same events archived again write the same object names. An earlier restore may have queued those names for
    // deletion; they are live again, so they leave the queue in this transaction, under the stream's lock.
    await using var dequeue = new NpgsqlCommand(
      $"DELETE FROM {_prefix}wh_archive_object_deletions WHERE location_id = $1 AND relative_path = ANY($2)", connection, transaction);
    dequeue.Parameters.AddWithValue(location);
    dequeue.Parameters.AddWithValue(objects.Select(o => o.RelativePath).ToArray());
    _ = await dequeue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // ── Locations (#2137) ────────────────────────────────────────────────────────────────────────────────

  // The configured location's id (353's wh_archive_location_id): created by a write, only looked up otherwise, so a read,
  // restore or delete in a database that never knew this location finds none and refuses every record.
  private async Task<long?> _locationIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) =>
    await _locationScalarAsync(connection, transaction, LOOK_UP, cancellationToken).ConfigureAwait(false) as long?;

  private async Task<object?> _locationScalarAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, bool create, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand($"SELECT {_prefix}wh_archive_location_id($1, $2, $3, $4, $5)", connection, transaction);
    _addLocation(command, ConfiguredLocation);
    command.Parameters.AddWithValue(create);
    return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }

  private static void _addLocation(NpgsqlCommand command, ArchiveLocation location) {
    command.Parameters.AddWithValue(location.Provider);
    command.Parameters.AddWithValue(location.Endpoint!);
    command.Parameters.AddWithValue(location.ConnectionName!);
    command.Parameters.AddWithValue(location.Container);
  }

  // Every row in the configured location, before any request to storage; a row that is not is handled as configured
  // (#2141): Error refuses, naming the first; Warning and Info log once for the operation and go on in the configured
  // location. With Ignore, nothing is compared: the configured location is used as it is.
  private async Task _checkLocationAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid streamId, string operation, List<ManifestRow> objects,
      CancellationToken cancellationToken) {
    if (_onMismatch == ArchiveLocationMismatchHandling.Ignore || objects.Count == 0) {
      return;
    }
    var configured = await _locationIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    var mismatched = objects.FindAll(o => o.LocationId is null || o.LocationId != configured);
    if (mismatched.Count == 0) {
      return;
    }
    var first = mismatched[0];
    if (_onMismatch == ArchiveLocationMismatchHandling.Error) {
      throw new ArchiveLocationMismatchException(streamId, operation, first.LocationId, first.Recorded, ConfiguredLocation);
    }
    var recorded = first.Recorded ?? (object)NO_LOCATION;
    // One method per level, so each stays within the parameter limit; the text is the same apart from the setting's value.
    if (_onMismatch == ArchiveLocationMismatchHandling.Warning) {
      LogMismatchAllowedWarning(_logger, operation, streamId, ConfiguredLocation, mismatched.Count, recorded);
    } else {
      LogMismatchAllowedInfo(_logger, operation, streamId, ConfiguredLocation, mismatched.Count, recorded);
    }
  }

  // The level a mismatch that does not stop the archive is logged at.
  private LogLevel _mismatchLevel => _onMismatch == ArchiveLocationMismatchHandling.Warning ? LogLevel.Warning : LogLevel.Information;

  private const string NO_LOCATION = "no location";

  // ── Reading ──────────────────────────────────────────────────────────────────────────────────────────

  private async IAsyncEnumerable<ArchivedEvent> _readObjectsAsync(
      Guid streamId, long fromVersion, [EnumeratorCancellation] CancellationToken cancellationToken) {
    List<ManifestRow> objects;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      objects = await _manifestAsync(connection, transaction: null, streamId, fromVersion, cancellationToken).ConfigureAwait(false);
      await _checkLocationAsync(connection, transaction: null, streamId, "read", objects, cancellationToken).ConfigureAwait(false);
    }
    foreach (var row in objects) {
      foreach (var line in await _downloadAsync(streamId, row, cancellationToken).ConfigureAwait(false)) {
        if (line.Version >= fromVersion) {
          yield return line.ToArchivedEvent();
        }
      }
    }
  }

  private async Task<List<ManifestRow>> _manifestAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid streamId, long fromVersion, CancellationToken cancellationToken) {
    var rows = new List<ManifestRow>();
    await using var command = new NpgsqlCommand(
      "SELECT m.first_version, m.last_version, m.event_count, m.relative_path, m.byte_length, m.sha256, m.location_id, " +
      "       l.provider, l.account_endpoint, l.connection_name, l.container " +
      $"FROM {_prefix}wh_archive_manifest m LEFT JOIN {_prefix}wh_archive_locations l ON l.location_id = m.location_id " +
      "WHERE m.stream_id = $1 AND m.last_version >= $2 ORDER BY m.first_version",
      connection, transaction);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(fromVersion);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var provider = _textOrNull(reader, 7);
      rows.Add(new ManifestRow(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), _textOrNull(reader, 3), reader.GetInt64(4), reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetInt64(6),
        provider is null ? null : new ArchiveLocation(provider, _textOrNull(reader, 8), _textOrNull(reader, 9), reader.GetString(10))));
    }
    return rows;
  }

  // The object, in the configured container only (its row passed the location check), checked against its manifest row
  // before a byte of it is decoded.
  private async Task<IReadOnlyList<ArchiveChunkLine>> _downloadAsync(Guid streamId, ManifestRow row, CancellationToken cancellationToken) {
    if (!ArchiveChunk.TryReadCompression(row.RelativePath, out var compression)) {
      throw new InvalidDataException($"The archive manifest names '{row.RelativePath}', which is not an object this store wrote.");
    }
    var bytes = await _objects.GetAsync(row.RelativePath, cancellationToken).ConfigureAwait(false);
    var sha256 = ArchiveChunk.Sha256(bytes);
    if (bytes.LongLength != row.ByteLength || !string.Equals(sha256, row.Sha256, StringComparison.Ordinal)) {
      throw new ArchiveObjectCorruptedException(streamId, row.RelativePath, row.ByteLength, bytes.LongLength, row.Sha256, sha256);
    }
    return ArchiveChunk.Decode(bytes, compression);
  }

  // ── Deleting objects no manifest row names ───────────────────────────────────────────────────────

  /// <summary>
  /// Deletes up to <paramref name="maxObjects"/> due objects from the deletion queue (<c>wh_archive_object_deletions</c>,
  /// migration 269): objects a restore, a delete or a stream purge stopped naming. A row goes once storage confirms the
  /// object is gone (a missing object counts); a failed delete stays queued, counts the attempt and waits one minute,
  /// doubling to at most an hour, before the next try. An object whose stream is being archived right now is left for a
  /// later run. Only objects queued in <see cref="ConfiguredLocation"/> are deleted: a row of any other location (a
  /// database copied from another environment, or not yet repointed) stays queued, untouched.
  /// </summary>
  /// <param name="maxObjects">The most objects this call deletes.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many objects were confirmed deleted.</returns>
  /// <docs>fundamentals/events/archive-store#purging-a-stream-archived-to-blob</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveCoordinatorTests.cs</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Purge_QueuesTheObjects_AndTheStepDeletesThemAsync</tests>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreTests.cs:Step_AFailingDelete_StaysQueued_AndIsRetriedAfterItsBackoffAsync</tests>
  public Task<int> DeleteQueuedObjectsAsync(int maxObjects, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfLessThan(maxObjects, 1);
    return _drainAsync(streamId: null, maxObjects, cancellationToken);
  }

  /// <summary>
  /// Records the positions of the events in up to <paramref name="maxObjects"/> objects listed before the archive kept them
  /// (#2701, migration 800): objects an earlier release wrote, or one an instance of the previous release writes during a
  /// rolling deploy (<c>wh_archive_manifest.positions_indexed</c> false). Each object is read and checked like any read,
  /// the position of each event written here with a commit sequence is recorded
  /// (<c>wh_record_archived_event_positions</c>, under the stream's lock), and the object is marked indexed whether it held
  /// such an event or not, so it is read once. Only objects of <see cref="ConfiguredLocation"/> are read; a database that
  /// never wrote there reads nothing. An object a restore or delete removed meanwhile records nothing and is not counted.
  /// The same read also records, for an object listed before migration 908 (<c>carried_indexed</c> false), the received
  /// events it holds without an origin position, which a cut carried before cuts recorded them (#2727,
  /// <c>wh_record_archived_carried_events</c>): once every object of the stream is read they go into
  /// <c>wh_unplaced_carried_events</c> by 801's rule, and the position fill places them into their windows. An object
  /// that owes both is read once.
  /// </summary>
  /// <remarks>
  /// The calls walk the unindexed objects in order from where the previous call stopped, and start over once a call reaches
  /// the end (#2708). An object that cannot be read or fails its check (storage lost or altered it) is logged, counted on
  /// <see cref="ArchiveSweepMetrics.PositionIndexObjectsUnreadable"/> and never marked indexed: the walk passes it, so it
  /// never holds back the objects after it, and reads it again on the next lap. A read that fails while
  /// <paramref name="cancellationToken"/> is canceled stops the call and is not counted.
  /// </remarks>
  /// <param name="maxObjects">The most objects this call reads.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many objects were indexed.</returns>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Index_AnUnreadableObject_IsCounted_NotMarkedIndexed_DoesNotHoldBackTheRest_AndIsReadAgainNextLapAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Index_AFailedReadUnderShutdown_IsNotCounted_AndStopsTheCycleAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs</tests>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-without-a-position-are-placed</docs>
  public async Task<int> IndexArchivedPositionsAsync(int maxObjects, CancellationToken cancellationToken = default) =>
    (await IndexArchivedPositionsBatchAsync(maxObjects, cancellationToken).ConfigureAwait(false)).Indexed;

  // One read of the walk: how many objects it indexed, and whether it reached the end of the pass (the walk starts over on
  // the next read). The maintenance step reads batches until a pass ends or its time budget is spent (#2708).
  internal async Task<(int Indexed, bool PassEnded)> IndexArchivedPositionsBatchAsync(int maxObjects, CancellationToken cancellationToken) {
    ArgumentOutOfRangeException.ThrowIfLessThan(maxObjects, 1);
    var due = new List<DueObject>();
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      if (await _locationIdAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false) is not long location) {
        return (0, true);
      }
      var after = _indexAfter;
      // #2727: the walk also reads the objects whose carried events are not recorded yet, each once for whatever it owes.
      await using var command = new NpgsqlCommand(
        "SELECT stream_id, first_version, last_version, event_count, relative_path, byte_length, sha256, positions_indexed, carried_indexed " +
        $"FROM {_prefix}wh_archive_manifest WHERE location_id = $1 AND (NOT positions_indexed OR NOT carried_indexed) " +
        (after is null ? string.Empty : "AND (stream_id, first_version) > ($3, $4) ") +
        "ORDER BY stream_id, first_version LIMIT $2", connection);
      command.Parameters.AddWithValue(location);
      command.Parameters.AddWithValue(maxObjects);
      if (after is not null) {
        command.Parameters.AddWithValue(after.Stream);
        command.Parameters.AddWithValue(after.FirstVersion);
      }
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        due.Add(new DueObject(reader.GetGuid(0), new ManifestRow(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetString(4),
          reader.GetInt64(5), reader.GetString(6), location, Recorded: null), PositionsOwed: !reader.GetBoolean(7), CarriedOwed: !reader.GetBoolean(8)));
      }
    }
    // The walk's next start: past the last object listed, or the beginning once the listing reached the end.
    var passEnded = due.Count < maxObjects;
    _indexAfter = passEnded ? null : new IndexCursor(due[^1].Stream, due[^1].Row.FirstVersion);
    var indexed = 0;
    foreach (var item in due) {
      IReadOnlyList<ArchiveChunkLine> lines;
      try {
        lines = await _downloadAsync(item.Stream, item.Row, cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
        Metrics?.PositionIndexObjectsUnreadable.Add(1);
        LogPositionIndexUnreadable(_logger, item.Row.RelativePath, item.Stream, ex);
        continue;
      }
      await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
      var positions = item.PositionsOwed && await _recordPositionsAsync(connection, item, lines, cancellationToken).ConfigureAwait(false);
      var carried = item.CarriedOwed && await _recordCarriedAsync(connection, item, lines, cancellationToken).ConfigureAwait(false);
      if (positions || carried) {
        indexed++;
      }
    }
    return (indexed, passEnded);
  }

  /// <summary>
  /// Whether an object of <see cref="ConfiguredLocation"/> still awaits the read-back of its events' positions (#2863): an
  /// object listed before the archive kept positions (<c>wh_archive_manifest.positions_indexed</c> false), which
  /// <see cref="IndexArchivedPositionsAsync"/> has not read yet. Until it has, the origin cannot tell an event it archived
  /// into such an object from one it never wrote, so its position answer says "not placed yet" instead of "unknown". False
  /// when this database never wrote to the location: the read-back reads only there.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True while at least one such object is left to read.</returns>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:PositionsOf_WhileObjectsAwaitTheirPositions_AnEventNotFoundIsNotPlacedYet_NotUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:HasObjectsAwaitingPositions_IsFalse_ForADatabaseThatNeverWroteToTheLocationAsync</tests>
  public async Task<bool> HasObjectsAwaitingPositionsAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    if (await _locationIdAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false) is not long location) {
      return false;
    }
    // A probe of the read-back's partial index (800), empty once every object is read.
    await using var command = new NpgsqlCommand(
      $"SELECT EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest WHERE location_id = $1 AND NOT positions_indexed)", connection);
    command.Parameters.AddWithValue(location);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // #2727: the objects of the configured location the read-back still has to read, for the remaining gauge; none when
  // this database never wrote there. A count over the walk's partial index, empty once caught up.
  internal async Task<long> CountObjectsToIndexAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    if (await _locationIdAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false) is not long location) {
      return 0;
    }
    await using var command = new NpgsqlCommand(
      $"SELECT count(*) FROM {_prefix}wh_archive_manifest WHERE location_id = $1 AND (NOT positions_indexed OR NOT carried_indexed)",
      connection);
    command.Parameters.AddWithValue(location);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // An object the read-back lists: what it still owes, its positions (800), its carried events (908), or both.
  private sealed record DueObject(Guid Stream, ManifestRow Row, bool PositionsOwed, bool CarriedOwed);

  // #2701: the position of each event written here with a commit sequence, recorded under the stream's lock.
  private async Task<bool> _recordPositionsAsync(
      NpgsqlConnection connection, DueObject item, IReadOnlyList<ArchiveChunkLine> lines, CancellationToken cancellationToken) {
    var written = lines
      .Where(line => line.OriginServiceId is null && line.CommitSequence is not null)
      .ToList();
    await using var record = new NpgsqlCommand(
      $"SELECT {_prefix}wh_record_archived_event_positions($1, $2, $3, $4, $5, $6)", connection);
    record.Parameters.AddWithValue(item.Stream);
    record.Parameters.AddWithValue(item.Row.FirstVersion);
    record.Parameters.AddWithValue(written.ConvertAll(l => l.EventId).ToArray());
    record.Parameters.AddWithValue(written.ConvertAll(l => l.CommitSequence!.Value).ToArray());
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = written.ConvertAll(l => l.Scope).ToArray() });
    record.Parameters.AddWithValue(written.ConvertAll(l => l.EventType).ToArray());
    // The function returns a boolean, never null.
    return (bool)(await record.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // #2727: each received event without an origin position, which a cut may have carried before cuts recorded what they
  // carry (801); the function applies the eligibility rule and decides the stream once all its objects are read.
  private async Task<bool> _recordCarriedAsync(
      NpgsqlConnection connection, DueObject item, IReadOnlyList<ArchiveChunkLine> lines, CancellationToken cancellationToken) {
    var received = lines
      .Where(line => line.OriginServiceId is not null && line.OriginCommitSequence is null)
      .ToList();
    await using var record = new NpgsqlCommand(
      $"SELECT indexed FROM {_prefix}wh_record_archived_carried_events($1, $2, $3, $4, $5, $6, $7, $8)", connection);
    record.Parameters.AddWithValue(item.Stream);
    record.Parameters.AddWithValue(item.Row.FirstVersion);
    record.Parameters.AddWithValue(received.ConvertAll(l => l.EventId).ToArray());
    record.Parameters.AddWithValue(received.ConvertAll(l => l.OriginServiceId!.Value).ToArray());
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = received.ConvertAll(l => l.Scope).ToArray() });
    record.Parameters.AddWithValue(received.ConvertAll(l => l.EventType).ToArray());
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = received.ConvertAll(l => l.Flags).ToArray() });
    var receivedAt = received.ConvertAll(l => l.CreatedAt?.ToUniversalTime()).ToArray();
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, Value = receivedAt });
    // The function returns one row, its indexed flag never null.
    return (bool)(await record.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }


  /// <summary>How often the maintenance step sweeps the location for orphaned objects, when a deletion delay is set.</summary>
  public static readonly TimeSpan OrphanSweepInterval = TimeSpan.FromDays(1);

  /// <summary>
  /// Deletes, when <see cref="ArchiveObjectStoreSettings.DeleteAfter"/> is set, every object in the configured location
  /// that no manifest row and no queued deletion names and that storage created at least that long ago: an object
  /// written after the point a database was restored to, or one whose write never committed. Off (no delay), it does
  /// nothing and never reaches storage.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many objects were confirmed deleted.</returns>
  /// <docs>operations/deployment/restoring-an-environment-with-an-archive#the-orphan-sweep</docs>
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreDeleteAfterTests.cs</tests>
  public async Task<int> SweepOrphanedObjectsAsync(CancellationToken cancellationToken = default) {
    if (_deleteAfter is not { } delay) {
      return 0;
    }
    string databaseId;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      // A database that never wrote to the configured location (a copy not yet repointed) names nothing in it, so a sweep
      // would delete every object there: it deletes nothing.
      if (await _locationIdAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false) is null) {
        _refuseSweep(SweepRefusal.UNKNOWN_LOCATION);
        return 0;
      }
      databaseId = await _databaseIdAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }
    // One database per container: a container another database owns, or one this database cannot show it owns, holds
    // objects this database does not name and must not delete.
    if (await _claimAsync(databaseId, cancellationToken).ConfigureAwait(false) is { } refusal) {
      _refuseSweep(refusal);
      return 0;
    }
    var cutoff = _clock.GetUtcNow() - delay;
    var deleted = 0;
    var old = new List<(string Name, Guid Stream)>();
    await foreach (var item in _objects.ListAsync(cancellationToken).ConfigureAwait(false)) {
      if (IsPastDelay(item.CreatedOn, cutoff) && StreamOf(item.Path) is { } stream) {
        old.Add((item.Path, stream));
      }
      if (old.Count == SweepBatchSize) {
        deleted += await _deleteOrphansAsync(old, cancellationToken).ConfigureAwait(false);
        old.Clear();
      }
    }
    deleted += await _deleteOrphansAsync(old, cancellationToken).ConfigureAwait(false);
    LogSweep(_logger, deleted, delay);
    return deleted;
  }

  // The most listed objects the sweep checks against the database in one query: a page of a blob listing.
  internal int SweepBatchSize { get; init; } = 5000;

  private async Task<int> _deleteOrphansAsync(List<(string Name, Guid Stream)> old, CancellationToken cancellationToken) {
    var deleted = 0;
    foreach (var (name, stream) in await _unnamedAsync(old, cancellationToken).ConfigureAwait(false)) {
      if (await _deleteOrphanAsync(name, stream, cancellationToken).ConfigureAwait(false)) {
        deleted++;
      }
    }
    return deleted;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreDeleteAfterTests.cs:Step_SweepsAtMostOncePerInterval_AndOnlyWithADelayAsync</tests>
  public Task<int> SweepOrphanedObjectsIfDueAsync(CancellationToken cancellationToken = default) {
    if (_deleteAfter is null) {
      return Task.FromResult(0);
    }
    var now = _clock.GetUtcNow().UtcTicks;
    var last = Interlocked.Read(ref _lastSweepTicks);
    if (last != long.MinValue && now - last < OrphanSweepInterval.Ticks) {
      return Task.FromResult(0);
    }
    Interlocked.Exchange(ref _lastSweepTicks, now);
    return SweepOrphanedObjectsAsync(cancellationToken);
  }

  // Whether storage created an object at or before the cutoff. An object storage reports no creation time for is never old
  // enough: the sweep cannot show it outlived the delay, so it keeps it.
  internal static bool IsPastDelay(DateTimeOffset? createdOn, DateTimeOffset cutoff) => (createdOn ?? DateTimeOffset.MaxValue) <= cutoff;

  // The stream an object belongs to, when its name is one this store writes ({stream}/{first}-{last}-{sha256}.jsonl.br):
  // anything else in the container is never touched.
  internal static Guid? StreamOf(string name) {
    var slash = name.IndexOf('/', StringComparison.Ordinal);
    return slash > 0 && name.IndexOf('/', slash + 1) < 0 && ArchiveChunk.TryReadCompression(name, out _)
      && Guid.TryParseExact(name.AsSpan(0, slash), "D", out var stream)
      ? stream
      : null;
  }

  // The names among these that no manifest row and no queued deletion names, in any location.
  private async Task<List<(string Name, Guid Stream)>> _unnamedAsync(List<(string Name, Guid Stream)> old, CancellationToken cancellationToken) {
    var unnamed = new List<(string Name, Guid Stream)>();
    if (old.Count == 0) {
      return unnamed;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand(
      "SELECT c.name, c.stream_id FROM unnest($1::text[], $2::uuid[]) AS c(name, stream_id) " +
      $"WHERE NOT EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest m WHERE m.stream_id = c.stream_id AND m.relative_path = c.name) " +
      $"AND NOT EXISTS (SELECT 1 FROM {_prefix}wh_archive_object_deletions q WHERE q.stream_id = c.stream_id AND q.relative_path = c.name)",
      connection);
    command.Parameters.AddWithValue(old.ConvertAll(o => o.Name).ToArray());
    command.Parameters.AddWithValue(old.ConvertAll(o => o.Stream).ToArray());
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      unnamed.Add((reader.GetString(0), reader.GetGuid(1)));
    }
    return unnamed;
  }

  // One orphan, under its stream's lock and only while still unnamed: a write holds that lock from before its upload until
  // its manifest rows commit. A busy lock, or a name a write took meanwhile, leaves the object for a later sweep.
  private async Task<bool> _deleteOrphanAsync(string name, Guid streamId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using (var claim = new NpgsqlCommand(
        "SELECT pg_try_advisory_xact_lock(hashtext($2)) " +
        $"AND NOT EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest WHERE stream_id = $3 AND relative_path = $1) " +
        $"AND NOT EXISTS (SELECT 1 FROM {_prefix}wh_archive_object_deletions WHERE stream_id = $3 AND relative_path = $1)",
        connection, transaction)) {
      claim.Parameters.AddWithValue(name);
      claim.Parameters.AddWithValue(STREAM_LOCK_PREFIX + streamId.ToString("D"));
      claim.Parameters.AddWithValue(streamId);
      if (!(bool)(await claim.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!) {
        return false;
      }
    }
    try {
      _ = await _objects.DeleteAsync(name, cancellationToken).ConfigureAwait(false);
    } catch (ArchiveObjectStoreException ex) {
      LogOrphanNotDeleted(_logger, ex, name, streamId);
      return false;
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return true;
  }

  private async Task<int> _drainAsync(Guid? streamId, int maxObjects, CancellationToken cancellationToken) {
    var due = new List<(string RelativePath, Guid StreamId, long Location)>();
    long? configured = null;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      // With Error, only rows of the configured location are deleted: a database that never knew it (a copy, or one not
      // yet repointed) has nothing to delete here, and every other row stays queued, untouched. With any other handling,
      // every queued object is deleted from the configured container; Warning and Info log how many were queued elsewhere.
      long? only = null;
      if (_onMismatch != ArchiveLocationMismatchHandling.Ignore) {
        configured = await _locationIdAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
        if (_onMismatch == ArchiveLocationMismatchHandling.Error) {
          if (configured is null) {
            return 0;
          }
          only = configured;
        }
      }
      await using var command = new NpgsqlCommand(
        $"SELECT relative_path, stream_id, location_id FROM {_prefix}wh_archive_object_deletions " +
        "WHERE location_id = COALESCE($3, location_id) AND relative_path IS NOT NULL AND next_attempt_at <= NOW() " +
        "AND ($1::uuid IS NULL OR stream_id = $1) AND ($4::timestamptz IS NULL OR queued_at <= $4) " +
        "ORDER BY next_attempt_at, relative_path LIMIT $2",
        connection);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)streamId ?? DBNull.Value });
      command.Parameters.AddWithValue(maxObjects);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)only ?? DBNull.Value });
      // #2367: with a deletion delay, only deletions queued at least that long ago are due.
      object dueBefore = _deleteAfter is { } delay ? _clock.GetUtcNow() - delay : DBNull.Value;
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = dueBefore });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        due.Add((reader.GetString(0), reader.GetGuid(1), reader.GetInt64(2)));
      }
    }
    if (_onMismatch is ArchiveLocationMismatchHandling.Warning or ArchiveLocationMismatchHandling.Info
        && due.Count(d => d.Location != configured) is var elsewhere and > 0) {
      LogQueuedElsewhere(_logger, _mismatchLevel, elsewhere, ConfiguredLocation, _onMismatch);
    }
    var deleted = 0;
    foreach (var (relativePath, stream, location) in due) {
      if (await _deleteQueuedAsync(location, relativePath, stream, cancellationToken).ConfigureAwait(false)) {
        deleted++;
      }
    }
    return deleted;
  }

  // One queued object, under its stream's lock: a write that uploads an object of the same name holds that lock until its
  // manifest row (and the dequeue) commit, so a live object is never deleted. A busy lock, or a row a write already took
  // back, leaves the object for a later run without counting an attempt.
  private async Task<bool> _deleteQueuedAsync(long location, string relativePath, Guid streamId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using (var claim = new NpgsqlCommand(
        "SELECT pg_try_advisory_xact_lock(hashtext($2)) " +
        $"AND EXISTS (SELECT 1 FROM {_prefix}wh_archive_object_deletions WHERE location_id = $3 AND relative_path = $1)",
        connection, transaction)) {
      claim.Parameters.AddWithValue(relativePath);
      claim.Parameters.AddWithValue(STREAM_LOCK_PREFIX + streamId.ToString("D"));
      claim.Parameters.AddWithValue(location);
      if (!(bool)(await claim.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!) {
        return false;
      }
    }
    string sql;
    var confirmed = false;
    string? error = null;
    try {
      // #2367: the provider's one delete, the ordinary one its soft delete covers. An object already gone counts.
      _ = await _objects.DeleteAsync(relativePath, cancellationToken).ConfigureAwait(false);
      confirmed = true;
      sql = $"DELETE FROM {_prefix}wh_archive_object_deletions WHERE relative_path = $1 AND location_id = $2";
    } catch (ArchiveObjectStoreException ex) {
      // The storage error's own message, as the queue row has always recorded it.
      error = ex.InnerException?.Message ?? ex.Message;
      LogObjectNotDeleted(_logger, ex, relativePath, streamId);
      sql = $"UPDATE {_prefix}wh_archive_object_deletions SET attempts = attempts + 1, last_error = $3, " +
        "next_attempt_at = NOW() + LEAST(interval '1 minute' * power(2, attempts), interval '1 hour') " +
        "WHERE relative_path = $1 AND location_id = $2";
    }
    await using (var record = new NpgsqlCommand(sql, connection, transaction)) {
      record.Parameters.AddWithValue(relativePath);
      record.Parameters.AddWithValue(location);
      if (error is not null) {
        record.Parameters.AddWithValue(error);
      }
      _ = await record.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return confirmed;
  }

  // ── Restoring and deleting ───────────────────────────────────────────────────────────────────────────

  private static async Task _lockStreamAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext($1))", connection, transaction);
    command.Parameters.AddWithValue(STREAM_LOCK_PREFIX + streamId.ToString("D"));
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // The object's events back into wh_event_archive, where the table store's restore (262) takes them from.
  private async Task _stageAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<ArchiveChunkLine> lines, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(
      $"INSERT INTO {_prefix}wh_event_archive " +
      "(event_id, stream_id, version, event_type, event_data, metadata, scope, aggregate_id, aggregate_type, created_at, flags, " +
      " commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint) " +
      "SELECT u.event_id, u.stream_id, u.version, u.event_type, u.event_data::jsonb, u.metadata::jsonb, u.scope::jsonb, " +
      "       u.aggregate_id, u.aggregate_type, u.created_at, u.flags, u.commit_sequence, u.origin_service_id, " +
      "       u.origin_commit_sequence, u.insert_order, u.origin_stream_version, u.derivation_fingerprint " +
      "FROM unnest($1::uuid[], $2::uuid[], $3::int[], $4::text[], $5::text[], $6::text[], $7::text[], $8::uuid[], $9::text[], " +
      "            $10::timestamptz[], $11::int[], $12::bigint[], $13::uuid[], $14::bigint[], $15::bigint[], $16::bigint[], $17::int[]) " +
      "AS u(event_id, stream_id, version, event_type, event_data, metadata, scope, aggregate_id, aggregate_type, created_at, " +
      "     flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, " +
      "     derivation_fingerprint) " +
      "ON CONFLICT (event_id) DO NOTHING",
      connection, transaction);
    command.Parameters.AddWithValue(lines.Select(l => l.EventId).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.StreamId).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => checked((int)l.Version)).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.EventType).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.EventData).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.Metadata).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.Scope).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.AggregateId).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.AggregateType).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.CreatedAt).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.Flags).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.CommitSequence).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.OriginServiceId).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.OriginCommitSequence).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.InsertOrder).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.OriginStreamVersion).ToArray());   // #2800
    command.Parameters.AddWithValue(lines.Select(l => l.DerivationFingerprint).ToArray());   // #2832
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private async Task<ArchiveRestoreResult> _restoreStagedAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(
      $"SELECT restore_status, events_restored, origin_generation FROM {_prefix}wh_restore_archived_stream($1)", connection, transaction);
    command.Parameters.AddWithValue(streamId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new ArchiveRestoreResult(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2));
  }

  private static async Task _executeAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    command.Parameters.AddWithValue(streamId);
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static ArchiveChunkLine _line(NpgsqlDataReader reader) =>
    new(
      reader.GetGuid(0),
      reader.GetGuid(1),
      reader.GetInt32(2),
      reader.GetString(3),
      _textOrNull(reader, 4),
      _textOrNull(reader, 5),
      _textOrNull(reader, 6),
      reader.IsDBNull(7) ? null : reader.GetGuid(7),
      _textOrNull(reader, 8),
      reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
      reader.IsDBNull(10) ? null : reader.GetInt32(10),
      reader.IsDBNull(11) ? null : reader.GetInt64(11),
      reader.IsDBNull(12) ? null : reader.GetGuid(12),
      reader.IsDBNull(13) ? null : reader.GetInt64(13),
      reader.IsDBNull(14) ? null : reader.GetInt64(14)) {
      // #2800: the event's origin stream version, carried on the line.
      OriginStreamVersion = reader.IsDBNull(15) ? null : reader.GetInt64(15),
      // #2832: and its derivation fingerprint, so a restored event is compared like a hot one.
      DerivationFingerprint = reader.IsDBNull(16) ? null : reader.GetInt32(16),
    };

  private static string? _textOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  /// <summary>
  /// One manifest row: an object's path from its stream, its version range and event count, what its bytes must hash to,
  /// and its location (id and description), when it names one.
  /// </summary>
  private sealed record ManifestRow(
    long FirstVersion, long LastVersion, int EventCount, string? RelativePath, long ByteLength, string Sha256, long? LocationId,
    ArchiveLocation? Recorded);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive of stream {StreamId} to object storage (through version {ThroughVersion}; none = the whole stream): {Status}, {EventsArchived} event(s) moved in {Objects} object(s)")]
  static partial void LogWrite(ILogger logger, Guid streamId, long? throughVersion, string status, long eventsArchived, int objects);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Restore of stream {StreamId} from object storage: {Status}, {EventsRestored} event(s) back in the hot store, {Objects} object(s) queued for deletion")]
  static partial void LogRestore(ILogger logger, Guid streamId, string status, long eventsRestored, int objects);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Object archive of stream {StreamId} deleted: {EventsDeleted} event(s), {Objects} object(s) queued for deletion; its tombstone stays")]
  static partial void LogDelete(ILogger logger, Guid streamId, long eventsDeleted, int objects);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive object {RelativePath} of stream {StreamId} could not be deleted; it stays queued and is retried after a backoff")]
  static partial void LogObjectNotDeleted(ILogger logger, Exception exception, string relativePath, Guid streamId);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive orphan sweep: {Deleted} object(s) no manifest row or queued deletion names, older than {DeleteAfter}, deleted")]
  static partial void LogSweep(ILogger logger, int deleted, TimeSpan deleteAfter);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Orphaned archive object {RelativePath} of stream {StreamId} could not be deleted; the next sweep tries again")]
  static partial void LogOrphanNotDeleted(ILogger logger, Exception exception, string relativePath, Guid streamId);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive orphan sweep refused for container {Container} ({Reason}): nothing was deleted. The sweep runs only for the database the container's owner marker names; give each database its own container")]
  static partial void LogSweepRefused(ILogger logger, string container, string reason);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive container {Container} is not claimed for this database ({Reason}); archive writes go on, and its orphan sweep is refused. A foreign_marker means another database claimed it first, and its own sweep cannot see this database's objects: give each database its own container")]
  static partial void LogContainerNotClaimed(ILogger logger, string container, string reason);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The owner marker of archive container {Container} could not be written or read")]
  static partial void LogMarkerUnavailable(ILogger logger, Exception exception, string container);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive {Operation} of stream {StreamId} goes ahead in the configured location ({Configured}) although {Count} of its record(s) name another ({Recorded}): the archive's LocationMismatch setting is Warning. Repoint the location to record where the objects are now")]
  static partial void LogMismatchAllowedWarning(
    ILogger logger, string operation, Guid streamId, ArchiveLocation configured, int count, object recorded);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive {Operation} of stream {StreamId} goes ahead in the configured location ({Configured}) although {Count} of its record(s) name another ({Recorded}): the archive's LocationMismatch setting is Info. Repoint the location to record where the objects are now")]
  static partial void LogMismatchAllowedInfo(
    ILogger logger, string operation, Guid streamId, ArchiveLocation configured, int count, object recorded);

  [LoggerMessage(
    Message = "Deleting {Count} queued archive object(s) recorded at another location from the configured location ({Configured}): the archive's LocationMismatch setting is {Handling}")]
  static partial void LogQueuedElsewhere(ILogger logger, LogLevel level, int count, ArchiveLocation configured, ArchiveLocationMismatchHandling handling);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Could not read archived object '{RelativePath}' of stream {StreamId} to record the positions of the events it holds; it stays unindexed and is read again on the next lap (#2708)")]
  static partial void LogPositionIndexUnreadable(ILogger logger, string? relativePath, Guid streamId, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive location {FromLocationId} repointed by an operator to {Configured}; its records now name location {LocationId}")]
  static partial void LogRepoint(ILogger logger, long fromLocationId, long locationId, string configured);
}
