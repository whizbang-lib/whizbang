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
public sealed partial class PostgresObjectArchiveStore : IArchiveObjectCoordinator, IArchiveReplicaCoordinator {
  /// <summary>
  /// The name of the object that claims a container for one database (#2367): written create-only by the first write,
  /// holding the database's <c>archive_database_id</c>, and never updated. The orphan sweep depends on it, and a container
  /// that lost it while the database records verified copies there is taken to have been emptied or replaced (#2899): its
  /// copies are marked unverified, and committed, before the marker is written again, so the repair step refills it.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.Emptied.cs:ASingleLocationEmptied_IsReportedByTheNextWrite_AndItsCopiesAreUnverifiedAsync</tests>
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
    "derivation_fingerprint, supersede_key, supersede_group, supersede_slot_at, supersede_slot_type, locator_kind, locator_target";

  // How many columns a staged line is read from: what follows them in a read is the read's own.
  private const int STAGED_COLUMN_COUNT = 23;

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
  // #2870: every configured location, the primary first; a single location is one place, exactly as before.
  private readonly Place[] _places;
  private readonly IReadOnlyList<ArchiveReplica> _replicas;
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
      ArchiveSweepMetrics? metrics = null)
    : this(database, objects, [], logger, timeProvider, metrics) {
  }

  /// <summary>Creates the coordinator for an archive written to several locations as replicas (#2870).</summary>
  /// <param name="database">The service's database, where the manifest, the copies and the staged rows live.</param>
  /// <param name="objects">The primary object store: read first, always required. Its settings are the archive's.</param>
  /// <param name="replicas">The other locations the archive is written to, in the order reads fall back to them; empty
  /// for a single location, which behaves exactly as the coordinator of one store.</param>
  /// <param name="logger">Logs each outcome, each fallback and each replica's state change.</param>
  /// <param name="timeProvider">The clock a deletion delay and the orphan sweep measure age on; the system clock when
  /// <see langword="null"/>.</param>
  /// <param name="metrics">Where the sweep, the fallbacks and the replicas' progress are counted, or <see langword="null"/>.</param>
  /// <exception cref="ArgumentOutOfRangeException">The primary store's settings are ones the coordinator cannot run with.</exception>
  /// <exception cref="ArgumentException">A location names no endpoint or no logical connection name, or two configured
  /// locations are the same place (<see cref="ArchiveReplica.RefusalFor"/>).</exception>
  /// <docs>fundamentals/events/archive-store#archive-replicas</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Coordinator_RefusesReplicasThatAreNotAnotherPlace_AndASingleLocationHasNoReplicaWorkAsync</tests>
  public PostgresObjectArchiveStore(
      PostgresArchiveConnection database,
      IArchiveObjectStore objects,
      IReadOnlyList<ArchiveReplica> replicas,
      ILogger<PostgresObjectArchiveStore>? logger = null,
      TimeProvider? timeProvider = null,
      ArchiveSweepMetrics? metrics = null) {
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(objects);
    ArgumentNullException.ThrowIfNull(replicas);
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
    if (ArchiveReplica.RefusalFor(location, replicas) is { } replicaRefusal) {
      throw new ArgumentException(replicaRefusal, nameof(replicas));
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
    _replicas = [.. replicas];
    _places = [
      new Place(objects, ConfiguredLocation, required: true, primary: true),
      .. _replicas.Select(r => new Place(r.Store, r.Location.Normalize(), r.Required, primary: false)),
    ];
    _repairMaxObjects = settings.RepairMaxObjectsPerRun;
    _repairMaxBytes = settings.RepairMaxBytesPerRun;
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
  public Task<long> RepointLocationAsync(long fromLocationId, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfLessThan(fromLocationId, 1);
    return _repointAsync(fromLocationId, ConfiguredLocation, cancellationToken);
  }

  private async Task<long> _repointAsync(long fromLocationId, ArchiveLocation target, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_repoint_archive_location($1, $2, $3, $4, $5)", connection);
    command.Parameters.AddWithValue(fromLocationId);
    _addLocation(command, target);
    var location = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long?
      ?? throw new ArgumentException($"No archive location {fromLocationId} exists to repoint.", nameof(fromLocationId));
    LogRepoint(_logger, fromLocationId, location, target.ToString());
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
  public Task<ArchiveWriteResult> WriteAsync(ArchiveBatch batch, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(batch);
    return _writeAsync(batch, ahead: null, cancellationToken);
  }

  private async Task<ArchiveWriteResult> _writeAsync(ArchiveBatch batch, AheadUpload? ahead, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    // #2137: a stream never spans two locations. One whose objects are recorded anywhere but the configured location is
    // refused before anything moves and before any request reaches storage, under the stream's lock (the same key
    // wh_archive_stream takes, so a restore or delete cannot change its manifest in between).
    await _lockStreamAsync(connection, transaction, batch.StreamId, cancellationToken).ConfigureAwait(false);
    var recorded = await _manifestAsync(connection, transaction, batch.StreamId, fromVersion: 0, cancellationToken).ConfigureAwait(false);
    await _checkLocationAsync(connection, transaction, batch.StreamId, "write", recorded, cancellationToken).ConfigureAwait(false);
    await _ensureReadyAsync(_places[0], connection, transaction, cancellationToken).ConfigureAwait(false);
    if (ahead is not null) {
      await _takeAheadAsync(connection, transaction, ahead, cancellationToken).ConfigureAwait(false);
    }

    var moved = await _moveIntoStagingAsync(connection, transaction, batch, cancellationToken).ConfigureAwait(false);
    if (!moved.Archived) {
      // A refusal, nothing to archive, or debug mode: nothing moved, and the transaction ends with nothing to keep.
      LogWrite(_logger, batch.StreamId, batch.ThroughVersion, moved.Status, 0, 0);
      return moved;
    }

    var location = (long)(await _locationScalarAsync(connection, transaction, CREATE, cancellationToken).ConfigureAwait(false))!;
    // #2870: the primary and every Required replica in sync must take each object, or the archive rolls back and the
    // stream stays live; a Required replica still backfilling takes it when it can; an optional one is left to repair.
    var targets = await _writeTargetsAsync(connection, transaction, location, cancellationToken).ConfigureAwait(false);
    foreach (var target in targets) {
      target.Ahead = ahead;
    }
    var objects = await _uploadStagedAsync(connection, transaction, batch.StreamId, targets, cancellationToken).ConfigureAwait(false);
    await _recordManifestAsync(connection, transaction, batch.StreamId, objects, moved.OriginGeneration, targets, cancellationToken)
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
      var plan = await _readPlanAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
      foreach (var row in objects) {
        var lines = await _readObjectAsync(streamId, row, plan, cancellationToken).ConfigureAwait(false);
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
      // #2980: the restored events name their subjects again, so the erasure cascade reaches the stream.
      await DataProtection.RestoredSubjectIds.FillAsync(connection, transaction, _prefix, streamId, cancellationToken).ConfigureAwait(false);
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
      // #3028 D8: a collective's stream keeps its history while an apply of the collective still needs it: nothing goes,
      // neither the manifest nor an object.
      var dependents = await Collective.CollectiveStreamRetention.DependentsAsync(
        connection, transaction, _prefix, [streamId], cancellationToken).ConfigureAwait(false);
      if (dependents.Count > 0) {
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        LogDeleteRefused(_logger, streamId, dependents.Count, Collective.CollectiveStreamRetention.Describe(dependents));
        return 0;
      }
      objects = await _manifestAsync(connection, transaction, streamId, fromVersion: 0, cancellationToken).ConfigureAwait(false);
      await _checkLocationAsync(connection, transaction, streamId, "delete", objects, cancellationToken).ConfigureAwait(false);
      await _executeAsync(connection, transaction, $"DELETE FROM {_prefix}wh_archive_manifest WHERE stream_id = $1", streamId,
        cancellationToken).ConfigureAwait(false);
      await using (var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_delete_stream_archive($1)", connection, transaction)) {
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
  // #2870: each configured location is prepared and claimed the first time this process writes to it.
  // #2899: the claim may reset the location's records on a connection of its own, so the caller's transaction must hold
  // no lock on the location's row or its copies: an archive write claims before it reads the locations FOR SHARE, and a
  // repair copy claims before it opens its transaction.
  private async Task _ensureReadyAsync(Place place, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) {
    if (Volatile.Read(ref place.Ready) == 0) {
      await place.Store.PrepareAsync(cancellationToken).ConfigureAwait(false);
      var databaseId = await _databaseIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
      if (await _claimAsync(place, databaseId, cancellationToken).ConfigureAwait(false) is { } refusal) {
        LogContainerNotClaimed(_logger, place.Location.Container, refusal);
      }
      Volatile.Write(ref place.Ready, 1);
    }
  }

  // ── The owner marker (#2367) ─────────────────────────────────────────────────────────────────────────

  // The id migration 465 gave this database. A copy or a restore of the database carries it; a database migrated on its
  // own has its own.
  private async Task<string> _databaseIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT setting_value FROM {_prefix}wh_settings WHERE setting_key = 'archive_database_id'", connection, transaction);
    return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // Reads the marker already there and compares, or claims the container for the database (a create-only marker holding
  // its id). Null when the container is this database's; otherwise why it cannot be shown to be. Never updates a marker.
  // The one place a marker is written, so every write, repair and sweep that claims a location also checks it (#2899).
  private async Task<string?> _claimAsync(Place place, string databaseId, CancellationToken cancellationToken) {
    byte[] marker;
    try {
      marker = await place.Store.GetAsync(OWNER_MARKER_NAME, cancellationToken).ConfigureAwait(false);
    } catch (ArchiveObjectStoreException ex) when (ex.NotFound) {
      // #2899: no marker. A container the database records verified copies in has been emptied or replaced (a restore
      // that empties it, a container swapped outside the platform): its records are reset, and committed, before the
      // marker is written again. A crash in between leaves the marker missing, so the next claim only repeats the reset.
      await _resetEmptiedAsync(place, cancellationToken).ConfigureAwait(false);
      try {
        await place.Store.PrepareAsync(cancellationToken).ConfigureAwait(false);
        if (await place.Store.PutAsync(OWNER_MARKER_NAME, System.Text.Encoding.UTF8.GetBytes(databaseId), cancellationToken).ConfigureAwait(false)) {
          return null;
        }
        // Another instance claimed it in between: its marker is read and compared.
        marker = await place.Store.GetAsync(OWNER_MARKER_NAME, cancellationToken).ConfigureAwait(false);
      } catch (ArchiveObjectStoreException claimFailure) {
        LogMarkerUnavailable(_logger, claimFailure, place.Location.Container);
        return SweepRefusal.MARKER_UNCLAIMABLE;
      }
    } catch (ArchiveObjectStoreException ex) when (!cancellationToken.IsCancellationRequested) {
      // A failure under shutdown is thrown, as everywhere in the repair step, not read as a marker that cannot be reached.
      LogMarkerUnavailable(_logger, ex, place.Location.Container);
      return SweepRefusal.MARKER_UNCLAIMABLE;
    }
    return string.Equals(System.Text.Encoding.UTF8.GetString(marker), databaseId, StringComparison.Ordinal) ? null : SweepRefusal.FOREIGN_MARKER;
  }

  // #2899: the location's verified copies become unverified and a replica goes back to backfilling (994), in a
  // transaction of its own that commits before the marker is written. Nothing is reset where the database records no
  // verified copy: a new location, or one already reset by another instance.
  private async Task _resetEmptiedAsync(Place place, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_reset_emptied_archive_location($1, $2, $3, $4, $5)", connection);
    _addLocation(command, place.Location);
    command.Parameters.AddWithValue(!place.Primary);
    var reset = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    if (reset == 0) {
      return;
    }
    LogLocationEmptied(_logger, place.Location, place.Primary, reset);
    Metrics?.LocationCopiesReset.Add(reset,
      new KeyValuePair<string, object?>("container", place.Location.Container),
      new KeyValuePair<string, object?>("endpoint", place.Location.Endpoint));
  }

  private void _refuseSweep(Place place, string reason) {
    LogSweepRefused(_logger, place.Location.Container, reason);
    Metrics?.SweepsRefused.Add(1, new KeyValuePair<string, object?>("reason", reason));
  }

  // wh_archive_stream (262): the guards, the copy into wh_event_archive, the truncate, the generation bump and the
  // tombstone, all inside this transaction. The locator it records is this store's.
  private async Task<ArchiveWriteResult> _moveIntoStagingAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, ArchiveBatch batch, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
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
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, List<WriteTarget> targets, CancellationToken cancellationToken) {
    var objects = new List<ManifestRow>();
    var chunk = new List<ArchiveChunkLine>(Math.Min(_maxEventsPerChunk, 1024));
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {STAGED_COLUMNS} FROM {_prefix}wh_event_archive WHERE stream_id = $1 ORDER BY version", connection, transaction);
    command.Parameters.AddWithValue(streamId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      chunk.Add(_line(reader));
      if (chunk.Count == _maxEventsPerChunk) {
        objects.Add(await _uploadAsync(streamId, chunk, targets, objects.Count, cancellationToken).ConfigureAwait(false));
        chunk.Clear();
      }
    }
    if (chunk.Count > 0) {
      objects.Add(await _uploadAsync(streamId, chunk, targets, objects.Count, cancellationToken).ConfigureAwait(false));
    }
    return objects;
  }

  private async Task<ManifestRow> _uploadAsync(
      Guid streamId, List<ArchiveChunkLine> chunk, List<WriteTarget> targets, int index, CancellationToken cancellationToken) {
    var (name, bytes, sha256) = _encode(streamId, chunk);
    var row = new ManifestRow(chunk[0].Version, chunk[^1].Version, chunk.Count, name, bytes.LongLength, sha256, LocationId: null, Recorded: null);
    foreach (var target in targets) {
      if (target.Failed) {
        continue;
      }
      if (target.Ahead?.Holds(target.Place, name) == true) {
        // #3379: this very object was created here before the transaction began.
        target.Taken.Add(index);
        continue;
      }
      if (target.MustTake) {
        // The primary and every Required replica in sync: a failure rolls the whole archive back.
        _ = await _putVerifiedAsync(target.Place.Store, streamId, name, bytes, sha256, cancellationToken).ConfigureAwait(false);
      } else {
        try {
          _ = await _putVerifiedAsync(target.Place.Store, streamId, name, bytes, sha256, cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is ArchiveObjectStoreException or ArchiveObjectCorruptedException) {
          // #2870: a Required replica still backfilling is not counted toward the quorum; the repair step fills it.
          target.Failed = true;
          LogReplicaWriteSkipped(_logger, ex, target.Place.Location, streamId);
          continue;
        }
      }
      target.Taken.Add(index);
    }
    return row;
  }

  // One object: its bytes, their hash, and the name that carries it.
  private (string Name, byte[] Bytes, string Sha256) _encode(Guid streamId, IReadOnlyList<ArchiveChunkLine> chunk) {
    var bytes = ArchiveChunk.Encode(chunk, ArchiveCompression.Brotli, _quality);
    var sha256 = ArchiveChunk.Sha256(bytes);
    return (ArchiveChunk.ObjectName(streamId, chunk[0].Version, chunk[^1].Version, sha256, ArchiveCompression.Brotli), bytes, sha256);
  }

  // #2367: create only. An archived object is written once and never updated, so a database and its storage can be
  // restored to the same point in time: the object store refuses the put when any object already holds the name.
  private static async Task<bool> _putVerifiedAsync(
      IArchiveObjectStore store, Guid streamId, string name, byte[] bytes, string sha256, CancellationToken cancellationToken) {
    if (await store.PutAsync(name, bytes, cancellationToken).ConfigureAwait(false)) {
      return true;
    }
    // The name carries the content hash, so the object already there is these bytes, left by an earlier attempt whose
    // transaction never committed, or by the same events archived before a restore whose delete has not run. It is
    // kept as it is and checked against the bytes this write encoded (the hash covers the length): anything else under
    // the name refuses the write.
    var existing = await store.GetAsync(name, cancellationToken).ConfigureAwait(false);
    var existingSha256 = ArchiveChunk.Sha256(existing);
    if (!string.Equals(existingSha256, sha256, StringComparison.Ordinal)) {
      throw ArchiveObjectCorruptedException.ForExistingObject(streamId, name, bytes.LongLength, existing.LongLength, sha256, existingSha256);
    }
    return false;
  }

  // One row per object: its location and its path from the stream (353), never a locator naming a container.
  private async Task _recordManifestAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, List<ManifestRow> objects,
      long originGeneration, List<WriteTarget> targets, CancellationToken cancellationToken) {
    // The primary is always the first target: the objects' home location.
    var location = targets[0].LocationId;
    await using (var command = new WhizbangNpgsqlCommand(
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
    // #2870: the home copy is recorded by the manifest's trigger (970); each replica's copy is recorded here.
    var copies = targets.Where(t => !t.Place.Primary).SelectMany(t => t.Taken.Select(i => (t.LocationId, Row: objects[i]))).ToList();
    if (copies.Count > 0) {
      await _recordCopiesAsync(connection, transaction, streamId, copies, cancellationToken).ConfigureAwait(false);
    }
    // The same events archived again write the same object names. An earlier restore may have queued those names for
    // deletion; they are live again, so they leave the queue in this transaction, under the stream's lock, in every
    // location that took them.
    copies.AddRange(objects.Select(o => (location, o)));
    await _dequeueAsync(connection, transaction, copies, cancellationToken).ConfigureAwait(false);
  }

  // Each (location, object) as a verified copy (970), refreshed when one is already recorded.
  private async Task _recordCopiesAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, List<(long LocationId, ManifestRow Row)> copies,
      CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"INSERT INTO {_prefix}wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256) " +
      "SELECT $1, u.first_version, u.location_id, u.relative_path, u.sha256 " +
      "FROM unnest($2::bigint[], $3::bigint[], $4::text[], $5::text[]) AS u(first_version, location_id, relative_path, sha256) " +
      "ON CONFLICT (stream_id, first_version, location_id) DO UPDATE " +
      "SET verified_at = NOW(), copied_at = NOW(), sha256 = EXCLUDED.sha256, relative_path = EXCLUDED.relative_path",
      connection, transaction);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(copies.ConvertAll(c => c.Row.FirstVersion).ToArray());
    command.Parameters.AddWithValue(copies.ConvertAll(c => c.LocationId).ToArray());
    command.Parameters.AddWithValue(copies.ConvertAll(c => c.Row.RelativePath!).ToArray());
    command.Parameters.AddWithValue(copies.ConvertAll(c => c.Row.Sha256).ToArray());
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // Takes each (location, object) back out of the deletion queue: it is live there again.
  private async Task _dequeueAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, List<(long LocationId, ManifestRow Row)> live, CancellationToken cancellationToken) {
    await using var dequeue = new WhizbangNpgsqlCommand(
      $"DELETE FROM {_prefix}wh_archive_object_deletions d USING unnest($1::bigint[], $2::text[]) AS u(location_id, relative_path) " +
      "WHERE d.location_id = u.location_id AND d.relative_path = u.relative_path", connection, transaction);
    dequeue.Parameters.AddWithValue(live.ConvertAll(c => c.LocationId).ToArray());
    dequeue.Parameters.AddWithValue(live.ConvertAll(c => c.Row.RelativePath!).ToArray());
    _ = await dequeue.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // ── Locations (#2137) ────────────────────────────────────────────────────────────────────────────────

  // The configured location's id (353's wh_archive_location_id): created by a write, only looked up otherwise, so a read,
  // restore or delete in a database that never knew this location finds none and refuses every record.
  private async Task<long?> _locationIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) =>
    await _locationScalarAsync(connection, transaction, LOOK_UP, cancellationToken).ConfigureAwait(false) as long?;

  private Task<object?> _locationScalarAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, bool create, CancellationToken cancellationToken) =>
    _locationScalarAsync(connection, transaction, ConfiguredLocation, create, cancellationToken);

  private async Task<object?> _locationScalarAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, ArchiveLocation location, bool create, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_archive_location_id($1, $2, $3, $4, $5)", connection, transaction);
    _addLocation(command, location);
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
    // #2870: a row is in place when any configured location holds it (its home, or a recorded copy).
    var configured = _known(await _lookupIdsAsync(connection, transaction, cancellationToken).ConfigureAwait(false));
    var mismatched = objects.FindAll(o => !_heldIn(o, configured));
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
    PlaceStates plan;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      objects = await _manifestAsync(connection, transaction: null, streamId, fromVersion, cancellationToken).ConfigureAwait(false);
      await _checkLocationAsync(connection, transaction: null, streamId, "read", objects, cancellationToken).ConfigureAwait(false);
      plan = await _readPlanAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }
    foreach (var row in objects) {
      foreach (var line in await _readObjectAsync(streamId, row, plan, cancellationToken).ConfigureAwait(false)) {
        if (line.Version >= fromVersion) {
          yield return line.ToArchivedEvent();
        }
      }
    }
  }

  private async Task<List<ManifestRow>> _manifestAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid streamId, long fromVersion, CancellationToken cancellationToken) {
    var rows = new List<ManifestRow>();
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT m.first_version, m.last_version, m.event_count, m.relative_path, m.byte_length, m.sha256, m.location_id, " +
      "       l.provider, l.account_endpoint, l.connection_name, l.container, " +
      // #2870: the locations holding a copy (970), verified and not.
      $"       ARRAY(SELECT c.location_id FROM {_prefix}wh_archive_object_copies c WHERE c.stream_id = m.stream_id " +
      "             AND c.first_version = m.first_version AND c.verified_at IS NOT NULL), " +
      $"       ARRAY(SELECT c.location_id FROM {_prefix}wh_archive_object_copies c WHERE c.stream_id = m.stream_id " +
      "             AND c.first_version = m.first_version AND c.verified_at IS NULL) " +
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
        provider is null ? null : new ArchiveLocation(provider, _textOrNull(reader, 8), _textOrNull(reader, 9), reader.GetString(10))) {
        Verified = reader.GetFieldValue<long[]>(11),
        Suspect = reader.GetFieldValue<long[]>(12),
      });
    }
    return rows;
  }

  // The object's bytes from one store, checked against its manifest row before a byte of it is decoded.
  private static async Task<byte[]> _downloadAsync(Guid streamId, ManifestRow row, IArchiveObjectStore store, CancellationToken cancellationToken) {
    var bytes = await store.GetAsync(row.RelativePath!, cancellationToken).ConfigureAwait(false);
    var sha256 = ArchiveChunk.Sha256(bytes);
    if (bytes.LongLength != row.ByteLength || !string.Equals(sha256, row.Sha256, StringComparison.Ordinal)) {
      throw new ArchiveObjectCorruptedException(streamId, row.RelativePath!, row.ByteLength, bytes.LongLength, row.Sha256, sha256);
    }
    return bytes;
  }

  // The object, from the configured locations only (its row passed the location check): the primary first, then each
  // replica in sync that holds a copy, in configured order (#2870). A copy missing or failing its check is marked for the
  // repair step and the next location is tried, and the fallback is logged; the last location's failure is thrown. With
  // a single location there is no fallback and nothing is marked: the failure is thrown as before.
  private async Task<IReadOnlyList<ArchiveChunkLine>> _readObjectAsync(
      Guid streamId, ManifestRow row, PlaceStates plan, CancellationToken cancellationToken) {
    if (!ArchiveChunk.TryReadCompression(row.RelativePath, out var compression)) {
      throw new InvalidDataException($"The archive manifest names '{row.RelativePath}', which is not an object this store wrote.");
    }
    var candidates = _candidates(row, plan);
    var next = 0;
    while (true) {
      var (place, id) = candidates[next++];
      try {
        return ArchiveChunk.Decode(await _downloadAsync(streamId, row, place.Store, cancellationToken).ConfigureAwait(false), compression);
      } catch (Exception ex) when (ex is ArchiveObjectStoreException or ArchiveObjectCorruptedException
          && _replicas.Count > 0 && !cancellationToken.IsCancellationRequested) {
        if (id is long held) {
          await _markCopyFailedAsync(streamId, row.FirstVersion, held, cancellationToken).ConfigureAwait(false);
        }
        if (next == candidates.Count) {
          throw;
        }
        LogReplicaFallback(_logger, ex, row.RelativePath, streamId, place.Location, candidates[next].Place.Location);
        Metrics?.ReplicaReadFallbacks.Add(1, new KeyValuePair<string, object?>("container", place.Location.Container));
      }
    }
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
  /// such an event or not, so it is read once. Only objects a configured location holds are read (#2870: homed in the
  /// primary or a replica, or held there as a copy, the rule a read applies), from wherever a copy is; a database that
  /// never wrote to any of them reads nothing. An object a restore or delete removed meanwhile records nothing and is not counted.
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
    PlaceStates plan;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      var configured = _known(await _lookupIdsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false));
      if (configured.Length == 0) {
        return (0, true);
      }
      plan = await _readPlanAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
      var after = _indexAfter ?? _walkStart;
      // #2727: the walk also reads the objects whose carried events are not recorded yet, each once for whatever it owes.
      // #2870: the objects any configured location holds, as a read finds them, read from wherever a verified copy is.
      await using var command = new WhizbangNpgsqlCommand(ReadBackBatchSql, connection);
      command.Parameters.AddWithValue(configured);
      command.Parameters.AddWithValue(maxObjects);
      command.Parameters.AddWithValue(after.Stream);
      command.Parameters.AddWithValue(after.FirstVersion);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        due.Add(new DueObject(reader.GetGuid(0), new ManifestRow(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetString(4),
          reader.GetInt64(5), reader.GetString(6), reader.GetInt64(9), Recorded: null) { Verified = reader.GetFieldValue<long[]>(11) },
          PositionsOwed: !reader.GetBoolean(7), CarriedOwed: !reader.GetBoolean(8), RebuildOwed: reader.GetBoolean(10)));
      }
    }
    // The walk's next start: past the last object listed, or the beginning once the listing reached the end.
    var passEnded = due.Count < maxObjects;
    _indexAfter = passEnded ? null : new IndexCursor(due[^1].Stream, due[^1].Row.FirstVersion);
    var indexed = 0;
    foreach (var item in due) {
      IReadOnlyList<ArchiveChunkLine> lines;
      try {
        lines = await _readObjectAsync(item.Stream, item.Row, plan, cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
        Metrics?.PositionIndexObjectsUnreadable.Add(1);
        LogPositionIndexUnreadable(_logger, item.Row.RelativePath, item.Stream, ex);
        continue;
      }
      await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
      var positions = item.PositionsOwed && await _recordPositionsAsync(connection, item, lines, cancellationToken).ConfigureAwait(false);
      var carried = item.CarriedOwed && await _recordCarriedAsync(connection, item, lines, cancellationToken).ConfigureAwait(false);
      var rebuilt = item.RebuildOwed && await _recordRebuildLinesAsync(connection, item, lines, cancellationToken).ConfigureAwait(false);
      if (positions || carried || rebuilt) {
        indexed++;
      }
    }
    return (indexed, passEnded);
  }

  /// <summary>
  /// Whether an object a configured location holds still awaits the read-back of its events' positions (#2863): an
  /// object listed before the archive kept positions (<c>wh_archive_manifest.positions_indexed</c> false), which
  /// <see cref="IndexArchivedPositionsAsync"/> has not read yet. Until it has, the origin cannot tell an event it archived
  /// into such an object from one it never wrote, so its position answer says "not placed yet" instead of "unknown". The
  /// objects awaited are exactly those the read-back reads (#2870): homed in the primary or a replica, or held in one as a
  /// copy. False when this database never wrote to any configured location: the read-back reads only there.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True while at least one such object is left to read.</returns>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:PositionsOf_WhileObjectsAwaitTheirPositions_AnEventNotFoundIsNotPlacedYet_NotUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:HasObjectsAwaitingPositions_IsFalse_ForADatabaseThatNeverWroteToTheLocationAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.PositionReadBack.cs:PositionsOf_AnObjectHomedInAReplica_AwaitingItsReadBack_IsNotPlacedYet_NotUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.PositionReadBack.cs:PositionReadBack_AnObjectHeldOnlyAsACopyInTheConfiguredLocation_IsAwaited_AndReadBackAsync</tests>
  public async Task<bool> HasObjectsAwaitingPositionsAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var configured = _known(await _lookupIdsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false));
    if (configured.Length == 0) {
      return false;
    }
    // A probe of the read-back's partial index (800, 908), empty once every object is read.
    await using var command = new WhizbangNpgsqlCommand(AwaitingPositionsSql, connection);
    command.Parameters.AddWithValue(configured);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // #2727: the objects the read-back still has to read (#2870: those a configured location holds), for the remaining
  // gauge; none when this database never wrote to any of them. A count over the walk's partial index, empty once caught up.
  internal async Task<long> CountObjectsToIndexAsync(CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var configured = _known(await _lookupIdsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false));
    if (configured.Length == 0) {
      return 0;
    }
    await using var command = new WhizbangNpgsqlCommand(ToReadBackSql, connection);
    command.Parameters.AddWithValue(configured);
    return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // An object the read-back lists: what it still owes, its positions (800), its carried events (908), its lines to a group
  // whose removed rows are rebuilt (1320), or several.
  private sealed record DueObject(Guid Stream, ManifestRow Row, bool PositionsOwed, bool CarriedOwed, bool RebuildOwed);

  // #2701: the position of each event written here with a commit sequence, recorded under the stream's lock.
  private async Task<bool> _recordPositionsAsync(
      NpgsqlConnection connection, DueObject item, IReadOnlyList<ArchiveChunkLine> lines, CancellationToken cancellationToken) {
    var written = lines
      .Where(line => line.OriginServiceId is null && line.CommitSequence is not null)
      .ToList();
    await using var record = new WhizbangNpgsqlCommand(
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
    await using var record = new WhizbangNpgsqlCommand(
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

  // #3074: every line of the object, at the position it held when its cut removed it, for each group whose removed rows
  // are rebuilt from the archive and that needs this stream; the function places each at its epoch and clears the flag.
  private async Task<bool> _recordRebuildLinesAsync(
      NpgsqlConnection connection, DueObject item, IReadOnlyList<ArchiveChunkLine> lines, CancellationToken cancellationToken) {
    await using var record = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_record_removed_rebuild_lines($1, $2, $3, $4, $5, $6, $7, $8)", connection);
    record.Parameters.AddWithValue(item.Stream);
    record.Parameters.AddWithValue(item.Row.FirstVersion);
    record.Parameters.AddWithValue(lines.Select(l => l.EventId).ToArray());
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = lines.Select(l => l.OriginServiceId).ToArray() });
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = lines.Select(l => l.Scope).ToArray() });
    record.Parameters.AddWithValue(lines.Select(l => l.EventType).ToArray());
    record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = lines.Select(l => l.Flags).ToArray() });
    record.Parameters.Add(new NpgsqlParameter {
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint,
      Value = lines.Select(l => l.OriginServiceId is null ? l.CommitSequence : l.OriginCommitSequence).ToArray(),
    });
    // The function returns a boolean, never null.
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
    long?[] ids;
    string? databaseId = null;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      ids = await _lookupIdsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
      if (_known(ids).Length > 0) {
        databaseId = await _databaseIdAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
      }
    }
    var cutoff = _clock.GetUtcNow() - delay;
    var deleted = 0;
    var swept = false;
    // #2870: every configured location is swept on its own terms: known to this database, and claimed for it.
    for (var i = 0; i < _places.Length; i++) {
      var place = _places[i];
      // A database that never wrote to a location (a copy not yet repointed) names nothing in it, so a sweep would delete
      // every object there: it deletes nothing.
      if (ids[i] is null) {
        _refuseSweep(place, SweepRefusal.UNKNOWN_LOCATION);
        continue;
      }
      // One database per container: a container another database owns, or one this database cannot show it owns, holds
      // objects this database does not name and must not delete.
      if (await _claimAsync(place, databaseId!, cancellationToken).ConfigureAwait(false) is { } refusal) {
        _refuseSweep(place, refusal);
        continue;
      }
      swept = true;
      deleted += await _sweepPlaceAsync(place, cutoff, cancellationToken).ConfigureAwait(false);
    }
    if (swept) {
      LogSweep(_logger, deleted, delay);
    }
    return deleted;
  }

  private async Task<int> _sweepPlaceAsync(Place place, DateTimeOffset cutoff, CancellationToken cancellationToken) {
    var deleted = 0;
    var old = new List<(string Name, Guid Stream)>();
    await foreach (var item in place.Store.ListAsync(cancellationToken).ConfigureAwait(false)) {
      if (IsPastDelay(item.CreatedOn, cutoff) && StreamOf(item.Path) is { } stream) {
        old.Add((item.Path, stream));
      }
      if (old.Count == SweepBatchSize) {
        deleted += await _deleteOrphansAsync(place, old, cancellationToken).ConfigureAwait(false);
        old.Clear();
      }
    }
    return deleted + await _deleteOrphansAsync(place, old, cancellationToken).ConfigureAwait(false);
  }

  // The most listed objects the sweep checks against the database in one query: a page of a blob listing.
  internal int SweepBatchSize { get; init; } = 5000;

  private async Task<int> _deleteOrphansAsync(Place place, List<(string Name, Guid Stream)> old, CancellationToken cancellationToken) {
    var deleted = 0;
    foreach (var (name, stream) in await _unnamedAsync(old, cancellationToken).ConfigureAwait(false)) {
      if (await _deleteOrphanAsync(place, name, stream, cancellationToken).ConfigureAwait(false)) {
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
    await using var command = new WhizbangNpgsqlCommand(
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
  private async Task<bool> _deleteOrphanAsync(Place place, string name, Guid streamId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using (var claim = new WhizbangNpgsqlCommand(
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
      _ = await place.Store.DeleteAsync(name, cancellationToken).ConfigureAwait(false);
    } catch (ArchiveObjectStoreException ex) {
      LogOrphanNotDeleted(_logger, ex, name, streamId);
      return false;
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return true;
  }

  private async Task<int> _drainAsync(Guid? streamId, int maxObjects, CancellationToken cancellationToken) {
    var due = new List<(string RelativePath, Guid StreamId, long Location)>();
    long?[] ids = new long?[_places.Length];
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      // With Error, only rows of the configured locations are deleted, each from its own location (#2870): a database that
      // never knew them (a copy, or one not yet repointed) has nothing to delete here, and every other row stays queued,
      // untouched. With any other handling, every queued object is deleted: from its own location when that is configured,
      // otherwise from the primary location; Warning and Info log how many were queued elsewhere.
      long[]? only = null;
      if (_onMismatch != ArchiveLocationMismatchHandling.Ignore) {
        ids = await _lookupIdsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
        if (_onMismatch == ArchiveLocationMismatchHandling.Error) {
          only = _known(ids);
          if (only.Length == 0) {
            return 0;
          }
        }
      }
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT relative_path, stream_id, location_id FROM {_prefix}wh_archive_object_deletions " +
        "WHERE location_id IS NOT NULL AND ($3::bigint[] IS NULL OR location_id = ANY($3)) AND relative_path IS NOT NULL AND next_attempt_at <= NOW() " +
        "AND ($1::uuid IS NULL OR stream_id = $1) AND ($4::timestamptz IS NULL OR queued_at <= $4) " +
        "ORDER BY next_attempt_at, relative_path LIMIT $2",
        connection);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)streamId ?? DBNull.Value });
      command.Parameters.AddWithValue(maxObjects);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = (object?)only ?? DBNull.Value });
      // #2367: with a deletion delay, only deletions queued at least that long ago are due.
      object dueBefore = _deleteAfter is { } delay ? _clock.GetUtcNow() - delay : DBNull.Value;
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = dueBefore });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        due.Add((reader.GetString(0), reader.GetGuid(1), reader.GetInt64(2)));
      }
    }
    if (_onMismatch is ArchiveLocationMismatchHandling.Warning or ArchiveLocationMismatchHandling.Info
        && due.Count(d => _placeOf(d.Location, ids) is null) is var elsewhere and > 0) {
      LogQueuedElsewhere(_logger, _mismatchLevel, elsewhere, ConfiguredLocation, _onMismatch);
    }
    var deleted = 0;
    foreach (var (relativePath, stream, location) in due) {
      var place = _placeOf(location, ids) ?? _places[0];
      if (await _deleteQueuedAsync(place, location, relativePath, stream, cancellationToken).ConfigureAwait(false)) {
        deleted++;
      }
    }
    return deleted;
  }

  // One queued object, under its stream's lock: a write that uploads an object of the same name holds that lock until its
  // manifest row (and the dequeue) commit, so a live object is never deleted. A busy lock, or a row a write already took
  // back, leaves the object for a later run without counting an attempt.
  private async Task<bool> _deleteQueuedAsync(Place place, long location, string relativePath, Guid streamId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using (var claim = new WhizbangNpgsqlCommand(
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
      _ = await place.Store.DeleteAsync(relativePath, cancellationToken).ConfigureAwait(false);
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
    await using (var record = new WhizbangNpgsqlCommand(sql, connection, transaction)) {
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

  // #2870: the stream's own exclusion, tried (a busy stream is left for a later run), and only while the object is still
  // listed: a write, a restore, a delete and the deletion queue hold the same key, so a replica copy never lands for an
  // object being removed and never races the delete of the same name.
  private async Task<bool> _tryLockListedObjectAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, long firstVersion, CancellationToken cancellationToken) {
    await using var claim = new WhizbangNpgsqlCommand(
      "SELECT pg_try_advisory_xact_lock(hashtext($1)) " +
      $"AND EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest WHERE stream_id = $2 AND first_version = $3)",
      connection, transaction);
    claim.Parameters.AddWithValue(STREAM_LOCK_PREFIX + streamId.ToString("D"));
    claim.Parameters.AddWithValue(streamId);
    claim.Parameters.AddWithValue(firstVersion);
    return (bool)(await claim.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private static async Task _lockStreamAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext($1))", connection, transaction);
    command.Parameters.AddWithValue(STREAM_LOCK_PREFIX + streamId.ToString("D"));
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // The object's events back into wh_event_archive, where the table store's restore (262) takes them from.
  private async Task _stageAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<ArchiveChunkLine> lines, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"INSERT INTO {_prefix}wh_event_archive " +
      "(event_id, stream_id, version, event_type, event_data, metadata, scope, aggregate_id, aggregate_type, created_at, flags, " +
      " commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint, " +
      " supersede_key, supersede_group, supersede_slot_at, supersede_slot_type, locator_kind, locator_target) " +
      "SELECT u.event_id, u.stream_id, u.version, u.event_type, u.event_data::jsonb, u.metadata::jsonb, u.scope::jsonb, " +
      "       u.aggregate_id, u.aggregate_type, u.created_at, u.flags, u.commit_sequence, u.origin_service_id, " +
      "       u.origin_commit_sequence, u.insert_order, u.origin_stream_version, u.derivation_fingerprint, " +
      "       u.supersede_key, u.supersede_group, u.supersede_slot_at, u.supersede_slot_type, u.locator_kind, u.locator_target " +
      "FROM unnest($1::uuid[], $2::uuid[], $3::int[], $4::text[], $5::text[], $6::text[], $7::text[], $8::uuid[], $9::text[], " +
      "            $10::timestamptz[], $11::int[], $12::bigint[], $13::uuid[], $14::bigint[], $15::bigint[], $16::bigint[], $17::int[], " +
      "            $18::text[], $19::text[], $20::bigint[], $21::text[], $22::smallint[], $23::uuid[]) " +
      "AS u(event_id, stream_id, version, event_type, event_data, metadata, scope, aggregate_id, aggregate_type, created_at, " +
      "     flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, " +
      "     derivation_fingerprint, supersede_key, supersede_group, supersede_slot_at, supersede_slot_type, locator_kind, " +
      "     locator_target) " +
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
    // #2435: what makes a superseding copy readable again, and the locator of a copy that gave up its body.
    command.Parameters.AddWithValue(lines.Select(l => l.SupersedeKey).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.SupersedeGroup).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.SupersedeSlotAt).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.SupersedeSlotType).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.LocatorKind).ToArray());
    command.Parameters.AddWithValue(lines.Select(l => l.LocatorTarget).ToArray());
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private async Task<ArchiveRestoreResult> _restoreStagedAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT restore_status, events_restored, origin_generation FROM {_prefix}wh_restore_archived_stream($1)", connection, transaction);
    command.Parameters.AddWithValue(streamId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new ArchiveRestoreResult(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2));
  }

  private static async Task _executeAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(sql, connection, transaction);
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
      // #2435: a superseding copy's key, group and inherited slot, and the locator of a copy that gave up its body.
      SupersedeKey = _textOrNull(reader, 17),
      SupersedeGroup = _textOrNull(reader, 18),
      SupersedeSlotAt = reader.IsDBNull(19) ? null : reader.GetInt64(19),
      SupersedeSlotType = _textOrNull(reader, 20),
      LocatorKind = reader.IsDBNull(21) ? null : reader.GetInt16(21),
      LocatorTarget = reader.IsDBNull(22) ? null : reader.GetGuid(22),
    };

  private static string? _textOrNull(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  /// <summary>
  /// One manifest row: an object's path from its stream, its version range and event count, what its bytes must hash to,
  /// and its location (id and description), when it names one.
  /// </summary>
  private sealed record ManifestRow(
    long FirstVersion, long LastVersion, int EventCount, string? RelativePath, long ByteLength, string Sha256, long? LocationId,
    ArchiveLocation? Recorded) {
    // #2870: the locations holding a verified copy, and those holding a copy that failed its check (970).
    public long[] Verified { get; init; } = [];

    public long[] Suspect { get; init; } = [];
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive of stream {StreamId} to object storage (through version {ThroughVersion}; none = the whole stream): {Status}, {EventsArchived} event(s) moved in {Objects} object(s)")]
  static partial void LogWrite(ILogger logger, Guid streamId, long? throughVersion, string status, long eventsArchived, int objects);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Restore of stream {StreamId} from object storage: {Status}, {EventsRestored} event(s) back in the hot store, {Objects} object(s) queued for deletion")]
  static partial void LogRestore(ILogger logger, Guid streamId, string status, long eventsRestored, int objects);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Deleting the object archive of stream {StreamId} was refused: {Count} apply(ies) of collectives stored on it still need it (#3028 D8): {Dependents}. Purge the stream with ForceCollectiveLoss to remove it anyway and record a loss report")]
  static partial void LogDeleteRefused(ILogger logger, Guid streamId, int count, string dependents);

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

  // #2870: the replicas' log methods, declared with the type's others.

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive replica {Location} registered: {Backfilling} (true: it is filled with every object archived before it was added, and is not read from or counted toward the quorum until it holds them all)")]
  static partial void LogReplicaRegistered(ILogger logger, ArchiveLocation location, bool backfilling);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive replica {Location} did not take an object of stream {StreamId} while it is backfilling; the archive went ahead, and the repair step copies the object onto it")]
  static partial void LogReplicaWriteSkipped(ILogger logger, Exception exception, ArchiveLocation location, Guid streamId);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive object '{RelativePath}' of stream {StreamId} could not be read from {From}; reading it from replica {To}. The copy is marked, and the repair step puts it back")]
  static partial void LogReplicaFallback(ILogger logger, Exception exception, string? relativePath, Guid streamId, ArchiveLocation from, ArchiveLocation to);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive replica {Location} is in sync: it holds a verified copy of every object, and is now read from and counted toward the quorum")]
  static partial void LogReplicaInSync(ILogger logger, ArchiveLocation location);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A source-generated log method: each figure is its own structured field, so an operator can query them; a parameter object would log as one opaque value.")]
  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive location {Location}: primary {Primary}, required {Required}, backfilling {Backfilling}, paused {Paused}; {ObjectsDone} object(s) ({BytesDone} bytes) held, {ObjectsRemaining} object(s) ({BytesRemaining} bytes) to copy")]
  static partial void LogReplicaProgress(ILogger logger, ArchiveLocation location, bool primary, bool required, bool backfilling, bool paused,
    long objectsDone, long bytesDone, long objectsRemaining, long bytesRemaining);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive object '{RelativePath}' of stream {StreamId} could not be read from {Location} to repair a replica; the copy is marked and another is tried")]
  static partial void LogRepairSourceFailed(ILogger logger, Exception exception, string? relativePath, Guid streamId, ArchiveLocation location);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive object '{RelativePath}' of stream {StreamId} cannot be copied onto {Location}: no configured location holds a verified copy. It is tried again on a later run")]
  static partial void LogRepairUnrepairable(ILogger logger, string? relativePath, Guid streamId, ArchiveLocation location);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive location {Location} is unavailable to the repair step; it is tried again on the next run")]
  static partial void LogReplicaUnavailable(ILogger logger, Exception exception, ArchiveLocation location);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive object '{RelativePath}' of stream {StreamId} in {Location} failed its check; it is replaced with a verified copy")]
  static partial void LogReplicaRecopied(ILogger logger, string relativePath, Guid streamId, ArchiveLocation location);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Archive location {Location} (primary {Primary}) has no owner marker, yet the database records {CopiesReset} verified object copies there: its container was emptied or replaced, as a restore that empties it does. The copies are marked unverified, so reads use another location and the repair step copies every object back; a replica is not read until it holds them all again (#2899)")]
  static partial void LogLocationEmptied(ILogger logger, ArchiveLocation location, bool primary, long copiesReset);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive location {Location}: filling paused {Paused}")]
  static partial void LogReplicaPaused(ILogger logger, ArchiveLocation location, bool paused);
}
