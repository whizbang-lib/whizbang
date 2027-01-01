// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The edges of the lives key migration and the soft-delete marker backfill (#3063), through a connection that names no
/// schema (the connection's search path decides): a table not created yet is pending; a table an earlier release made
/// without a primary key has its unique index built once its rows allow it and is given one; a flag marker moves the
/// records it says are deleted; a table that keeps no lives is left as it is; and nothing is backfilled before the lives
/// gate opens.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/PerspectiveLifeKeyMigration.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class PerspectiveLifeKeyEdgeTests {
  private const string UNKEYED_TABLE = "wh_per_unkeyed_order__store";
  private const string FLAG_TABLE = "wh_per_flagged_order__store";
  private const string PLAIN_TABLE = "wh_per_plain_flagged__store";
  private const string FLAG_PERSPECTIVE = "Tests.FlaggedOrders";
  private const string PLAIN_PERSPECTIVE = "Tests.PlainFlaggedOrders";

  private sealed record FlaggedOrder(bool IsGone);

  static PerspectiveLifeKeyEdgeTests() {
    // A flag marker of a perspective only these tests register tables for: registering it elsewhere moves nothing.
    PerspectiveSoftDeleteMarkers.Register(FLAG_PERSPECTIVE, typeof(FlaggedOrder), "IsGone", true);
    PerspectiveSoftDeleteMarkers.Register(PLAIN_PERSPECTIVE, typeof(FlaggedOrder), "IsGone", true);
  }

  [Test]
  public async Task ATableWithNoPrimaryKey_IsIndexedOnceItsRowsAllow_AndGivenOne_AndAMissingTableIsPendingAsync() {
    await using var db = await LivesDatabase.CreateAsync("key_unkeyed");
    await db.ExecuteAsync($$"""
      CREATE TABLE {{UNKEYED_TABLE}} (
        id UUID NOT NULL, data JSONB NOT NULL, metadata JSONB NOT NULL DEFAULT '{}', scope JSONB NOT NULL DEFAULT '{}',
        created_at TIMESTAMPTZ NOT NULL DEFAULT now(), updated_at TIMESTAMPTZ NOT NULL DEFAULT now(), version INT NOT NULL DEFAULT 1)
      """);
    var twice = Guid.CreateVersion7();
    await db.ExecuteAsync($"INSERT INTO {UNKEYED_TABLE} (id, data) VALUES (@id, '{{}}'), (@id, '{{}}')", ("id", twice));
    await using var services = _services(db);

    var missing = await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, "wh_per_not_created__store", CancellationToken.None);
    var columns = await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, UNKEYED_TABLE, CancellationToken.None);
    var duplicated = await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, UNKEYED_TABLE, CancellationToken.None);
    await db.ExecuteAsync($"DELETE FROM {UNKEYED_TABLE} WHERE ctid = (SELECT ctid FROM {UNKEYED_TABLE} WHERE id = @id LIMIT 1)", ("id", twice));
    var stages = new List<PerspectiveLifeKeyStage>();
    for (var step = 0; step < 3; step++) {
      stages.Add(await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, UNKEYED_TABLE, CancellationToken.None));
    }

    await Assert.That(missing).IsEqualTo(PerspectiveLifeKeyStage.Pending).Because("a table not created yet has nothing to step");
    await Assert.That(columns).IsEqualTo(PerspectiveLifeKeyStage.ColumnsAdded);
    await Assert.That(duplicated).IsEqualTo(PerspectiveLifeKeyStage.ColumnsAdded)
      .Because("two records of one stream on one life leave the unique index unbuilt; the table stays at its columns");
    await Assert.That(stages[^1]).IsEqualTo(PerspectiveLifeKeyStage.Swapped);
    await Assert.That(await db.ScalarAsync<string>(
        $"SELECT conname::text FROM pg_constraint WHERE conrelid = '{UNKEYED_TABLE}'::regclass AND contype = 'p'"))
      .IsEqualTo(UNKEYED_TABLE + "_pkey").Because("a table that had no primary key is given one, on its lives");
  }

  // PostgreSQL truncates an identifier past 63 bytes, so two long table names sharing a prefix would name one index: a name
  // that does not fit keeps its first 54 characters and a digest of the whole, as the generators name theirs.
  [Test]
  public async Task TheLivesIndexName_FitsAnIdentifier_AndTwoLongTablesSharingAPrefixNameTwoIndexesAsync() {
    var prefix = new string('t', 60);
    var first = PerspectiveLifeKeyMigration.IndexName(prefix + "_first__store");
    var second = PerspectiveLifeKeyMigration.IndexName(prefix + "_second__store");

    await Assert.That(PerspectiveLifeKeyMigration.IndexName("wh_per_order__store")).IsEqualTo("wh_per_order__store_lives_key");
    await Assert.That(first.Length).IsEqualTo(63);
    await Assert.That(first).StartsWith(new string('t', 54) + "_");
    await Assert.That(first).IsNotEqualTo(second).Because("the digest of the whole name tells them apart");
    await Assert.That(PerspectiveLifeKeyMigration.IndexName(prefix + "_first__store")).IsEqualTo(first).Because("the name is deterministic");
  }

  [Test]
  [NotInParallel(nameof(PerspectiveSoftDeleteMarkers))]   // registers soft-delete markers in the process-wide PerspectiveSoftDeleteMarkers registry
  public async Task TheBackfill_MovesWhatAFlagMarksDeleted_AndLeavesATableThatKeepsNoLivesAsync() {
    await using var db = await LivesDatabase.CreateAsync("key_flags");
    var (flagged, kept, plain) = await _seedFlagsAsync(db);
    await using var services = _services(db);

    var moved = await PerspectiveSoftDeleteBackfill.RunAsync(services, CancellationToken.None);

    await Assert.That(moved).IsEqualTo(1L);
    await Assert.That(await _deletedIdAsync(db, FLAG_TABLE, flagged.Id)).IsEqualTo(flagged.EventId)
      .Because("a record whose flag is true is moved aside, keyed by the last event it applied");
    await Assert.That(await _deletedIdAsync(db, FLAG_TABLE, kept.Id)).IsEqualTo(PerspectiveLives.LiveKey);
    await Assert.That(await db.ScalarAsync<bool>($"SELECT (data->>'IsGone')::boolean FROM {PLAIN_TABLE} WHERE id = @id", ("id", plain)))
      .IsTrue().Because("a table with no life columns keeps no lives, so its records stay as they are");
  }

  [Test]
  [NotInParallel(nameof(PerspectiveSoftDeleteMarkers))]   // registers soft-delete markers in the process-wide PerspectiveSoftDeleteMarkers registry
  public async Task TheBackfillStep_WaitsForTheLivesGate_ThenBackfillsAsync() {
    await using var db = await LivesDatabase.CreateAsync("key_flag_gate", openLivesGate: false);
    var (flagged, _, _) = await _seedFlagsAsync(db);
    await using var services = _services(db);
    var step = new PerspectiveSoftDeleteBackfillStep();

    await step.RunAsync(_pass(services));
    var whileClosed = await _deletedIdAsync(db, FLAG_TABLE, flagged.Id);
    await db.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES ('perspective_lives', '1', 'integer', 'test: the gate opened', NOW(), 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1'
      """);
    await step.RunAsync(_pass(services));

    await Assert.That(whileClosed).IsEqualTo(PerspectiveLives.LiveKey)
      .Because("an earlier release still live would update a moved record as if it were live");
    await Assert.That(await _deletedIdAsync(db, FLAG_TABLE, flagged.Id)).IsEqualTo(flagged.EventId);
  }

  // A lives table and a table with no life columns, both registered for a flag marker: a flagged and an unflagged record in
  // the first, a flagged one in the second.
  private static async Task<((Guid Id, Guid EventId) Flagged, (Guid Id, Guid EventId) Kept, Guid Plain)> _seedFlagsAsync(LivesDatabase db) {
    await db.ExecuteAsync($$"""
      CREATE TABLE {{FLAG_TABLE}} (
        id UUID NOT NULL, deleted_id UUID NOT NULL DEFAULT '{{PerspectiveLives.LiveKey}}', deleted_at TIMESTAMPTZ,
        data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL DEFAULT '{}',
        created_at TIMESTAMPTZ NOT NULL DEFAULT now(), updated_at TIMESTAMPTZ NOT NULL DEFAULT now(), version INT NOT NULL DEFAULT 1,
        PRIMARY KEY (id, deleted_id));
      CREATE TABLE {{PLAIN_TABLE}} (
        id UUID PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL DEFAULT '{}',
        created_at TIMESTAMPTZ NOT NULL DEFAULT now(), updated_at TIMESTAMPTZ NOT NULL DEFAULT now(), version INT NOT NULL DEFAULT 1);
      INSERT INTO wh_perspective_registry (clr_type_name, table_name, schema_json, schema_hash, service_name, perspective_names) VALUES
        ('Tests.FlaggedOrder', '{{FLAG_TABLE}}', '{}'::jsonb, 'h', 'svc', ARRAY['{{FLAG_PERSPECTIVE}}']),
        ('Tests.PlainFlaggedOrder', '{{PLAIN_TABLE}}', '{}'::jsonb, 'h', 'svc', ARRAY['{{PLAIN_PERSPECTIVE}}']);
      """);
    var flagged = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var kept = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var plain = Guid.CreateVersion7();
    foreach (var (table, id, eventId, gone) in new[] {
        (FLAG_TABLE, flagged.Item1, flagged.Item2, true), (FLAG_TABLE, kept.Item1, kept.Item2, false), (PLAIN_TABLE, plain, Guid.CreateVersion7(), true) }) {
      await db.ExecuteAsync(
        $"INSERT INTO {table} (id, data, metadata) VALUES (@id, jsonb_build_object('IsGone', @gone), jsonb_build_object('EventId', @e::text))",
        ("id", id), ("gone", gone), ("e", eventId));
    }
    return (flagged, kept, plain);
  }

  private static Task<Guid> _deletedIdAsync(LivesDatabase db, string table, Guid id) =>
    db.ScalarAsync<Guid>($"SELECT deleted_id FROM {table} WHERE id = @id", ("id", id));

  private static MaintenanceRunContext _pass(IServiceProvider services) => new() {
    Services = services,
    Trigger = MaintenanceRunTrigger.Interval,
    Admission = MaintenanceRunAdmission.Settled,
    StartedAt = DateTimeOffset.UnixEpoch,
  };

  // A connection that names no schema: the statements resolve through its search path.
  private static ServiceProvider _services(LivesDatabase db) =>
    new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, Schema: null))
      .BuildServiceProvider();
}
