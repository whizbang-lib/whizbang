// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// The decisions a rewind made again on a row are written in the Dapper store's row statement (#3028 I3): a decision of
/// "reached" becomes a stamp at its new anchor under a new order (an apply's first stamp on the row counted on its record),
/// a decision of "not reached" deletes the apply's stamp, and the row's snapshots after the rewind's start go.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveDecisionSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
public class DapperCollectiveDecisionWriteTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_decision_test__store";
  private const string MODEL = "Tests.DecisionModel";
  private const string PERSPECTIVE = "Tests.DecisionPerspective";
  private static readonly Guid _noLife = Guid.Empty;
  private static readonly long[] _firstStampCounted = [0L, 1L];
  private static readonly long[] _snapshotsKept = [1L, 2L, 3L];

  [Test]
  public async Task AWriteCarryingDecisions_RestampsReached_DeletesNotReached_CountsANewStamp_AndDropsTheSnapshotsAfterItsStartAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _executeAsync(conn, $"CREATE TABLE IF NOT EXISTS {TABLE_NAME} (id UUID PRIMARY KEY, data JSONB NOT NULL, "
      + "metadata JSONB NOT NULL DEFAULT '{}'::jsonb, scope JSONB NOT NULL DEFAULT '{}'::jsonb, "
      + "created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), version INT NOT NULL DEFAULT 1)");
    var row = Guid.CreateVersion7();
    var model = await _scalarAsync<int>(conn, "SELECT wh_collective_model_key($1)", MODEL);
    var (kept, added, dropped) = (await _applyAsync(conn), await _applyAsync(conn), await _applyAsync(conn));
    await _executeAsync(conn,
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id) VALUES ($1, $2, $3, $4, NULL), ($1, $2, $3, $5, NULL)",
      model, row, _noLife, kept, dropped);
    var keptSeq = await _scalarAsync<long>(conn, "SELECT seq FROM wh_collective_stamps WHERE apply_id = $1", kept);
    var start = Guid.CreateVersion7();
    await _snapshotAsync(conn, row, PERSPECTIVE, Guid.CreateVersion7(), 1);
    await _snapshotAsync(conn, row, PERSPECTIVE, start, 2);
    await _snapshotAsync(conn, row, PERSPECTIVE, Guid.CreateVersion7(), 3);
    await _snapshotAsync(conn, row, "Tests.OtherPerspective", Guid.CreateVersion7(), 3);
    var anchor = Guid.CreateVersion7();
    var store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, TABLE_NAME, _jsonOptions());
    var decisions = new CollectiveRowDecisionSet(MODEL, PERSPECTIVE, start, [
      new CollectiveRowDecision(kept, Reached: true, WasReached: true, anchor, 11),
      new CollectiveRowDecision(added, Reached: true, WasReached: false, anchor, 11),
      new CollectiveRowDecision(dropped, Reached: false, WasReached: true, null, null),
    ]);

    using (CollectiveRowDecisions.Begin(row, decisions)) {
      await store.UpsertAsync(row, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "rewound" });
    }

    await Assert.That(await _scalarAsync<long>(conn,
        "SELECT count(*) FROM wh_collective_stamps WHERE row_id = $1 AND anchor_event_id = $2 AND anchor_commit_sequence = 11 AND seq > $3",
        row, anchor, keptSeq))
      .IsEqualTo(2L).Because("each decision of reached is a stamp at its new anchor, under an order after every earlier one");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_collective_stamps WHERE apply_id = $1", dropped))
      .IsEqualTo(0L).Because("a decision of not reached deletes the apply's stamp");
    await Assert.That(await _scalarAsync<long[]>(conn,
        "SELECT array_agg(stamps ORDER BY apply_id) FROM wh_collective_apply_progress WHERE apply_id = ANY($1)", new[] { kept, added }))
      .IsEquivalentTo(_firstStampCounted).Because("only an apply's first stamp on the row raises its count");
    await Assert.That(await _scalarAsync<long[]>(conn,
        "SELECT array_agg(snapshot_version::bigint ORDER BY perspective_name, snapshot_version) FROM wh_perspective_snapshots WHERE stream_id = $1", row))
      .IsEquivalentTo(_snapshotsKept, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("this perspective's snapshots after the start held the old decisions; the start's, those below it and another perspective's stay");
  }

  // #3028 D4 with I3: a stamp archived with its anchor's history is decided again where it is kept. A decision of reached
  // moves it to its new anchor under a new order in the archived stamps, leaving no second stamp in the hot table (a
  // replay reads both, so a copy would fold twice) and no count raised; a decision of not reached deletes it there.
  [Test]
  public async Task AWriteCarryingDecisions_DecidesAnArchivedStampWhereItIsKept_WithNoHotCopyAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _executeAsync(conn, $"CREATE TABLE IF NOT EXISTS {TABLE_NAME} (id UUID PRIMARY KEY, data JSONB NOT NULL, "
      + "metadata JSONB NOT NULL DEFAULT '{}'::jsonb, scope JSONB NOT NULL DEFAULT '{}'::jsonb, "
      + "created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), version INT NOT NULL DEFAULT 1)");
    var row = Guid.CreateVersion7();
    var model = await _scalarAsync<int>(conn, "SELECT wh_collective_model_key($1)", MODEL);
    var (kept, dropped) = (await _applyAsync(conn), await _applyAsync(conn));
    await _executeAsync(conn,
      "UPDATE wh_collective_apply_progress SET stamps = 1 WHERE apply_id = ANY($1)", new[] { kept, dropped });
    await _executeAsync(conn,
      "INSERT INTO wh_collective_stamps_archive (model_key, row_id, life_id, apply_id, seq, anchor_event_id) "
      + "VALUES ($1, $2, $3, $4, nextval('wh_collective_stamp_seq'), NULL), ($1, $2, $3, $5, nextval('wh_collective_stamp_seq'), NULL)",
      model, row, _noLife, kept, dropped);
    var keptSeq = await _scalarAsync<long>(conn, "SELECT seq FROM wh_collective_stamps_archive WHERE apply_id = $1", kept);
    var anchor = Guid.CreateVersion7();
    var store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, TABLE_NAME, _jsonOptions());
    var decisions = new CollectiveRowDecisionSet(MODEL, PERSPECTIVE, StartEventId: null, [
      new CollectiveRowDecision(kept, Reached: true, WasReached: true, anchor, 11),
      new CollectiveRowDecision(dropped, Reached: false, WasReached: true, null, null),
    ]);

    using (CollectiveRowDecisions.Begin(row, decisions)) {
      await store.UpsertAsync(row, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "rewound" });
    }

    await Assert.That(await _scalarAsync<string>(conn,
        "SELECT COALESCE(string_agg(apply_id || ':' || COALESCE((anchor_event_id = $2)::text, 'unanchored') || ':' || (seq > $3), ',' ORDER BY apply_id), 'none') "
        + "FROM wh_collective_stamps_archive WHERE row_id = $1", row, anchor, keptSeq))
      .IsEqualTo($"{kept}:true:true").Because("the kept stamp moved to its new anchor where it is kept; the dropped one is gone");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_collective_stamps WHERE row_id = $1", row))
      .IsEqualTo(0L).Because("no second stamp of the apply is written to the hot table");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT stamps FROM wh_collective_apply_progress WHERE apply_id = $1", kept))
      .IsEqualTo(1L).Because("the stamp is not a new one");
  }

  [Test]
  public async Task AWriteCarryingNoDecisions_AndAnUnboundCommand_WriteTheRowAloneAsync() {
    await using var command = new NpgsqlCommand();
    Whizbang.Data.Postgres.Collective.CollectiveDecisionSql.Bind(command, null);

    await Assert.That(command.Parameters.Count).IsEqualTo(0);
    await Assert.That(Whizbang.Data.Postgres.Collective.CollectiveDecisionSql.IsBound(command)).IsFalse();
  }

  private static JsonSerializerOptions _jsonOptions() => new() {
    TypeInfoResolver = JsonTypeInfoResolver.Combine(
      DapperPerspectiveTestJsonContext.Default, global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  private static async Task<long> _applyAsync(NpgsqlConnection conn) =>
    await _scalarAsync<long>(conn,
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, completed, applied_at, stamped) "
      + "VALUES ($1, 'H.Apply:M', true, now(), true) RETURNING apply_id", Guid.CreateVersion7());

  private static Task _snapshotAsync(NpgsqlConnection conn, Guid stream, string perspective, Guid snapshotEvent, int version) =>
    _executeAsync(conn,
      "INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, snapshot_version) "
      + "VALUES ($1, $2, $3, '{}'::jsonb, $4, $4)", stream, perspective, snapshotEvent, version);

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
