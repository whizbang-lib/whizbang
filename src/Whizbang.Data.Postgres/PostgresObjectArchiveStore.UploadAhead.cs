// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Archival;

namespace Whizbang.Data.Postgres;

/// <summary>
/// #3379: a whole stream's objects sent to storage before the transaction that moves the stream, so that uploads overlap
/// and none holds a connection or the stream's lock.
/// </summary>
/// <remarks>
/// <para>
/// The write that follows is the ordinary one, with every guard, and it builds each object again from the rows it moves. It
/// leaves out the upload of one only when three things hold: the object has the same name, which carries the hash of its
/// bytes; this upload created it, rather than finding it there; and, read under the stream's lock, the stream's rows are the
/// very rows this upload read (their <c>xmin</c> and <c>ctid</c>). The last one is what makes the object still there: only
/// a stream that was archived and restored in between can have had its object deleted, and a restore writes new rows. A name
/// already queued for deletion is not sent ahead. Anything else is sent by the write, as before.
/// </para>
/// <para>
/// A stream refused or changed after its upload leaves an object nothing names, as a write that fails between its upload and
/// its commit always did: a retry finds the same bytes under the same name, and the orphan sweep takes it where one runs.
/// What the archive would refuse now is therefore asked first, so a stream the seal gate holds for days is not sent.
/// </para>
/// </remarks>
public sealed partial class PostgresObjectArchiveStore : IArchiveUploadAhead {
  /// <summary>The most events a stream sent ahead may hold; a longer one is written chunk by chunk, as before.</summary>
  internal int UploadAheadMaxEvents { get; init; } = 1000;

  /// <summary>The most body bytes, as the lifecycle ledger counts them, a stream sent ahead may hold.</summary>
  internal long UploadAheadMaxBytes { get; init; } = 8L * 1024 * 1024;

  // Which rows a stream's events are: a row written again, by a restore or an update, has another xmin or ctid.
  private const string ROW_IDENTITY = "es.xmin::text || ':' || es.ctid::text";

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveUploadAheadTests.cs:SentAhead_TheWriteMovesTheStream_AndSendsNothingAgain_AndNoConnectionIsOpenMeanwhileAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveUploadAheadTests.cs:AStreamTheArchiveWouldRefuse_OrPartlyArchived_OrTooLarge_SendsNothingAheadAsync</tests>
  public async Task<ArchiveUpload?> ReadForUploadAsync(Guid streamId, CancellationToken cancellationToken = default) {
    // The first write of the process prepares the location and claims it for this database; nothing is sent there before.
    if (Volatile.Read(ref _places[0].Ready) == 0) {
      return null;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var (lines, rows) = await _hotLinesAsync(connection, streamId, cancellationToken).ConfigureAwait(false);
    if (lines.Count == 0 || lines.Count > UploadAheadMaxEvents) {
      return null;
    }
    List<AheadObject> objects = [.. lines.Chunk(_maxEventsPerChunk).Select(chunk => {
      var (name, bytes, sha256) = _encode(streamId, chunk);
      return new AheadObject(name, bytes, sha256);
    })];
    return await _anyQueuedForDeletionAsync(connection, objects, cancellationToken).ConfigureAwait(false)
      ? null
      : new AheadUpload(streamId, rows, objects, [.. _places.Where(p => p.Primary || (p.Required && Volatile.Read(ref p.Ready) != 0))]);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveUploadAheadTests.cs:AStreamArchivedAndRestoredMeanwhile_IsNotTakenAsSent_SoItsObjectIsThereAsync</tests>
  public Task<ArchiveWriteResult> WriteAsync(ArchiveUpload upload, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(upload);
    return _writeAsync(ArchiveBatch.WholeStream(upload.StreamId), upload as AheadUpload, cancellationToken);
  }

  // The hot stream as the archive would stage it (wh_archive_stream copies these columns as they are), one row past the limit
  // so a longer one shows. No row is read when the archive would refuse the stream, or part of it is archived already, whose
  // rows or location the write has to look at first. The guard is one uncorrelated subquery, evaluated once, before the scan.
  private async Task<(List<ArchiveChunkLine> Lines, string Rows)> _hotLinesAsync(NpgsqlConnection connection, Guid streamId, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT es.event_id, es.stream_id, es.version, es.event_type, eb.event_data::text, eb.metadata::text, es.scope::text, " +
      "es.aggregate_id, es.aggregate_type, es.created_at, es.flags, es.commit_sequence, es.origin_service_id, " +
      "es.origin_commit_sequence, es.insert_order, es.origin_stream_version, es.derivation_fingerprint, " +
      "es.supersede_key, es.supersede_group, es.supersede_slot_at, es.supersede_slot_type, eb.locator_kind, eb.locator_target, " +
      $"{ROW_IDENTITY} " +
      $"FROM {_prefix}wh_event_store es LEFT JOIN {_prefix}wh_event_body eb ON eb.event_id = es.event_id " +
      "WHERE es.stream_id = $1 AND (SELECT " +
      $"NOT EXISTS (SELECT 1 FROM {_prefix}wh_settings s WHERE s.setting_key = 'debug_mode' AND s.setting_value = 'true') " +
      $"AND NOT EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest m WHERE m.stream_id = $1) " +
      $"AND NOT EXISTS (SELECT 1 FROM {_prefix}wh_event_archive a WHERE a.stream_id = $1) " +
      $"AND NOT EXISTS (SELECT 1 FROM {_prefix}wh_stream_lifecycle l WHERE l.stream_id = $1 AND l.approx_bytes > $3) " +
      $"AND NOT {_prefix}_wh_stream_awaits_replay($1) AND NOT {_prefix}_wh_cut_awaits_seal(ARRAY[$1], NULL)) " +
      "ORDER BY es.version LIMIT $2", connection);
    command.Parameters.AddWithValue(streamId);
    command.Parameters.AddWithValue(UploadAheadMaxEvents + 1);
    command.Parameters.AddWithValue(UploadAheadMaxBytes);
    var lines = new List<ArchiveChunkLine>();
    var rows = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      lines.Add(_line(reader));
      rows.Add(reader.GetString(STAGED_COLUMN_COUNT));
    }
    return (lines, string.Join(',', rows));
  }

