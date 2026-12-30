// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// The Dapper driver's reads and writes of deleted records archived apart from their stream (#3063): the archive read
/// returns them, a stream whose deleted records are all archived is still a deleted stream, an undelete puts its record
/// back, a replay asks which of its deleted records are archived, and a purge removes them with the stream's records. A
/// stream archived whole takes them with it and its restore brings them back archived, and an operator's purge removes
/// them, on a database the Dapper runner migrated exactly as under EF Core (<c>ArchivedLivesStreamPathsSqlTests</c>).
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
public class DapperArchivedLivesTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_archived__store";
  private const string PERSPECTIVE = "dapper_archived_probe";
  private static readonly Guid _live = PerspectiveLives.LiveKey;
  private static readonly DateTimeOffset _first = DateTimeOffset.UnixEpoch.AddDays(1);
  private static readonly DateTimeOffset _second = DateTimeOffset.UnixEpoch.AddDays(2);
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
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES ('perspective_lives', '1', 'integer', 'test: every live instance keeps perspective lives', NOW(), 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1';
      """);
    _jsonOptions = new JsonSerializerOptions {
      TypeInfoResolver = JsonTypeInfoResolver.Combine(
        DapperPerspectiveTestJsonContext.Default,
        global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
  }

  [Test]
  public async Task ReadArchivedLives_ReadsTheStreamsArchivedRecords_NewestDeletionFirstAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = _store();
    var stream = Guid.CreateVersion7();
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _insertAsync(stream, first, _first, "first");
    await _insertAsync(stream, second, _second, "second");
    await _insertAsync(stream, _live, null, "live");
    await _archiveAsync();

    var archived = await store.ReadArchivedLivesAsync(stream);

    List<Guid> expected = [second, first];
    await Assert.That(archived.Select(a => a.DeletedId).ToList()).IsEquivalentTo(expected,
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(archived[0].Model.Name).IsEqualTo("second");
    await Assert.That(archived[0].DeletedAt).IsEqualTo(_second);
    await Assert.That(await store.ReadArchivedLivesAsync(Guid.CreateVersion7())).IsEmpty();
    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("live");
  }

  [Test]
  public async Task AStreamWhoseDeletedRecordsAreArchived_IsStillADeletedStream_AndAnUndeletePutsItBackAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = _store();
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await _insertAsync(stream, deleting, _first, "archived");
    await _executeAsync($"UPDATE {TABLE_NAME} SET metadata = jsonb_build_object('EventId', 'e', 'EventsSinceSnapshot', 42) WHERE id = '{stream}'");
    await _archiveAsync();

    var among = await store.DeletedAmongAsync([stream, Guid.CreateVersion7()]);
    var latest = await store.ReadLatestDeletedLifeAsync(stream);
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(deleting, _live, null))) {
      await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "restored" });
    }

    List<Guid> deletedStreams = [stream];
    await Assert.That(among).IsEquivalentTo(deletedStreams);
    await Assert.That(latest!.DeletedId).IsEqualTo(deleting);
    await Assert.That(latest.Model.Name).IsEqualTo("archived");
    await Assert.That(latest.Read.Version.State).IsEqualTo(PerspectiveRowVersionState.Unchecked);
    await Assert.That(latest.Read.Metadata!.EventsSinceSnapshot).IsEqualTo(42).Because("#3360: the count is read back from the archived record");
    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("restored");
    await Assert.That(await store.ReadArchivedLivesAsync(stream)).IsEmpty().Because("the undeleted record left the archive");
  }

  [Test]
  public async Task ArchivedLivesAmong_NamesTheArchivedDeletingEvents_AndRemoveTakesThemAllAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = _store();
    var stream = Guid.CreateVersion7();
    var (archived, kept) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _insertAsync(stream, archived, _first, "archived");
    await _archiveAsync();
    await _insertAsync(stream, kept, _first.AddDays(1), "kept");

    var among = await store.ArchivedLivesAmongAsync(stream, [archived, kept]);
    await store.RemoveArchivedLivesAsync(stream);

    List<Guid> archivedIds = [archived];
    await Assert.That(among).IsEquivalentTo(archivedIds);
    await Assert.That(await store.ArchivedLivesAmongAsync(stream, [])).IsEmpty();
    await Assert.That(await store.ReadArchivedLivesAsync(stream)).IsEmpty();
    await Assert.That(await _countAsync(stream)).IsEqualTo(1L).Because("the deleted record in the table is not the archive's");
  }

  [Test]
  public async Task APurge_RemovesTheArchivedRecords_AndUnderAStaleFenceRemovesNothingAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = _store();
    var (plain, stale, current) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { plain, stale, current }) {
      await _insertAsync(stream, Guid.CreateVersion7(), _first, "archived");
    }
    await _archiveAsync();
    foreach (var stream in new[] { stale, current }) {
      await _executeAsync($"INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES ('{stream}', '{PERSPECTIVE}', 2); "
        + $"UPDATE wh_perspective_cursors SET generation = 2 WHERE stream_id = '{stream}' AND perspective_name = '{PERSPECTIVE}'");
    }

    await store.PurgeAsync(plain);
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 1))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.PurgeAsync(stale));
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(current, PERSPECTIVE, 2))) {
      await store.PurgeAsync(current);
    }

    await Assert.That(await store.ReadArchivedLivesAsync(plain)).IsEmpty();
    await Assert.That((await store.ReadArchivedLivesAsync(stale)).Count).IsEqualTo(1)
      .Because("a purge whose cursor moved on removes nothing");
    await Assert.That(await store.ReadArchivedLivesAsync(current)).IsEmpty();
  }

  [Test]
  public async Task AStreamArchivedWhole_TakesItsArchivedRecords_AndItsRestoreBringsThemBackArchived_NotIntoTheTableAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = _store();
    var stream = await _streamWithAnEventAsync(ArchivedStreamRowPolicy.Archive);
    var deleting = Guid.CreateVersion7();
    await _insertAsync(stream, deleting, _first, "archived");
    await _insertAsync(stream, _live, null, "live");
    await _archiveAsync();
    var archive = new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);

    var written = await archive.WriteAsync(ArchiveBatch.WholeStream(stream));
    var whileArchived = await store.ReadArchivedLivesAsync(stream);
    var restored = await archive.RestoreAsync(stream);

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(whileArchived).IsEmpty().Because("the archived deleted record left with its stream");
    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    var back = await store.ReadArchivedLivesAsync(stream);
    await Assert.That(back.Count).IsEqualTo(1).Because("the restore brings it back as an archived record");
    await Assert.That(back[0].DeletedId).IsEqualTo(deleting);
    await Assert.That(back[0].Model.Name).IsEqualTo("archived");
    await Assert.That(await _countAsync(stream)).IsEqualTo(1L).Because("only the live record is back in the table");
    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("live");
  }

  [Test]
  public async Task AnOperatorsPurge_RemovesTheStreamsArchivedRecordsAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = _store();
    var (purged, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { purged, other }) {
      await _insertAsync(stream, Guid.CreateVersion7(), _first, "archived");
    }
    await _archiveAsync();

    await _executeAsync($"SELECT count(*) FROM wh_purge_streams(ARRAY['{purged}']::uuid[], FALSE, gen_random_uuid(), 0, 'operator-1', 'test')");

    await Assert.That(await store.ReadArchivedLivesAsync(purged)).IsEmpty();
    await Assert.That((await store.ReadArchivedLivesAsync(other)).Count).IsEqualTo(1);
  }

  // The table registered for this test's perspective, its policy for rows of archived streams, and one event on a new
  // stream, so the stream can be archived whole.
  private async Task<Guid> _streamWithAnEventAsync(ArchivedStreamRowPolicy policy) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using (var registry = new NpgsqlCommand(
        "SELECT * FROM reconcile_perspective_registry(jsonb_build_array(jsonb_build_object('ClrTypeName', 'TestApp.DapperArchived+Model', "
        + "'TableName', @t::text, 'SchemaJson', jsonb_build_object(), 'SchemaHash', 'h', 'ServiceName', 'svc-dapper-archived', "
        + "'PerspectiveName', @p::text)), 'svc-dapper-archived')", conn)) {
      registry.Parameters.AddWithValue("t", TABLE_NAME);
      registry.Parameters.AddWithValue("p", PERSPECTIVE);
      await registry.ExecuteNonQueryAsync();
    }
    await RetentionSettingsWriter.WriteAsync(conn, "wh_settings",
      [ArchivedStreamRowPolicies.SettingFor([new KeyValuePair<string, ArchivedStreamRowPolicy>(PERSPECTIVE, policy)])], CancellationToken.None);
    var stream = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    await using var commit = new NpgsqlCommand("SELECT commit_handler_result(@req::jsonb)", conn);
    commit.Parameters.AddWithValue("req", $$"""
      {
        "instance_id": "{{Guid.NewGuid()}}", "service_name": "test", "host_name": "h", "process_id": 1,
        "new_outbox_messages": [{
          "MessageId": "{{eventId}}", "Destination": "out", "MessageType": "TestApp.DapperArchived.Placed", "EnvelopeType": null,
          "Envelope": {"Payload": {"Id": 1}, "MessageId": "{{eventId}}", "Hops": []},
          "Metadata": {}, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
        }]
      }
      """);
    await commit.ExecuteNonQueryAsync();
    return stream;
  }

  private DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> _store() =>
    new(ConnectionString, TABLE_NAME, _jsonOptions);

  private Task _archiveAsync() => _executeAsync($"SELECT wh_archive_deleted_lives('{TABLE_NAME}', interval '1 day', 1000)");

  private async Task _insertAsync(Guid stream, Guid deletedId, DateTimeOffset? deletedAt, string name) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      $"INSERT INTO {TABLE_NAME} (id, deleted_id, deleted_at, data) VALUES (@id, @d, @at, jsonb_build_object('Name', @name::text))", conn);
    cmd.Parameters.AddWithValue("id", stream);
    cmd.Parameters.AddWithValue("d", deletedId);
    cmd.Parameters.AddWithValue("at", (object?)deletedAt ?? DBNull.Value);
    cmd.Parameters.AddWithValue(nameof(name), name);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<long> _countAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM {TABLE_NAME} WHERE id = @id", conn);
    cmd.Parameters.AddWithValue("id", stream);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
