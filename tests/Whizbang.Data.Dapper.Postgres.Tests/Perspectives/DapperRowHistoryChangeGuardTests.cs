// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// A replay write of a row whose history a removal moved back below the row's recorded position (#3028 I3): it lowers the
/// position in its own statement, to a frontier at or above the change point its cursor records while the rewind flag is
/// set. An ordinary late event's change point never lets it lower the position, and a write with no change point to
/// consult keeps the ordering guard as it is.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/PerspectiveRowVersionCommands.cs</code-under-test>
public class DapperRowHistoryChangeGuardTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_history_change__store";
  private const string PERSPECTIVE = "Tests.HistoryChangePerspective";

  [Test]
  public async Task AReplayWrite_LowersTheRecordedPosition_OnlyToAFrontierAtOrAboveARemovalsChangePoint_NeverAnOrdinaryLateEventsAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _executeAsync(conn, $"CREATE TABLE IF NOT EXISTS {TABLE_NAME} (id UUID PRIMARY KEY, data JSONB NOT NULL, "
      + "metadata JSONB NOT NULL DEFAULT '{}'::jsonb, scope JSONB NOT NULL DEFAULT '{}'::jsonb, "
      + "created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), version INT NOT NULL DEFAULT 1)");
    var store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, TABLE_NAME, _jsonOptions());
    var (removal, lateEvent) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var removalPoint = await _eventAsync(conn, removal, 30);
    var latePoint = await _eventAsync(conn, lateEvent, 90);

    foreach (var (row, changePoint) in new[] { (removal, removalPoint), (lateEvent, latePoint) }) {
      await store.UpsertAsync(row, _model("live"), new PerspectiveScope(), false, _at(50));
      await _executeAsync(conn,
        "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status, processed_at, rewind_trigger_event_id, history_changed_at) "
        + "VALUES ($1, $2, 34, NOW(), $3, $3)", row, PERSPECTIVE, changePoint);
    }
    var unconsulted = Guid.CreateVersion7();
    await store.UpsertAsync(unconsulted, _model("live"), new PerspectiveScope(), false, _at(50));

    using (PerspectiveRowHistoryChange.Begin(removal, PERSPECTIVE)) {
      await store.UpsertAsync(removal, _model("rewound"), new PerspectiveScope(), false, _at(40));
    }
    using (PerspectiveRowHistoryChange.Begin(lateEvent, PERSPECTIVE)) {
      await store.UpsertAsync(lateEvent, _model("rewound"), new PerspectiveScope(), false, _at(40));
    }
    await store.UpsertAsync(unconsulted, _model("rewound"), new PerspectiveScope(), false, _at(40));

    await Assert.That(await _positionAsync(conn, removal)).IsEqualTo("rewound@40")
      .Because("the removal's change point (30) is below the frontier (40): the write lowers the recorded position");
    await Assert.That(await _positionAsync(conn, lateEvent)).IsEqualTo("live@50")
      .Because("an ordinary late event's change point carries a fresh commit sequence (90): it never lowers the position");
    await Assert.That(await _positionAsync(conn, unconsulted)).IsEqualTo("live@50")
      .Because("a write that consults no change point keeps the ordering guard as it is");
  }

  // #3153: a versioned model orders by stream position: the change point admits an incoming event at or after it in the
  // stream. The ids sort against the versions, so ordering on them would decide the other way for both rows.
  [Test]
  public async Task AReplayWriteOfAVersionedRow_LowersItsRecordedEvent_OnlyToOneAtOrAfterTheChangePointInTheStreamAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _executeAsync(conn, $"CREATE TABLE IF NOT EXISTS {VERSIONED_TABLE} (id UUID PRIMARY KEY, data JSONB NOT NULL, "
      + "metadata JSONB NOT NULL DEFAULT '{}'::jsonb, scope JSONB NOT NULL DEFAULT '{}'::jsonb, "
      + "created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), version INT NOT NULL DEFAULT 1)");
    var store = new DapperPostgresPerspectiveStore<DapperPerspectiveRowVersionTests.VersionedTestModel>(ConnectionString, VERSIONED_TABLE, _jsonOptions());
    var (lowered, kept) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var (row, changeAt) in new[] { (lowered, 1), (kept, 3) }) {
      // Each row's stream: versions 1 to 3, with ids running against them; the row is stamped at version 3.
      var ids = new[] { _descendingId(row, 1), _descendingId(row, 2), _descendingId(row, 3) };
      for (var v = 1; v <= 3; v++) {
        await _executeAsync(conn,
          "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version) "
          + "VALUES ($1, $2, $2, 'Tests', 'Tests.Event, Tests', $3)", ids[v - 1], row, v);
      }
      await store.UpsertAsync(row, new DapperPerspectiveRowVersionTests.VersionedTestModel { Name = "live" }, new PerspectiveScope(), false, _atEvent(ids[2]));
      await _executeAsync(conn,
        "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status, processed_at, rewind_trigger_event_id, history_changed_at) "
        + "VALUES ($1, $2, 34, NOW(), $3, $3)", row, PERSPECTIVE, ids[changeAt - 1]);
      using (PerspectiveRowHistoryChange.Begin(row, PERSPECTIVE)) {
        // The replay's frontier: version 2.
        await store.UpsertAsync(row, new DapperPerspectiveRowVersionTests.VersionedTestModel { Name = "rewound" }, new PerspectiveScope(), false, _atEvent(ids[1]));
      }
    }

    await Assert.That(await _eventIdAsync(conn, lowered)).IsEqualTo($"rewound@{_descendingId(lowered, 2)}")
      .Because("the change point (version 1) is before the frontier (version 2): the recorded event is lowered to it");
    await Assert.That(await _eventIdAsync(conn, kept)).IsEqualTo($"live@{_descendingId(kept, 3)}")
      .Because("a change point after the frontier (version 3) admits nothing before it");
  }

  // An id for a row's stream that sorts lower the higher the rank (the version): the stream's ids run against its versions.
  private static Guid _descendingId(Guid row, int rank) =>
    Guid.Parse($"019f000{9 - rank}-0000-7aaa-8000-{row.ToString("N")[^12..]}");

  private const string VERSIONED_TABLE = "wh_per_dapper_history_change_versioned__store";

  // Any fixed event time: the guard orders by commit sequence and event id, never by time.
  private static readonly DateTime _at2026 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

  private static PerspectiveMetadata _atEvent(Guid eventId) =>
    new() { EventType = "Tests.Event", EventId = eventId.ToString(), Timestamp = _at2026 };

  private static async Task<string> _eventIdAsync(NpgsqlConnection conn, Guid row) {
    await using var command = new NpgsqlCommand(
      $"SELECT (data->>'Name') || '@' || (metadata->>'EventId') FROM {VERSIONED_TABLE} WHERE id = $1", conn);
    command.Parameters.Add(new NpgsqlParameter { Value = row });
    return (string)(await command.ExecuteScalarAsync())!;
  }

  private static DapperPostgresPerspectiveStoreTests.TestModel _model(string name) => new() { Name = name };

  private static PerspectiveMetadata _at(long commitSequence) =>
    new() { EventType = "Tests.Event", EventId = Guid.CreateVersion7().ToString(), Timestamp = _at2026, CommitSequence = commitSequence };

  private static JsonSerializerOptions _jsonOptions() => new() {
    TypeInfoResolver = JsonTypeInfoResolver.Combine(
      DapperPerspectiveTestJsonContext.Default, global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  // An event of the stream at the given commit sequence: where a cursor records its history changed.
  private static async Task<Guid> _eventAsync(NpgsqlConnection conn, Guid stream, long commitSequence) {
    var eventId = Guid.CreateVersion7();
    await _executeAsync(conn,
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence) "
      + "VALUES ($1, $2, $2, 'Tests', 'Tests.Event, Tests', 1, $3)", eventId, stream, commitSequence);
    return eventId;
  }

  private static async Task<string> _positionAsync(NpgsqlConnection conn, Guid row) {
    await using var command = new NpgsqlCommand(
      $"SELECT (data->>'Name') || '@' || (metadata->>'CommitSequence') FROM {TABLE_NAME} WHERE id = $1", conn);
    command.Parameters.Add(new NpgsqlParameter { Value = row });
    return (string)(await command.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await command.ExecuteNonQueryAsync();
  }
}
