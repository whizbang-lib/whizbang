// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What a version-cap cut asks about the snapshots of its stream (#3357, migration 1770), against a database the EF Core
/// driver migrated: which perspectives have none above the cut, which of them are behind the stream, and whether a
/// snapshot just taken still says what it holds.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#a-version-cap-takes-the-snapshots-it-needs</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1770_AVersionCapTakesTheSnapshotsItNeeds.sql</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class PrefixCutSnapshotSqlTests : EFCoreTestBase {
  private const string READ = "Whizbang.Tests.CutRead";
  private const string UNREAD = "Whizbang.Tests.CutUnread";
  private const string P = "Probe.P";

  private PostgresStreamDispositionLedger _ledger() =>
    new(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));

  [Test]
  public async Task ASnapshotAboveTheCut_IsEnough_AndOneAtOrBelowIt_IsNotAsync() {
    var (stream, ids) = await _streamAsync(UNREAD, UNREAD, UNREAD, UNREAD);
    await _cursorAsync(stream, P, ids[3]);
    await _cursorAsync(stream, "Probe.NoSnapshot", ids[3]);
    await _cursorAsync(stream, "Probe.NeverApplied", null);
    await _snapshotAsync(stream, P, ids[0], 1);
    await _snapshotAsync(stream, P, ids[2], 3);

    await Assert.That(await _ledger().GetPrefixCutSnapshotsAsync(stream, 2)).IsEquivalentTo([new PrefixCutSnapshot("Probe.NoSnapshot", ids[3], false)])
      .Because("the newest snapshot, at version 3, lies above a cut through 2; a perspective that applied nothing has no row to snapshot");
    await Assert.That(await _ledger().GetPrefixCutSnapshotsAsync(stream, 3)).IsEquivalentTo(
      [new PrefixCutSnapshot("Probe.NoSnapshot", ids[3], false), new PrefixCutSnapshot(P, ids[3], true)])
      .Because("a cut through 3 takes the newest snapshot's own event");
  }

  [Test]
  public async Task APerspectiveWithOwedWork_OrAnUnreadEventOfItsTypes_IsBehindAsync() {
    await _associateAsync("Probe.Unread", READ);
    var (stream, ids) = await _streamAsync(READ, READ, UNREAD);
    await _executeAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", stream));
    await _cursorAsync(stream, "Probe.Owes", ids[2]);
    await _cursorAsync(stream, "Probe.Unread", ids[0]);
    await _cursorAsync(stream, "Probe.Done", ids[0]);
    await _workAsync(stream, "Probe.Owes", ids[2], processed: false);
    await _workAsync(stream, "Probe.Done", ids[2], processed: true);

    await Assert.That(await _ledger().GetPrefixCutSnapshotsAsync(stream, 1)).IsEquivalentTo([
      new PrefixCutSnapshot("Probe.Done", ids[2], false),
      new PrefixCutSnapshot("Probe.Owes", null, false),
      new PrefixCutSnapshot("Probe.Unread", null, false),
    ]).Because("work still owed, or an event of a type it reads after its cursor, means the row does not hold the stream");
  }

  /// <summary>An event that arrived late has a higher version and a lower id than one applied before it.</summary>
  [Test]
  public async Task AnEventAfterTheCursorInOneOrderOnly_IsNotBehindAsync() {
    await _associateAsync(P, READ);
    var late = _idAt(-1);
    var (stream, ids) = await _streamAsync(READ);
    await _appendAsync(stream, late, READ);
    await _executeAsync("DELETE FROM wh_perspective_events WHERE stream_id = @s", ("s", stream));

    await _cursorAsync(stream, P, ids[0]);
    var atTheHigherId = await _ledger().GetPrefixCutSnapshotsAsync(stream, 1);
    await _cursorAsync(stream, P, late);
    var atTheHigherVersion = await _ledger().GetPrefixCutSnapshotsAsync(stream, 1);

    await Assert.That(atTheHigherId).IsEquivalentTo([new PrefixCutSnapshot(P, late, false)]);
    await Assert.That(atTheHigherVersion).IsEquivalentTo([new PrefixCutSnapshot(P, late, false)])
      .Because("a cursor stands on either of them once both are applied, and the stream's newest event is the one with the highest version");
  }

  [Test]
  public async Task Keep_ASnapshotOfAStreamAppendedToSince_IsRemoved_AndOnlyThatOneAsync() {
    var (stream, ids) = await _streamAsync(UNREAD, UNREAD);
    await _snapshotAsync(stream, P, ids[0], 1);
    await _snapshotAsync(stream, P, ids[1], 2);
    await _snapshotAsync(stream, "Probe.Other", ids[1], 2);

    var stands = await _ledger().KeepPrefixCutSnapshotAsync(stream, P, ids[1]);
    var countThen = await _snapshotsAsync(stream);
    await _appendAsync(stream, Guid.CreateVersion7(), UNREAD);
    var standsAfterAnAppend = await _ledger().KeepPrefixCutSnapshotAsync(stream, P, ids[1]);

    await Assert.That(stands).IsTrue();
    await Assert.That(countThen).IsEqualTo(3L);
    await Assert.That(standsAfterAnAppend).IsFalse().Because("the row may have held the new event when it was read");
    await Assert.That(await _snapshotsAsync(stream)).IsEqualTo(2L);
    await Assert.That(await _snapshotsAsync(stream, P)).IsEqualTo(1L);
  }

  // =================================================================================================

  // An id whose place in id order is given, not drawn: two ids minted in one millisecond sort at random.
  private static Guid _idAt(int second) => Guid.CreateVersion7(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero).AddSeconds(second));

  private async Task<(Guid Stream, Guid[] Ids)> _streamAsync(params string[] types) {
    var stream = Guid.CreateVersion7();
    var ids = new Guid[types.Length];
    for (var i = 0; i < types.Length; i++) {
      ids[i] = _idAt(i);
      await _appendAsync(stream, ids[i], types[i]);
    }
    return (stream, ids);
  }

  private Task _appendAsync(Guid stream, Guid eventId, string type) => _executeAsync("SELECT commit_handler_result(@req::jsonb)", ("req", $$"""
    {
      "instance_id": "{{Guid.NewGuid()}}", "service_name": "test", "host_name": "h", "process_id": 1,
      "new_outbox_messages": [{
        "MessageId": "{{eventId}}", "Destination": "out", "MessageType": "{{type}}", "EnvelopeType": null,
        "Envelope": {"Payload": {"OrderId": 42}, "MessageId": "{{eventId}}", "Hops": []},
        "Metadata": null, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
      }]
    }
    """));

  private Task _associateAsync(string perspective, string type) => _executeAsync(
    "INSERT INTO wh_message_associations (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at) " +
    "VALUES (gen_random_uuid(), @t, 'perspective', @p, 'test-service', @t, NOW(), NOW())", ("t", type), ("p", perspective));

  private Task _cursorAsync(Guid stream, string perspective, Guid? at) => _executeAsync(
    "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at) VALUES (@s, @p, @e, 0, NOW()) " +
    "ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = EXCLUDED.last_event_id",
    ("s", stream), ("p", perspective), ("e", at ?? (object)DBNull.Value));

  private Task _workAsync(Guid stream, string perspective, Guid eventId, bool processed) => _executeAsync(
    "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at, processed_at) " +
    "VALUES (gen_random_uuid(), @s, @p, @e, 0, 0, NOW(), CASE WHEN @done THEN NOW() END)",
    ("s", stream), ("p", perspective), ("e", eventId), ("done", processed));

  private Task _snapshotAsync(Guid stream, string perspective, Guid eventId, int version) => _executeAsync(
    "INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, snapshot_version) " +
    "VALUES (@s, @p, @e, '{}'::jsonb, @v, @v)", ("s", stream), ("p", perspective), ("e", eventId), ("v", version));

  private async Task<long> _snapshotsAsync(Guid stream, string? perspective = null) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var c = new NpgsqlCommand(
      "SELECT count(*) FROM wh_perspective_snapshots WHERE stream_id = @s AND (@p IS NULL OR perspective_name = @p)", conn);
    c.Parameters.AddWithValue("s", stream);
    c.Parameters.Add(new NpgsqlParameter("p", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)perspective ?? DBNull.Value });
    return (long)(await c.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var c = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      _ = value is DBNull
        ? c.Parameters.Add(new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Uuid) { Value = value })
        : c.Parameters.AddWithValue(name, value);
    }
    _ = await c.ExecuteNonQueryAsync();
  }
}
