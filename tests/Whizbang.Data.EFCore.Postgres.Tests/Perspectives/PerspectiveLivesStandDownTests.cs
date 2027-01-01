// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.Versioning;
using static Whizbang.Data.EFCore.Postgres.Tests.Perspectives.PerspectiveLivesStandDownFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #3063: once perspective records keep lives, a release before them is refused at startup with a message that says what
/// to do, as a release before stream order rule 2 is (1207), never left to fail its writes part way. Started once with
/// its lossy rollback allowed, it reverses 1350 and the lives row: every deleted record goes, each perspective table is
/// keyed by id again, and it serves.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1350_APerspectiveRecordHasLives.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1350_APerspectiveRecordHasLives.down.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class PerspectiveLivesStandDownTests : EFCoreTestBase {
  private const string PLATFORM_LOSSY_KEY = "Whizbang:Startup:Platform:AllowLossyRollback";
  private const string TABLE = "wh_per_standdown_orders";
  private const string LIVE = "00000000-0000-0000-0000-000000000000";

  [Test]
  public async Task OnceLivesAreInForce_TheReleaseBeforeThem_StandsDown_NamingItself_TheReleaseThatKeepsThem_AndTheWaysOutAsync() {
    await using var conn = await _openAsync();
    _ = await OpenTheGateAsync(conn);
    var keptBy = await ScalarAsync<string>(conn, """
      SELECT v.library_version FROM wh_schema_migrations m JOIN wh_schema_versions v ON v.id = m.applied_version_id
      WHERE m.file_name LIKE '1350\_%'
      """);
    var older = await MakeTheReleaseBeforeLivesAsync(conn);

    var verdict = await AssessAsync(conn, older, SchemaGateOverrides.None);

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(verdict.Reason).Contains($"library {OLDER_LIBRARY}").Because("it names this release");
    await Assert.That(verdict.Reason).Contains(LIVES_ROW_PREFIX).Because("it names lives");
    await Assert.That(verdict.Reason).Contains($"(applied by library {keptBy},").Because("it names the release that keeps them");
    await Assert.That(verdict.Reason).Contains("deploy the release that keeps them or newer");
    await Assert.That(verdict.Reason).Contains(PLATFORM_LOSSY_KEY);
  }

  [Test]
  public async Task TheGate_RecordsLivesOnce_WhicheverCallFindsThemInForceAsync() {
    await using var conn = await _openAsync();

    var first = await OpenTheGateAsync(conn);
    var second = await ScalarAsync<string>(conn, "SELECT wh_open_perspective_lives_gate()");

    await Assert.That(first).StartsWith("open").Because("a database no instance had registered in started with lives in force");
    await Assert.That(second).StartsWith("open");
    await Assert.That(await ScalarAsync<long>(conn,
      $"SELECT count(*) FROM wh_schema_migrations WHERE file_name LIKE '{LIVES_ROW_PREFIX}%' AND reversal = 'lossy'"))
      .IsEqualTo(1L).Because("the gate records lives the first time it finds them in force, and never twice");
  }

  [Test]
  public async Task WhileLivesAreNotInForce_NothingIsRecorded_SoARollingDeployIsAsItWasAsync() {
    await using var conn = await _openAsync();
    await ExecuteAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'perspective_lives'");
    await ExecuteAsync(conn, "SELECT record_heartbeat(@i, 'svc', 'earlier', 1, '{}'::jsonb)", ("i", Guid.CreateVersion7()));

    var gate = await ScalarAsync<string>(conn, "SELECT wh_open_perspective_lives_gate()");

    await Assert.That(gate).StartsWith("closed");
    await Assert.That(await ScalarAsync<long>(conn, $"SELECT count(*) FROM wh_schema_migrations WHERE file_name LIKE '{LIVES_ROW_PREFIX}%'"))
      .IsEqualTo(0L);
  }

  [Test]
  public async Task WithItsLossyRollbackAllowed_TheReleaseBeforeLives_Rolls1350Back_KeysEachTableByIdAgain_AndServesAsync() {
    await using var conn = await _openAsync();
    await ExecuteAsync(conn, $"""
      CREATE TABLE {TABLE} (
        id uuid NOT NULL, deleted_id uuid NOT NULL DEFAULT '{LIVE}', deleted_at timestamptz, data jsonb NOT NULL,
        CONSTRAINT {TABLE}_pkey PRIMARY KEY (id, deleted_id));
      """);
    var stream = Guid.CreateVersion7();
    await ExecuteAsync(conn, $"""
      INSERT INTO {TABLE} (id, data) VALUES (@s, jsonb_build_object('life', 'live'));
      INSERT INTO {TABLE} (id, deleted_id, deleted_at, data) VALUES (@s, @d, now(), jsonb_build_object('life', 'deleted'));
      """, ("s", stream), ("d", Guid.CreateVersion7()));
    // Two streams archived whole while lives were kept: one as an array of its live and deleted records, one whose only
    // record was a deleted one (#3063).
    var archived = Guid.CreateVersion7();
    var archivedDeleted = Guid.CreateVersion7();
    foreach (var id in new[] { archived, archivedDeleted }) {
      await ExecuteAsync(conn, """
        INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version)
        VALUES (@s, 'StandDownOrder', NOW(), NOW(), 1)
        """, ("s", id));
    }
    await ExecuteAsync(conn, $"""
      INSERT INTO wh_event_archive_rows (stream_id, table_name, row_data) VALUES
        (@a, '{TABLE}', jsonb_build_array(
           jsonb_build_object('id', @a, 'deleted_id', @d, 'deleted_at', now(), 'data', jsonb_build_object('life', 'archived-deleted')),
           jsonb_build_object('id', @a, 'deleted_id', '{LIVE}', 'deleted_at', NULL, 'data', jsonb_build_object('life', 'archived-live')))),
        (@x, '{TABLE}', jsonb_build_object('id', @x, 'deleted_id', @d, 'deleted_at', now(), 'data', jsonb_build_object('life', 'gone')));
      """, ("a", archived), ("x", archivedDeleted), ("d", Guid.CreateVersion7()));
    _ = await OpenTheGateAsync(conn);
    var older = await MakeTheReleaseBeforeLivesAsync(conn);

    var verdict = await AssessAsync(conn, older, AllowLossyPlatformRollback);
    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.Migrate).Because(verdict.Reason);
    var reversed = await RollBackAsync(ConnectionString, older, verdict);
    var afterwards = await AssessAsync(conn, older, SchemaGateOverrides.None);

    await Assert.That(reversed).IsEqualTo(2).Because("1350 and the lives row");
    await Assert.That(await ScalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE}")).IsEqualTo(1L)
      .Because("the rollback is lossy: a deleted record goes, so the table holds one record per stream");
    await Assert.That(await ScalarAsync<string>(conn, $"SELECT data->>'life' FROM {TABLE}")).IsEqualTo("live");
    await Assert.That(await ScalarAsync<string>(conn, $"""
      SELECT string_agg(a.attname, ',' ORDER BY a.attname)
      FROM pg_constraint c JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = ANY(c.conkey)
      WHERE c.conrelid = '{TABLE}'::regclass AND c.contype = 'p' AND c.conname = '{TABLE}_pkey'
      """)).IsEqualTo("id").Because("an earlier release's upsert names ON CONFLICT (id)");
    await ExecuteAsync(conn, $"INSERT INTO {TABLE} (id, data) VALUES (@s, jsonb_build_object('life', 'again')) ON CONFLICT (id) DO UPDATE SET data = EXCLUDED.data",
      ("s", stream));
    await Assert.That(await ScalarAsync<long>(conn,
      "SELECT count(*) FROM wh_settings WHERE setting_key = 'perspective_lives'")).IsEqualTo(0L);
    await Assert.That(afterwards.Verdict).IsEqualTo(StartupVerdict.Current).Because(afterwards.Reason);

    // The archive is in the earlier release's form: one record per stream and table, the live one, which its own
    // restore reads back; a stream archived with no live record keeps none.
    await Assert.That(await ScalarAsync<string>(conn, "SELECT jsonb_typeof(row_data) FROM wh_event_archive_rows WHERE stream_id = @a",
      ("a", archived))).IsEqualTo("object");
    await Assert.That(await ScalarAsync<long>(conn, "SELECT count(*) FROM wh_event_archive_rows WHERE stream_id = @x",
      ("x", archivedDeleted))).IsEqualTo(0L);
    var restored = await ScalarAsync<int>(conn, "SELECT _wh_restore_archived_stream_rows(@a)", ("a", archived));
    await Assert.That(restored).IsEqualTo(1);
    await Assert.That(await ScalarAsync<string>(conn, $"SELECT data->>'life' FROM {TABLE} WHERE id = @a", ("a", archived)))
      .IsEqualTo("archived-live");
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }
}
