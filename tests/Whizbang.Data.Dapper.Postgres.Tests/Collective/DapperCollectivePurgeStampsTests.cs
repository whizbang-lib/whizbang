// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// A purge (<c>ModelAction.Purge</c>) through the Dapper store removes the record's collective stamps with the record
/// (#3028 A.1, E17), every life and only this model's, hot or archived with their anchors (D4), in the same statement and
/// under the same cursor hold: a purge whose cursor moved on removes neither.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
public class DapperCollectivePurgeStampsTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_stamped__store";
  private const string PERSPECTIVE = "dapper_stamped_probe";
  private JsonSerializerOptions _jsonOptions = null!;

  [Before(Test)]
  public async Task CreateTableAsync() {
    await _executeAsync($"""
      CREATE TABLE {TABLE_NAME} (
        id UUID NOT NULL,
        deleted_id UUID NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
        deleted_at TIMESTAMPTZ,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL DEFAULT jsonb_build_object(),
        scope JSONB NOT NULL DEFAULT jsonb_build_object(),
        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        version INT NOT NULL DEFAULT 1,
        PRIMARY KEY (id, deleted_id));
      """);
    _jsonOptions = new JsonSerializerOptions {
      TypeInfoResolver = JsonTypeInfoResolver.Combine(
        DapperPerspectiveTestJsonContext.Default,
        global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
  }

  [Test]
  public async Task APurge_RemovesTheRecordsStamps_AndUnderAStaleFenceRemovesNothingAsync() {
    var store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, TABLE_NAME, _jsonOptions);
    var model = Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(DapperPostgresPerspectiveStoreTests.TestModel));
    var (plain, stale) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { plain, stale }) {
      await _executeAsync($"INSERT INTO {TABLE_NAME} (id, data) VALUES ('{stream}', jsonb_build_object('Name', 'stamped'))");
      await _stampAsync(model, stream, life: stream);
      await _stampAsync(model, stream, life: Guid.CreateVersion7());
      await _stampAsync("Tests.AnotherModel", stream, life: stream);
      // #3028 D4: a stamp archived with its anchor's history is the record's too.
      await _executeAsync(
        $"INSERT INTO wh_collective_stamps_archive (model_key, row_id, life_id, apply_id, seq) VALUES (wh_collective_model_key('{model}'), '{stream}', '{stream}', 2, nextval('wh_collective_stamp_seq'))");
    }
    await _executeAsync($"INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES ('{stale}', '{PERSPECTIVE}', 2); "
      + $"UPDATE wh_perspective_cursors SET generation = 2 WHERE stream_id = '{stale}' AND perspective_name = '{PERSPECTIVE}'");

    await store.PurgeAsync(plain);
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 1))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.PurgeAsync(stale));
    }

    await Assert.That(await _stampsAsync(plain)).IsEqualTo(1L)
      .Because("both lives of this model's stamps go with the record, archived or hot; another model's record keeps its own");
    await Assert.That(await _stampsAsync(stale)).IsEqualTo(4L).Because("a purge whose cursor moved on removes nothing");
  }

  private async Task _stampAsync(string model, Guid row, Guid life) =>
    await _executeAsync(
      $"INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id) VALUES (wh_collective_model_key('{model}'), '{row}', '{life}', 1)");

  private async Task<long> _stampsAsync(Guid row) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT (SELECT count(*) FROM wh_collective_stamps WHERE row_id = @r) + (SELECT count(*) FROM wh_collective_stamps_archive WHERE row_id = @r)",
      conn);
    cmd.Parameters.AddWithValue("r", row);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