  // By the queue's own unique index, once per location the database knows.
  private async Task<bool> _anyQueuedForDeletionAsync(NpgsqlConnection connection, List<AheadObject> objects, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT EXISTS (SELECT 1 FROM {_prefix}wh_archive_locations l JOIN {_prefix}wh_archive_object_deletions d " +
      "ON d.location_id = l.location_id AND d.relative_path = ANY($1))", connection);
    command.Parameters.AddWithValue(objects.ConvertAll(o => o.Name).ToArray());
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  // Under the stream's lock: gives each target the names it took ahead, when the stream's rows are the ones that were read.
  private async Task _takeAheadAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, AheadUpload ahead, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT string_agg({ROW_IDENTITY}, ',' ORDER BY es.version) FROM {_prefix}wh_event_store es WHERE es.stream_id = $1", connection, transaction);
    command.Parameters.AddWithValue(ahead.StreamId);
    var rows = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    ahead.StillTheSameRows = string.Equals(rows, ahead.Rows, StringComparison.Ordinal);
  }

  private sealed record AheadObject(string Name, byte[] Bytes, string Sha256);

  /// <summary>A stream's objects for each location that must take them, and which each took.</summary>
  private sealed class AheadUpload(Guid streamId, string rows, List<AheadObject> objects, Place[] places) : ArchiveUpload(streamId) {
    private readonly HashSet<(Place Place, string Name)> _created = [];

    public string Rows { get; } = rows;

    public bool StillTheSameRows { get; set; }

    public bool Holds(Place place, string name) => StillTheSameRows && _created.Contains((place, name));

    public override async Task SendAsync(CancellationToken cancellationToken) {
      foreach (var place in places) {
        try {
          foreach (var item in objects) {
            // False: an object was there already. The write compares it, under the stream's lock.
            if (await place.Store.PutAsync(item.Name, item.Bytes, cancellationToken).ConfigureAwait(false)) {
              _created.Add((place, item.Name));
            }
          }
        } catch (ArchiveObjectStoreException) when (!place.Primary) {
          // Not swallowed: the write sends what this replica did not take, and decides, and logs, whether it may do without.
        }
      }
    }
  }
}
