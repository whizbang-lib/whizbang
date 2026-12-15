// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The collective snapshot fence once stamping is in force (#3028 phase 2): a collective the live sink stamps is never in
/// flight, whether it is queued, unsequenced, abandoned or sequenced past the mark, because the snapshot's stamp mark says
/// exactly which of its stamps the snapshot holds. One with an apply recorded unstamped (before stamping, or partial)
/// still follows the rule before stamping. Each rule is locked here: a test fails if it flips.
/// </summary>
/// <docs>fundamentals/perspectives/snapshots#collectives</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveStampedSnapshotFenceSqlTests : EFCoreTestBase {
  private const string GRANTED = "Tests.PermissionsGranted, Tests";
  private static readonly string[] _modelTypes = [GRANTED];

  [Test]
  public async Task Fence_WithStampingInForce_IgnoresACollectiveTheSinkStamps_QueuedUnsequencedOrPastTheMarkAsync() {
    await _eventAsync(commitSequence: 10, workProcessed: true);
    var before = await _fence().ReadAsync("tenant-a", _modelTypes, afterSequence: null);
    await _eventAsync(commitSequence: 11, workProcessed: false);
    await _eventAsync(commitSequence: null, workProcessed: true);

    var reading = await _fence().ReadAsync("tenant-a", _modelTypes, before.CompleteThroughSequence);

    await Assert.That(await _scalarAsync<bool>("SELECT _wh_collective_stamping_in_force()")).IsTrue();
    await Assert.That(reading.CollectiveInFlight).IsFalse()
      .Because("a queued, an unsequenced and a since-sequenced collective all stamp, so their stamps say what a snapshot holds");
  }

  [Test]
  public async Task Fence_WithStampingInForce_StillSeesACollectiveWithAnUnstampedApplyAsync() {
    var eventId = await _eventAsync(commitSequence: 11, workProcessed: false);
    await _recordAsync(eventId, stamped: false, abandoned: false);

    var reading = await _fence().ReadAsync("tenant-a", _modelTypes, afterSequence: null);

    await Assert.That(reading.CollectiveInFlight).IsTrue()
      .Because("an apply recorded before stamping, or partial, folds by the rule before stamping, which the fence guards");
  }

  [Test]
  public async Task Fence_IgnoresAnAbandonedStampedApply_AndSeesAnAbandonedUnstampedOneAsync() {
    var stamped = await _eventAsync(commitSequence: 10, workProcessed: true);
    await _recordAsync(stamped, stamped: true, abandoned: true);
    var quiet = await _fence().ReadAsync("tenant-a", _modelTypes, afterSequence: null);
    var unstamped = await _eventAsync(commitSequence: 11, workProcessed: true);
    await _recordAsync(unstamped, stamped: false, abandoned: true);

    var inFlight = await _fence().ReadAsync("tenant-a", _modelTypes, afterSequence: null);

    await Assert.That(quiet.CollectiveInFlight).IsFalse().Because("a stamped apply's recovery stamps what it reaches");
    await Assert.That(inFlight.CollectiveInFlight).IsTrue();
  }

  // -------------------------------------------------------------------------------------------

  private PostgresCollectiveSnapshotFence _fence() =>
    new(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));

  // One collective of tenant-a on a stream of its own, with its stamp and a sink work row, processed or not.
  private async Task<Guid> _eventAsync(long? commitSequence, bool workProcessed) {
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    await _executeAsync("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, scope, flags)
      VALUES (@id, @stream, @stream, 'FenceAggregate', @type, 1, @cs, '{"t":"tenant-a"}'::jsonb, 1);
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, processed_at)
      VALUES (gen_random_uuid(), @stream, '__collective__', @id, 0, 1, 0, now(), CASE WHEN @processed THEN now() END);
      """, ("id", eventId), ("stream", streamId), ("type", GRANTED),
      ("cs", (object?)commitSequence ?? DBNull.Value), ("processed", workProcessed));
    return eventId;
  }

  private Task _recordAsync(Guid eventId, bool stamped, bool abandoned) => _executeAsync(
    "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, abandoned, applied_at, stamped) "
    + "VALUES (@id, 'H.Apply:M', gen_random_uuid(), false, @abandoned, now(), @stamped)",
    ("id", eventId), ("abandoned", abandoned), ("stamped", stamped));

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.Add(value is DBNull
        ? new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Bigint) { Value = value }
        : new NpgsqlParameter(name, value));
    }
    await command.ExecuteNonQueryAsync();
  }

  private async Task<T> _scalarAsync<T>(string sql) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
