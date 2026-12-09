// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2967: a stream purge carries the stream's digest (#2363): the origin's stream bucket and the epochs its events sat in
/// still count them. It deleted the events with their positions, so a consumer that held them without the origin's
/// position asked for it and was answered "unknown", forever: it could neither place them in the windows the origin
/// counts them in, nor exclude them (the origin still counts them). A purge now keeps the position of each event this
/// service wrote that it removes, and the origin answers it as it answers an archived event's.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1175_APurgedEventKeepsItsPosition.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-purged-event-keeps-its-position</docs>
[Category("Integration")]
[Category("Shard5")]
public class PurgedEventPositionsSqlTests : EFCoreTestBase {
  private const string REASON = "Nothing was appended to the stream for its type's IdleTtl, and its end-of-life action purges it";

  [Test]
  public async Task Purge_ByPolicy_KeepsEachOwnEventsPosition_SoTheOriginStillPlacesItAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var started = await _insertAsync(conn, stream, "Saga.Contracts.SagaItemStarted", origin: null, commitSequence: 71_110, version: 1);
    var completed = await _insertAsync(conn, stream, "Saga.Contracts.SagaItemCompleted", origin: null, commitSequence: 71_178, version: 2);

    await _purgeAsync(conn, stream, dryRun: false);

    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_event_store WHERE stream_id = $1", stream)).IsEqualTo(0L)
      .Because("precondition: the purge removed the stream's events");
    var answers = await _positionsOfAsync(conn, started, completed);
    await Assert.That(answers).IsEquivalentTo([
      (started, "archived", (long?)71_110, (Guid?)stream), (completed, "archived", (long?)71_178, (Guid?)stream)])
      .Because("the purge kept each position, so the origin places the event as it places an archived one");
  }

  [Test]
  public async Task Purge_KeepsNoPositionForAReceivedEvent_OrOneWithoutASequenceAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var received = await _insertAsync(conn, stream, "Saga.Contracts.SagaItemStarted", origin: TrackedGuid.New().Value, commitSequence: 5, version: 1);
    var unstamped = await _insertAsync(conn, stream, "Saga.Contracts.SagaItemCompleted", origin: null, commitSequence: null, version: 2);

    await _purgeAsync(conn, stream, dryRun: false);

    var answers = await _positionsOfAsync(conn, received, unstamped);
    await Assert.That(answers.Select(a => a.State)).IsEquivalentTo(["unknown", "unknown"])
      .Because("this service answers only for events it wrote, and only with a position it had");
  }

  [Test]
  public async Task Purge_AsADryRun_KeepsNothingAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var started = await _insertAsync(conn, stream, "Saga.Contracts.SagaItemStarted", origin: null, commitSequence: 9, version: 1);

    await _purgeAsync(conn, stream, dryRun: true);

    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_purged_event_positions WHERE event_id = $1", started))
      .IsEqualTo(0L).Because("a dry run changes nothing");
  }

  // ===== helpers =====

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid stream, string type, Guid? origin, long? commitSequence, int version) {
    var id = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, flags,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence)
      VALUES (@id, @s, @s, 'SagaItem', @v, @t, '{"t":"tenant-a"}'::jsonb, 0, @cs, NOW() - INTERVAL '40 days', @o, @os)
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("v", version);
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.Add(new NpgsqlParameter("cs", NpgsqlDbType.Bigint) { Value = (object?)commitSequence ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("os", NpgsqlDbType.Bigint) { Value = origin is null ? DBNull.Value : (object?)commitSequence ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  // The stream disposition's end-of-life purge, as it calls the purge.
  private static async Task _purgeAsync(NpgsqlConnection conn, Guid stream, bool dryRun) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM wh_purge_streams(ARRAY[$1]::uuid[], $2, $3, 0, 'stream-disposition', $4)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    cmd.Parameters.Add(new NpgsqlParameter { Value = dryRun });
    cmd.Parameters.Add(new NpgsqlParameter { Value = TrackedGuid.New().Value });
    cmd.Parameters.Add(new NpgsqlParameter { Value = REASON });
    await cmd.ExecuteScalarAsync();
  }

  private static async Task<List<(Guid EventId, string State, long? Sequence, Guid? Stream)>> _positionsOfAsync(NpgsqlConnection conn, params Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id, state, commit_sequence, stream_id FROM wh_origin_positions_of($1)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = ids });
    var rows = new List<(Guid, string, long?, Guid?)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)));
    }
    return rows;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }
}
