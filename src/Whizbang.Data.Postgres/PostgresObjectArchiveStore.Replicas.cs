// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Archival;

namespace Whizbang.Data.Postgres;

// #2870: an archive written to several locations as replicas. The primary is place 0; a single location is one place, and
// every path below then does exactly what the coordinator of one store did.
public sealed partial class PostgresObjectArchiveStore {
  private static readonly ArchiveReplicaRepairResult _noRepair = new(0, 0, 0, 0);

  private readonly int _repairMaxObjects;
  private readonly long _repairMaxBytes;
  // Where each place's repair walk continues; null starts it over. One reference per place, swapped whole.
  private RepairCursor?[]? _repairAfter;
  private int _reported;

  /// <summary>The most manifest rows one repair run examines per location: bounds a run's cost whatever the archive's size.</summary>
  internal int RepairScanSize { get; init; } = 1000;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Write_PutsEveryObjectOnThePrimaryAndEveryRequiredReplica_RecordsEachCopy_AndLeavesOptionalOnesToRepairAsync</tests>
  public IReadOnlyList<ArchiveReplica> Replicas => _replicas;

  // One configured location: its store, its normalized location, and whether it is required. Ready is set once this
  // process has prepared and claimed it.
  private sealed class Place(IArchiveObjectStore store, ArchiveLocation location, bool required, bool primary) {
    public IArchiveObjectStore Store { get; } = store;
    public ArchiveLocation Location { get; } = location;
    public bool Required { get; } = required;
    public bool Primary { get; } = primary;
#pragma warning disable S1104, CA1051 // Read and written with Volatile, which needs a field.
    public int Ready;
#pragma warning restore S1104, CA1051
  }

  // The places' location ids (null: not known to this database) and states, aligned with _places.
  private sealed record PlaceStates(long?[] Ids, bool[] Backfilling, bool[] Paused);

  // A location an archive write puts its objects in: must it take them (or the archive rolls back), and which it took.
  private sealed class WriteTarget(Place place, long locationId, bool mustTake) {
    public Place Place { get; } = place;
    public long LocationId { get; } = locationId;
    public bool MustTake { get; } = mustTake;
    public bool Failed { get; set; }
    public List<int> Taken { get; } = [];
  }

  private sealed record RepairCursor(Guid Stream, long FirstVersion);

  private enum CopyOutcome {
    Copied,
    Verified,
    Skipped,
    Unrepairable,
    TargetUnavailable,
  }

  // ── Locations ───────────────────────────────────────────────────────────────────────────────────────

