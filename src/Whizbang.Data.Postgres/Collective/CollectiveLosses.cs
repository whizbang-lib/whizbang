// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>What a replay asks about the collectives of a model it cannot read (#3031).</summary>
/// <param name="EntryKeys">The model's handlers.</param>
/// <param name="StreamTypes">The collective stream types, as the ledger records them.</param>
/// <param name="Tenant">The row's tenant, or null.</param>
/// <param name="Read">Every collective the replay read, from the hot store and the archives it can read.</param>
internal sealed record CollectiveLossQuery(
  IReadOnlyList<string> EntryKeys, IReadOnlyList<string> StreamTypes, string? Tenant, IReadOnlyList<Guid> Read);

/// <summary>One collective a replay cannot read, as its apply records it, and whether this read recorded it first.</summary>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="CollectiveId">The collective's event id.</param>
/// <param name="EntryKey">The handler.</param>
/// <param name="Tenant">The tenant the apply recorded, or null.</param>
/// <param name="RecordedNow">True when this read recorded the loss: the one read that alerts and counts it.</param>
internal sealed record CollectiveLossRow(long ApplyId, Guid CollectiveId, string EntryKey, string? Tenant, bool RecordedNow);

/// <summary>
/// The collectives applied before stamping whose payload is gone (#3031, the owner's option b): an unstamped apply of the
/// model's handlers in the row's tenant whose collective the replay did not read and that neither the hot store nor the
/// archive table holds. Its stream was archived and the archive deleted, or purged, by an operator. Each is recorded on
/// its apply once (<c>payload_lost_at</c>), by the statement that finds it, so one replay in the fleet alerts it.
/// </summary>
/// <remarks>
/// An apply recorded by a release before stamping names no tenant. It is taken as a loss of a tenant only when that tenant
/// has a collective stream whose archive was deleted, since nothing else ties it to one.
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#a-collective-whose-payload-is-gone</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectivePayloadLossTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema identifier is formatted in, quoted by PgIdentifier; every value is a bound parameter.")]
internal static class CollectiveLosses {
  /// <summary>The statement: finds the losses and records the new ones in one go.</summary>
  internal static string Sql(string? schema) {
    var progress = PgIdentifier.Qualify(schema, CollectiveTables.APPLY_PROGRESS);
    var events = PgIdentifier.Qualify(schema, "wh_event_store");
    var archive = PgIdentifier.Qualify(schema, "wh_event_archive");
    var ledger = PgIdentifier.Qualify(schema, "wh_stream_lifecycle");
    return "WITH lost AS (SELECT p.apply_id, p.event_id, p.entry_key, p.tenant "
      + $"FROM {progress} p WHERE p.entry_key = ANY(@keys) AND NOT p.stamped "
      + "AND (p.tenant = @tenant OR (p.tenant IS NULL AND (@tenant::text IS NULL OR EXISTS ("
      + $"SELECT 1 FROM {ledger} l WHERE l.state = 'Archived' AND l.archive_deleted_at IS NOT NULL "
      + "AND l.stream_type = ANY(@types) AND l.tenant = @tenant)))) "
      + "AND NOT (p.event_id = ANY(@read)) "
      + $"AND NOT EXISTS (SELECT 1 FROM {events} e WHERE e.event_id = p.event_id) "
      + $"AND NOT EXISTS (SELECT 1 FROM {archive} a WHERE a.event_id = p.event_id)), "
      + $"marked AS (UPDATE {progress} p SET payload_lost_at = now() FROM lost l "
      + "WHERE p.apply_id = l.apply_id AND p.payload_lost_at IS NULL RETURNING p.apply_id) "
      + "SELECT l.apply_id, l.event_id, l.entry_key, l.tenant, EXISTS (SELECT 1 FROM marked m WHERE m.apply_id = l.apply_id) "
      + "FROM lost l ORDER BY l.apply_id";
  }

  /// <summary>Finds, and records, the collectives a replay of the model in the tenant cannot read.</summary>
  /// <param name="database">The service's database.</param>
  /// <param name="query">The model's handlers, the collective stream types, the tenant and what the replay read.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The losses, each with whether this read recorded it.</returns>
  internal static async Task<IReadOnlyList<CollectiveLossRow>> RecordAsync(
      PostgresArchiveConnection database, CollectiveLossQuery query, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(Sql(database.Schema), connection);
    command.Parameters.Add(new NpgsqlParameter("keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = query.EntryKeys.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("types", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = query.StreamTypes.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text) { Value = (object?)query.Tenant ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("read", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = query.Read.ToArray() });
    var losses = new List<CollectiveLossRow>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      losses.Add(new CollectiveLossRow(
        reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
        reader.GetBoolean(4)));
    }
    return losses;
  }
}
