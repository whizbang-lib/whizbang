// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Archival;

namespace Whizbang.Data.Postgres;

// #2970: the two reads a redelivery answer makes of the archive's objects. It sizes the objects it would read from the
// manifest first (no object read), so its budget decides before any byte is fetched; then it reads each one it admitted
// exactly as a read of the stream does: the location check, the primary then each replica in sync, and the checksum.
public sealed partial class PostgresObjectArchiveStore {
  /// <summary>
  /// The stored size of each of <paramref name="objects"/> (by stream and first version), from the manifest. An object no
  /// manifest row names any more (restored or deleted since it was selected) has no entry.
  /// </summary>
  /// <param name="objects">The objects.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each named object's stored byte length.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.Objects.cs</tests>
  internal async Task<Dictionary<(Guid Stream, long FirstVersion), long>> ObjectSizesAsync(
      IReadOnlyCollection<(Guid Stream, long FirstVersion)> objects, CancellationToken cancellationToken) {
    var sizes = new Dictionary<(Guid, long), long>();
    if (objects.Count == 0) {
      return sizes;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    // One primary-key probe per object.
    await using var command = new NpgsqlCommand(
      "SELECT m.stream_id, m.first_version, m.byte_length FROM unnest($1::uuid[], $2::bigint[]) AS k(stream_id, first_version) " +
      $"JOIN {_prefix}wh_archive_manifest m ON m.stream_id = k.stream_id AND m.first_version = k.first_version",
      connection);
    command.Parameters.AddWithValue(objects.Select(o => o.Stream).ToArray());
    command.Parameters.AddWithValue(objects.Select(o => o.FirstVersion).ToArray());
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      sizes[(reader.GetGuid(0), reader.GetInt64(1))] = reader.GetInt64(2);
    }
    return sizes;
  }

  /// <summary>
  /// Reads the archive object of <paramref name="streamId"/> that starts at <paramref name="firstVersion"/>, as a read of
  /// the stream reads it: its record checked against the configured locations, its bytes from the primary or a replica in
  /// sync, checked against the size and hash the manifest recorded. Null when no manifest row names it any more.
  /// </summary>
  /// <param name="streamId">The object's stream.</param>
  /// <param name="firstVersion">The object's first version.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Every line the object holds, or null.</returns>
  /// <exception cref="ArchiveObjectStoreException">Every location that holds it failed, or it does not exist.</exception>
  /// <exception cref="ArchiveObjectCorruptedException">Its bytes fail the manifest's check.</exception>
  /// <exception cref="ArchiveLocationMismatchException">Its record names a location this coordinator is not configured for.</exception>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRedeliverySourceTests.Objects.cs</tests>
  internal async Task<IReadOnlyList<ArchiveChunkLine>?> ReadObjectForRedeliveryAsync(
      Guid streamId, long firstVersion, CancellationToken cancellationToken) {
    ManifestRow? row;
    PlaceStates plan;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      var objects = await _manifestAsync(connection, transaction: null, streamId, firstVersion, cancellationToken).ConfigureAwait(false);
      row = objects.Find(o => o.FirstVersion == firstVersion);
      if (row is null) {
        return null;
      }
      await _checkLocationAsync(connection, transaction: null, streamId, "redeliver", [row], cancellationToken).ConfigureAwait(false);
      plan = await _readPlanAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }
    return await _readObjectAsync(streamId, row, plan, cancellationToken).ConfigureAwait(false);
  }
}