  // Every place's location id by lookup only, never created: a single location makes the one lookup it always made.
  private async Task<long?[]> _lookupIdsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) {
    var ids = new long?[_places.Length];
    ids[0] = await _locationIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    for (var i = 1; i < _places.Length; i++) {
      ids[i] = await _locationScalarAsync(connection, transaction, _places[i].Location, LOOK_UP, cancellationToken).ConfigureAwait(false) as long?;
    }
    return ids;
  }

  private static long[] _known(long?[] ids) => [.. ids.Where(id => id is not null).Select(id => id!.Value)];

  // Whether any of the configured locations holds the row: its home, or a recorded copy.
  private static bool _heldIn(ManifestRow row, long[] configured) =>
    (row.LocationId is long home && configured.Contains(home)) || row.Verified.Any(configured.Contains) || row.Suspect.Any(configured.Contains);

  private Place? _placeOf(long location, long?[] ids) {
    var index = Array.IndexOf(ids, location);
    return index < 0 ? null : _places[index];
  }

  // A filter on one configured location id, or on any of several: one location keeps the equality it always had.
  private static string _locationFilter(long[] configured, string column) =>
    configured.Length == 1 ? $"{column} = $1" : $"{column} = ANY($1)";

  private static void _addLocationFilter(NpgsqlCommand command, long[] configured) {
    if (configured.Length == 1) {
      command.Parameters.AddWithValue(configured[0]);
    } else {
      command.Parameters.AddWithValue(configured);
    }
  }

  // Every place registered (the primary only looked up, as before) with its state. A write holds the rows it reads FOR
  // SHARE until it commits, so a backfill cannot be finished while a write that skipped the replica is in flight.
  private async Task<PlaceStates> _registeredStatesAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, long? primaryId, bool share, CancellationToken cancellationToken) {
    var ids = new long?[_places.Length];
    ids[0] = primaryId ?? await _locationIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    for (var i = 1; i < _places.Length; i++) {
      ids[i] = await _registerAsync(connection, transaction, _places[i], cancellationToken).ConfigureAwait(false);
    }
    return await _statesAsync(connection, transaction, ids, share, cancellationToken).ConfigureAwait(false);
  }

  private async Task<long> _registerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Place place, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(
      $"SELECT replica_location_id, is_backfilling, was_created FROM {_prefix}wh_register_archive_replica($1, $2, $3, $4)",
      connection, transaction);
    _addLocation(command, place.Location);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var id = reader.GetInt64(0);
    var backfilling = reader.GetBoolean(1);
    if (reader.GetBoolean(2)) {
      LogReplicaRegistered(_logger, place.Location, backfilling);
    }
    return id;
  }

  private async Task<PlaceStates> _statesAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, long?[] ids, bool share, CancellationToken cancellationToken) {
    var backfilling = new bool[_places.Length];
    var paused = new bool[_places.Length];
    await using var command = new NpgsqlCommand(
      $"SELECT location_id, backfilling, backfill_paused FROM {_prefix}wh_archive_locations WHERE location_id = ANY($1) " +
      (share ? "ORDER BY location_id FOR SHARE" : string.Empty), connection, transaction);
    command.Parameters.AddWithValue(_known(ids));
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var index = Array.IndexOf(ids, reader.GetInt64(0));
      backfilling[index] = reader.GetBoolean(1);
      paused[index] = reader.GetBoolean(2);
    }
    return new PlaceStates(ids, backfilling, paused);
  }

  // ── Writing ─────────────────────────────────────────────────────────────────────────────────────────

  // The primary, then each Required replica: one in sync must take every object; one still backfilling takes them when
  // it can. An optional replica is left to the repair step, so it never holds an archive up.
  private async Task<List<WriteTarget>> _writeTargetsAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, long primaryId, CancellationToken cancellationToken) {
    var targets = new List<WriteTarget> { new(_places[0], primaryId, mustTake: true) };
    if (_replicas.Count == 0) {
      return targets;
    }
    var states = await _registeredStatesAsync(connection, transaction, primaryId, share: true, cancellationToken).ConfigureAwait(false);
    for (var i = 1; i < _places.Length; i++) {
      var place = _places[i];
      if (!place.Required) {
        continue;
      }
      var target = new WriteTarget(place, states.Ids[i]!.Value, mustTake: !states.Backfilling[i]);
      targets.Add(target);
      if (target.MustTake) {
        await _ensureReadyAsync(place, connection, transaction, cancellationToken).ConfigureAwait(false);
        continue;
      }
      try {
        await _ensureReadyAsync(place, connection, transaction, cancellationToken).ConfigureAwait(false);
      } catch (ArchiveObjectStoreException ex) {
        target.Failed = true;
        LogReplicaWriteSkipped(_logger, ex, place.Location, Guid.Empty);
      }
    }
    return targets;
  }

  // ── Reading ─────────────────────────────────────────────────────────────────────────────────────────

  // The places a read may use, with their states. A single location needs none: it reads the primary, as before.
  private async Task<PlaceStates> _readPlanAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken) {
    if (_replicas.Count == 0) {
      return new PlaceStates([null], [false], [false]);
    }
    var ids = await _lookupIdsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    return await _statesAsync(connection, transaction, ids, share: false, cancellationToken).ConfigureAwait(false);
  }

  // The primary first, then each replica in configured order, of those that hold the row and are not backfilling; a copy
  // that failed its check last. None at all (a mismatch the configuration lets through): the primary, as before.
  private List<(Place Place, long? Id)> _candidates(ManifestRow row, PlaceStates plan) {
    var held = new List<(Place, long?)>();
    var suspect = new List<(Place, long?)>();
    for (var i = 0; i < _places.Length; i++) {
      if (plan.Ids[i] is not long id || (!_places[i].Primary && plan.Backfilling[i])) {
        continue;
      }
      var failed = row.Suspect.Contains(id);
      if (failed) {
        suspect.Add((_places[i], id));
      } else if (row.LocationId == id || row.Verified.Contains(id)) {
        held.Add((_places[i], id));
      }
    }
    held.AddRange(suspect);
    return held.Count > 0 ? held : [(_places[0], null)];
  }

  // A copy that was missing or failed its check: the repair step re-copies it.
  private async Task _markCopyFailedAsync(Guid streamId, long firstVersion, long locationId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await _markCopyFailedAsync(connection, transaction: null, streamId, firstVersion, locationId, cancellationToken).ConfigureAwait(false);
  }

  private async Task _markCopyFailedAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid streamId, long firstVersion, long locationId, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(
      $"UPDATE {_prefix}wh_archive_object_copies SET verified_at = NULL WHERE stream_id = $1 AND first_version = $2 AND location_id = $3",
      connection, transaction);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(firstVersion);
    command.Parameters.AddWithValue(locationId);
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // ── Repair and backfill ─────────────────────────────────────────────────────────────────────────────

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Write_AnOptionalReplicaDown_ArchivesAnyway_AndRepairCatchesItUpOnceItIsBack_VerifyingTheChecksumAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:ReplicaAddedLater_IsBackfilledWithEveryEarlierObject_NotReadOrCountedUntilInSync_ThenIsAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Backfill_IsRateLimited_AndResumesAfterARestart_WithNoObjectCopiedTwiceAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Repair_ACorruptCopy_IsReplacedFromAVerifiedOne_AndEveryCopyEndsIdenticalAsync</tests>
  public async Task<ArchiveReplicaRepairResult> RepairReplicasAsync(CancellationToken cancellationToken = default) {
    if (_replicas.Count == 0) {
      return _noRepair;
    }
    PlaceStates states;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      states = await _registeredStatesAsync(connection, transaction: null, primaryId: null, share: false, cancellationToken).ConfigureAwait(false);
    }
    _repairAfter ??= new RepairCursor?[_places.Length];
    var budget = new RepairBudget(_repairMaxObjects, _repairMaxBytes);
    var inSync = 0;
    for (var i = 0; i < _places.Length; i++) {
      if (states.Ids[i] is not long id || states.Paused[i]) {
        continue;
      }
      var lapEnded = await _repairPlaceAsync(i, id, states, budget, cancellationToken).ConfigureAwait(false);
      if (lapEnded && states.Backfilling[i] && await _finishBackfillAsync(id, cancellationToken).ConfigureAwait(false)) {
        inSync++;
        LogReplicaInSync(_logger, _places[i].Location);
      }
    }
    var progress = await ReplicaProgressAsync(cancellationToken).ConfigureAwait(false);
    Metrics?.RecordReplicaProgress(progress);
    if (Interlocked.Exchange(ref _reported, 1) == 0) {
      foreach (var place in progress) {
        LogReplicaProgress(_logger, place.Location, place.Primary, place.Required, place.Backfilling, place.Paused,
          place.ObjectsDone, place.BytesDone, place.ObjectsRemaining, place.BytesRemaining);
      }
    }
    return new ArchiveReplicaRepairResult(budget.Copied, budget.Bytes, budget.Unrepairable, inSync);
  }

  private sealed class RepairBudget(int maxObjects, long maxBytes) {
    public int Copied { get; private set; }
    public long Bytes { get; private set; }
    public int Unrepairable { get; set; }
    private int _objects;

    // A run always takes one object, so an object larger than the byte budget is still copied, alone.
    public bool Spent => _objects >= maxObjects || Bytes >= maxBytes;

    public void Count(CopyOutcome outcome, long bytes) {
      _objects++;
      if (outcome == CopyOutcome.Copied) {
        Copied++;
        Bytes += bytes;
      } else if (outcome == CopyOutcome.Unrepairable) {
        Unrepairable++;
      }
    }
  }

  // One window of the place's walk: the objects it lacks among the next manifest rows, copied within the budget. Returns
  // whether the walk reached the end with every object it found handled (a lap ended).
  private async Task<bool> _repairPlaceAsync(int target, long targetId, PlaceStates states, RepairBudget budget, CancellationToken cancellationToken) {
    var after = _repairAfter![target];
    var others = _known(states.Ids).Where(id => id != targetId).ToArray();
    var owed = new List<OwedObject>();
    RepairCursor? last = null;
    long seen = 0;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new NpgsqlCommand(
        "WITH w AS (" +
        "  SELECT m.stream_id, m.first_version, m.last_version, m.event_count, m.relative_path, m.byte_length, m.sha256 " +
        $"  FROM {_prefix}wh_archive_manifest m WHERE m.location_id IS NOT NULL AND m.relative_path IS NOT NULL " +
        (after is null ? string.Empty : "  AND (m.stream_id, m.first_version) > ($4, $5) ") +
        "  ORDER BY m.stream_id, m.first_version LIMIT $2), " +
        "x AS (" +
        "  SELECT w.*, count(*) OVER () AS seen, row_number() OVER (ORDER BY w.stream_id DESC, w.first_version DESC) AS from_end, " +
        $"    NOT EXISTS (SELECT 1 FROM {_prefix}wh_archive_object_copies c WHERE c.stream_id = w.stream_id " +
        "      AND c.first_version = w.first_version AND c.location_id = $1 AND c.verified_at IS NOT NULL) AS owed " +
        "  FROM w) " +
        "SELECT x.stream_id, x.first_version, x.last_version, x.event_count, x.relative_path, x.byte_length, x.sha256, x.owed, x.seen, " +
        $"  ARRAY(SELECT c.location_id FROM {_prefix}wh_archive_object_copies c WHERE c.stream_id = x.stream_id " +
        "    AND c.first_version = x.first_version AND c.verified_at IS NOT NULL AND c.location_id = ANY($3)) " +
        "FROM x WHERE x.owed OR x.from_end = 1 ORDER BY x.stream_id, x.first_version",
        connection);
      command.Parameters.AddWithValue(targetId);
      command.Parameters.AddWithValue(RepairScanSize);
      command.Parameters.AddWithValue(others);
      if (after is not null) {
        command.Parameters.AddWithValue(after.Stream);
        command.Parameters.AddWithValue(after.FirstVersion);
      }
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var stream = reader.GetGuid(0);
        var row = new ManifestRow(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetString(4), reader.GetInt64(5),
          reader.GetString(6), LocationId: null, Recorded: null);
        last = new RepairCursor(stream, row.FirstVersion);
        seen = reader.GetInt64(8);
        if (reader.GetBoolean(7)) {
          owed.Add(new OwedObject(stream, row, reader.GetFieldValue<long[]>(9)));
        }
      }
    }
    var handled = after;
    foreach (var item in owed) {
      if (budget.Spent) {
        _repairAfter[target] = handled;
        return false;
      }
      var outcome = await _copyAsync(item, target, targetId, states, cancellationToken).ConfigureAwait(false);
      if (outcome == CopyOutcome.TargetUnavailable) {
        // The location is down: the walk stays where it is and tries again on the next run.
        budget.Unrepairable++;
        _repairAfter[target] = handled;
        return false;
      }
      budget.Count(outcome, item.Row.ByteLength);
      handled = new RepairCursor(item.Stream, item.Row.FirstVersion);
    }
    var ended = seen < RepairScanSize;
    _repairAfter[target] = ended ? null : last;
    return ended;
  }

  private sealed record OwedObject(Guid Stream, ManifestRow Row, long[] Sources);

  // One object onto one place, from a verified copy elsewhere, under its stream's lock and only while the object is still
  // listed: a write, a restore and a delete hold that lock, so a copy is never put for an object they are removing, and
  // the copy and its record land together. A busy lock leaves the object for a later run.
  private async Task<CopyOutcome> _copyAsync(OwedObject item, int target, long targetId, PlaceStates states, CancellationToken cancellationToken) {
    var place = _places[target];
    var sources = Enumerable.Range(0, _places.Length)
      .Where(i => i != target && states.Ids[i] is long id && item.Sources.Contains(id))
      .ToList();
    if (sources.Count == 0) {
      LogRepairUnrepairable(_logger, item.Row.RelativePath, item.Stream, place.Location);
      return CopyOutcome.Unrepairable;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using (var claim = new NpgsqlCommand(
        "SELECT pg_try_advisory_xact_lock(hashtext($1)) " +
        $"AND EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest WHERE stream_id = $2 AND first_version = $3)",
        connection, transaction)) {
      claim.Parameters.AddWithValue(STREAM_LOCK_PREFIX + item.Stream.ToString("D"));
      claim.Parameters.AddWithValue(item.Stream);
      claim.Parameters.AddWithValue(item.Row.FirstVersion);
      if (!(bool)(await claim.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!) {
        return CopyOutcome.Skipped;
      }
    }
    byte[]? bytes = null;
    foreach (var source in sources) {
      try {
        bytes = await _downloadAsync(item.Stream, item.Row, _places[source].Store, cancellationToken).ConfigureAwait(false);
        break;
      } catch (Exception ex) when (ex is ArchiveObjectStoreException or ArchiveObjectCorruptedException && !cancellationToken.IsCancellationRequested) {
        LogRepairSourceFailed(_logger, ex, item.Row.RelativePath, item.Stream, _places[source].Location);
        await _markCopyFailedAsync(connection, transaction, item.Stream, item.Row.FirstVersion, states.Ids[source]!.Value, cancellationToken)
          .ConfigureAwait(false);
      }
    }
    if (bytes is null) {
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
      LogRepairUnrepairable(_logger, item.Row.RelativePath, item.Stream, place.Location);
      return CopyOutcome.Unrepairable;
    }
    CopyOutcome outcome;
    try {
      await _ensureReadyAsync(place, connection, transaction, cancellationToken).ConfigureAwait(false);
      outcome = await _putRepairedAsync(place, item, bytes, cancellationToken).ConfigureAwait(false);
    } catch (ArchiveObjectStoreException ex) when (!cancellationToken.IsCancellationRequested) {
      LogReplicaUnavailable(_logger, ex, place.Location);
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
      return CopyOutcome.TargetUnavailable;
    }
    List<(long LocationId, ManifestRow Row)> copy = [(targetId, item.Row)];
    await _recordCopiesAsync(connection, transaction, item.Stream, copy, cancellationToken).ConfigureAwait(false);
    // A name an earlier restore queued for deletion here is live again.
    await _dequeueAsync(connection, transaction, copy, cancellationToken).ConfigureAwait(false);
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return outcome;
  }

  // Create only, as every write. An object already there with these bytes is verified, not copied; one with other bytes is
  // a copy that failed its check: it is deleted and put again, the one case an object's name is written twice, with the
  // bytes its name's hash names.
  private async Task<CopyOutcome> _putRepairedAsync(Place place, OwedObject item, byte[] bytes, CancellationToken cancellationToken) {
    var name = item.Row.RelativePath!;
    if (await place.Store.PutAsync(name, bytes, cancellationToken).ConfigureAwait(false)) {
      return CopyOutcome.Copied;
    }
    var existing = await place.Store.GetAsync(name, cancellationToken).ConfigureAwait(false);
    if (existing.LongLength == item.Row.ByteLength && string.Equals(ArchiveChunk.Sha256(existing), item.Row.Sha256, StringComparison.Ordinal)) {
      return CopyOutcome.Verified;
    }
    LogReplicaRecopied(_logger, name, item.Stream, place.Location);
    _ = await place.Store.DeleteAsync(name, cancellationToken).ConfigureAwait(false);
    if (!await place.Store.PutAsync(name, bytes, cancellationToken).ConfigureAwait(false)) {
      throw new ArchiveObjectStoreException("put", name, place.Location,
        new InvalidOperationException("Another object took the name between the delete and the put."));
    }
    return CopyOutcome.Copied;
  }

  private async Task<bool> _finishBackfillAsync(long locationId, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand($"SELECT {_prefix}wh_finish_archive_replica_backfill($1)", connection);
    command.Parameters.AddWithValue(locationId);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // ── Progress, pausing, repointing ───────────────────────────────────────────────────────────────────

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:ReplicaAddedLater_IsBackfilledWithEveryEarlierObject_NotReadOrCountedUntilInSync_ThenIsAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Pause_SkipsTheNamedReplica_AndStartResumesItAsync</tests>
  public async Task<IReadOnlyList<ArchiveReplicaProgress>> ReplicaProgressAsync(CancellationToken cancellationToken = default) {
    if (_replicas.Count == 0) {
      return [];
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var states = await _registeredStatesAsync(connection, transaction: null, primaryId: null, share: false, cancellationToken).ConfigureAwait(false);
    long totalObjects;
    long totalBytes;
    await using (var totals = new NpgsqlCommand(
        $"SELECT count(*), COALESCE(sum(byte_length), 0)::bigint FROM {_prefix}wh_archive_manifest WHERE location_id IS NOT NULL", connection)) {
      await using var reader = await totals.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      totalObjects = reader.GetInt64(0);
      totalBytes = reader.GetInt64(1);
    }
    var done = new Dictionary<long, (long Objects, long Bytes)>();
    await using (var held = new NpgsqlCommand(
        $"SELECT c.location_id, count(*), COALESCE(sum(m.byte_length), 0)::bigint FROM {_prefix}wh_archive_object_copies c " +
        $"JOIN {_prefix}wh_archive_manifest m ON m.stream_id = c.stream_id AND m.first_version = c.first_version " +
        "WHERE c.location_id = ANY($1) AND c.verified_at IS NOT NULL AND m.location_id IS NOT NULL GROUP BY c.location_id", connection)) {
      held.Parameters.AddWithValue(_known(states.Ids));
      await using var reader = await held.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        done[reader.GetInt64(0)] = (reader.GetInt64(1), reader.GetInt64(2));
      }
    }
    var progress = new List<ArchiveReplicaProgress>(_places.Length);
    for (var i = 0; i < _places.Length; i++) {
      var (objects, bytes) = states.Ids[i] is long id && done.TryGetValue(id, out var held) ? held : (0L, 0L);
      progress.Add(new ArchiveReplicaProgress(_places[i].Location, _places[i].Primary, _places[i].Required, states.Backfilling[i],
        states.Paused[i], objects, bytes, totalObjects - objects, totalBytes - bytes));
    }
    return progress;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Pause_SkipsTheNamedReplica_AndStartResumesItAsync</tests>
  public async Task<int> SetReplicaBackfillPausedAsync(bool paused, Func<ArchiveLocation, bool>? which = null, CancellationToken cancellationToken = default) {
    if (_replicas.Count == 0) {
      return 0;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var states = await _registeredStatesAsync(connection, transaction: null, primaryId: null, share: false, cancellationToken).ConfigureAwait(false);
    var named = Enumerable.Range(0, _places.Length)
      .Where(i => states.Ids[i] is not null && (which is null || which(_places[i].Location)))
      .ToList();
    await using var command = new NpgsqlCommand(
      $"UPDATE {_prefix}wh_archive_locations SET backfill_paused = $2, replica_state_changed_at = NOW() " +
      "WHERE location_id = ANY($1) AND backfill_paused <> $2 RETURNING location_id", connection);
    command.Parameters.AddWithValue(named.ConvertAll(i => states.Ids[i]!.Value).ToArray());
    command.Parameters.AddWithValue(paused);
    var changed = 0;
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      changed++;
      var location = _places[Array.IndexOf(states.Ids, reader.GetInt64(0))].Location;
      LogReplicaPaused(_logger, location, paused);
    }
    return changed;
  }

  /// <inheritdoc />
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromLocationId"/> is below 1.</exception>
  /// <exception cref="ArgumentException"><paramref name="target"/> is not a configured location, or no location has the id
  /// <paramref name="fromLocationId"/>.</exception>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:AStreamRecordedOnlyOutsideTheConfiguredLocations_IsStillRefused_AndARepointToAReplicaMakesItReadableAsync</tests>
  public Task<long> RepointLocationAsync(long fromLocationId, ArchiveLocation target, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfLessThan(fromLocationId, 1);
    ArgumentNullException.ThrowIfNull(target);
    var normalized = target.Normalize();
    if (!_places.Any(p => p.Location == normalized)) {
      throw new ArgumentException($"{target} is not a configured archive location; a location is only repointed to one.", nameof(target));
    }
    return _repointAsync(fromLocationId, normalized, cancellationToken);
  }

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

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Archive location {Location}: filling paused {Paused}")]
  static partial void LogReplicaPaused(ILogger logger, ArchiveLocation location, bool paused);
}
