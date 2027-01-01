// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// #3035: the stored per-stream digest's reading of the placed children's record (migrations 1192, 1240, 1242). A
/// composite child placed by correspondence keeps the legacy id it is held under, and the stored digest folds that id,
/// while the origin folds its own copy's id. Per bucket, the correction is the XOR that reads each such child under the
/// origin's id instead: a stored digest equal to the origin's once it is applied differs from it only by the placements,
/// a known difference. Reached through <see cref="PostgresArchiveConnection"/>, as the exclusion adjustment is.
/// </summary>
/// <docs>resilience/stream-integrity#a-stored-digest-differing-only-by-placed-children-is-known</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPlacementExplanationTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed class PlacedChildCorrectionStore {
  private readonly PostgresArchiveConnection _database;
  private readonly string _prefix;

  /// <summary>Creates the store over the service's own database.</summary>
  /// <param name="database">How to reach it.</param>
  public PlacedChildCorrectionStore(PostgresArchiveConnection database) {
    ArgumentNullException.ThrowIfNull(database);
    _database = database;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>
  /// Per bucket of <paramref name="originServiceId"/>'s lane, the stored-digest correction of its placed children
  /// (<c>wh_placed_child_stored_corrections</c>): the lanes to XOR into this service's stored digest so each child reads
  /// under the origin's id. The count never changes. A bucket with no placed child is not returned.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="eventTypes">The types compared; null for every type.</param>
  /// <param name="streamIds">The streams compared; null for every stream.</param>
  /// <param name="byStream">Per stream, or per (tenant, type) with the empty stream.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The corrections, each a digest of count 0 keyed by its bucket.</returns>
  public async Task<IReadOnlyList<StreamDigest>> StoredCorrectionsAsync(
      Guid originServiceId, IReadOnlyList<string>? eventTypes, IReadOnlyList<Guid>? streamIds, bool byStream,
      CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"""
      SELECT tenant_scope, event_type, stream_id, digest_lo, digest_hi, id_lo, id_hi
      FROM {_prefix}wh_placed_child_stored_corrections($1, $2, $3, $4)
      """, connection);
    command.Parameters.AddWithValue(originServiceId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)eventTypes?.ToArray() ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)streamIds?.ToArray() ?? DBNull.Value });
    command.Parameters.AddWithValue(byStream);
    var rows = new List<StreamDigest>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var tenant = reader.GetString(0);
      rows.Add(new StreamDigest {
        TenantScope = tenant.Length == 0 ? null : tenant,
        EventType = reader.GetString(1),
        StreamId = reader.GetGuid(2),
        DigestLo = reader.GetInt64(3),
        DigestHi = reader.GetInt64(4),
        IdLo = reader.GetInt64(5),
        IdHi = reader.GetInt64(6),
        EventCount = 0,
      });
    }
    return rows;
  }
}
