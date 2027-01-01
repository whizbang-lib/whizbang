// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The stepped key migration of framework-owned soft delete (#3063): a perspective table an earlier release created is
/// keyed by <c>id</c> alone; it gains <c>deleted_id</c> and <c>deleted_at</c>, a unique index on <c>(id, deleted_id)</c>
/// is built concurrently, the checks are validated, and the primary key is swapped onto that index only once no instance
/// of an earlier release is live, because such an instance's upsert names <c>ON CONFLICT (id)</c>. Each step is bounded
/// to one table, records its progress, and resumes where an interrupted one stopped. Writes go on throughout.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
[Category("Integration")]
[Category("Shard3")]
public class PerspectiveLifeKeyMigrationTests {
  private const string EARLIER_TABLE = "wh_per_earlier_order__store";

  [Test]
  public async Task AnEarlierReleasesTable_IsSteppedToTheLivesKey_WhileThatReleaseKeepsWritingAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_key_steps", openLivesGate: false);
    await _createEarlierTableAsync(db);
    var earlier = await _registerAsync(db, livesLevel: null);
    await _registerAsync(db, livesLevel: 1);
    await using var services = _services(db);
    var written = new List<Guid>();

    async Task writeAsEarlierReleaseAsync() {
      var id = Guid.CreateVersion7();
      written.Add(id);
      await _writeAsEarlierReleaseAsync(db, id, "earlier");
      // An update of the same row through the earlier release's conflict target.
      await _writeAsEarlierReleaseAsync(db, id, "earlier-updated");
    }

    await writeAsEarlierReleaseAsync();
    var stages = new List<PerspectiveLifeKeyStage>();
    for (var step = 0; step < 4; step++) {
      stages.Add(await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None));
      await writeAsEarlierReleaseAsync();
    }

    List<PerspectiveLifeKeyStage> expected = [PerspectiveLifeKeyStage.ColumnsAdded,
      PerspectiveLifeKeyStage.IndexBuilt,
      PerspectiveLifeKeyStage.Validated,
      PerspectiveLifeKeyStage.Validated,];
    await Assert.That(stages).IsEquivalentTo(expected).Because("one bounded step per call, and the swap waits while an earlier release is live");
    await Assert.That(await _primaryKeyAsync(db, EARLIER_TABLE)).IsEqualTo("id");

    await db.ExecuteAsync("DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", earlier));
    await new PerspectiveLivesGateStep(NullLogger<PerspectiveLivesGateStep>.Instance).OpenAsync(services, CancellationToken.None);
    var swapped = await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None);

    await Assert.That(swapped).IsEqualTo(PerspectiveLifeKeyStage.Swapped);
    await Assert.That(await _primaryKeyAsync(db, EARLIER_TABLE)).IsEqualTo("id,deleted_id");
    await Assert.That(await db.ScalarAsync<long>($"SELECT count(*) FROM {EARLIER_TABLE} WHERE deleted_id = @d AND deleted_at IS NULL",
      ("d", PerspectiveLives.LiveKey))).IsEqualTo(written.Count)
      .Because("every record an earlier release wrote, before and during the migration, is a live record");
    await Assert.That(await _earlierWriteFailsAsync(db)).IsTrue()
      .Because("after the swap no unique key on id alone remains, which is why the swap waits for earlier releases to stop");
  }

  /// <summary>
  /// The key column is added with its default, which PostgreSQL never writes into the rows already there, so an empty
  /// column is added and dropped with it and pg_squeeze writes every column out (#3442). Once: a dropped column counts
  /// toward the 1,600 a table may have, and no later cycle or start adds another.
  /// </summary>
  [Test]
  public async Task AddingTheKeyColumn_LeavesTheTableSafeToSqueeze_AndNoLaterCycleAddsAColumnAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_sq_key", openLivesGate: false);
    await _createEarlierTableAsync(db);
    await _writeAsEarlierReleaseAsync(db, Guid.CreateVersion7(), "row");
    await using var services = _services(db);

    await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None);

    await Assert.That(await _attributesAsync(db, EARLIER_TABLE)).IsEqualTo((10, 1)).Because("the two life columns and one dropped one");
    for (var cycle = 0; cycle < 4; cycle++) {
      await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None);
    }
    await Assert.That(await _attributesAsync(db, EARLIER_TABLE)).IsEqualTo((10, 1));
  }

  /// <summary>
  /// The schema pass does the same for a table an earlier release created, and a start that applies the table's SQL again
  /// adds nothing. A table this release creates has every column written and needs no dropped one.
  /// </summary>
  [Test]
  public async Task TheSchemaPass_LeavesAnEarlierReleasesTableSafeToSqueeze_AndNoLaterStartAddsAColumnAsync() {
    const string TABLE = LivesDatabase.ORDER_TABLE;
    await using var db = await LivesDatabase.CreateAsync("lives_sq_schema");
    await Assert.That((await _attributesAsync(db, TABLE)).Dropped).IsEqualTo(0);
    await db.ExecuteAsync($"DROP TABLE {TABLE} CASCADE");
    await db.ExecuteAsync($"""
      CREATE TABLE {TABLE} (
        id UUID NOT NULL PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, version INTEGER NOT NULL)
      """);
    await db.ExecuteAsync($"INSERT INTO {TABLE} VALUES (gen_random_uuid(), '{{}}', '{{}}', '{{}}', NOW(), NOW(), 1)");

    await _startAgainAsync(db);

    var added = await _attributesAsync(db, TABLE);
    await Assert.That(await db.ScalarAsync<bool>(
      $"SELECT atthasmissing FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attname = 'deleted_id'")).IsTrue();
    await Assert.That(added.Dropped).IsEqualTo(1);
    await _startAgainAsync(db);
    await _startAgainAsync(db);
    await Assert.That(await _attributesAsync(db, TABLE)).IsEqualTo(added);
  }

  // A start that finds no record of the perspective tables applies the SQL of each again.
  private static async Task _startAgainAsync(LivesDatabase db) {
    await db.ExecuteAsync("DELETE FROM wh_schema_migrations WHERE file_name LIKE 'perspective:%'");
    await using var context = db.Context();
    await context.EnsureWhizbangDatabaseInitializedAsync();
  }

  /// <summary>Every column the table has had, and how many of them are dropped.</summary>
  private static async Task<(int All, int Dropped)> _attributesAsync(LivesDatabase db, string table) => (
    await db.ScalarAsync<int>($"SELECT relnatts::int FROM pg_class WHERE oid = '{table}'::regclass"),
    await db.ScalarAsync<int>($"SELECT count(*)::int FROM pg_attribute WHERE attrelid = '{table}'::regclass AND attisdropped"));

  [Test]
  public async Task AnInterruptedIndexBuild_IsDroppedAndBuiltAgainAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_resume", openLivesGate: false);
    await _createEarlierTableAsync(db);
    await _writeAsEarlierReleaseAsync(db, Guid.CreateVersion7(), "row");
    await using var services = _services(db);
    await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None);
    var index = PerspectiveLifeKeyMigration.IndexName(EARLIER_TABLE);
    // What a build interrupted by a crash leaves: an invalid index under the name.
    await db.ExecuteAsync($"CREATE UNIQUE INDEX {index} ON {EARLIER_TABLE} (id, deleted_id)");
    await db.ExecuteAsync($"UPDATE pg_index SET indisvalid = false WHERE indexrelid = '{index}'::regclass");

    var stage = await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None);

    await Assert.That(stage).IsEqualTo(PerspectiveLifeKeyStage.IndexBuilt);
    await Assert.That(await db.ScalarAsync<bool>($"SELECT indisvalid FROM pg_index WHERE indexrelid = '{index}'::regclass")).IsTrue();
  }

  [Test]
  public async Task TheProgress_RecordsEachStage_AndASwappedTableIsLeftAloneAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_progress", openLivesGate: false);
    await _createEarlierTableAsync(db);
    await _registerAsync(db, livesLevel: 1);
    await using var services = _services(db);
    await new PerspectiveLivesGateStep(NullLogger<PerspectiveLivesGateStep>.Instance).OpenAsync(services, CancellationToken.None);

    for (var step = 0; step < 4; step++) {
      await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None);
    }
    var indexes = await db.ScalarAsync<long>($"SELECT count(*) FROM pg_indexes WHERE tablename = '{EARLIER_TABLE}'");
    var again = await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, EARLIER_TABLE, CancellationToken.None);

    await Assert.That(again).IsEqualTo(PerspectiveLifeKeyStage.Swapped);
    await Assert.That(await db.ScalarAsync<long>($"SELECT count(*) FROM pg_indexes WHERE tablename = '{EARLIER_TABLE}'")).IsEqualTo(indexes);
    await Assert.That(await db.ScalarAsync<short>(
      "SELECT stage FROM wh_perspective_life_keys WHERE table_name = @t", ("t", EARLIER_TABLE))).IsEqualTo((short)PerspectiveLifeKeyStage.Swapped);
    await Assert.That(await db.ScalarAsync<long>(
      "SELECT count(*) FROM wh_perspective_life_keys WHERE table_name = @t AND columns_added_at IS NOT NULL AND index_built_at IS NOT NULL "
      + "AND validated_at IS NOT NULL AND swapped_at IS NOT NULL", ("t", EARLIER_TABLE))).IsEqualTo(1L);
  }

  [Test]
  public async Task ATableThisReleaseCreated_IsAlreadyKeyedByItsLives_AndRecordedSoAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_key_fresh");
    await using var services = _services(db);

    var stage = await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, LivesDatabase.ORDER_TABLE, CancellationToken.None);

    await Assert.That(stage).IsEqualTo(PerspectiveLifeKeyStage.Swapped);
    await Assert.That(await _primaryKeyAsync(db, LivesDatabase.ORDER_TABLE)).IsEqualTo("id,deleted_id");
  }

  // The gate step as the maintenance worker runs it: resolved from the host's services and given a pass. The connection
  // names no schema here, so the gate is called through the connection's own search path.
  [Test]
  public async Task TheLivesGateStep_ResolvedFromTheHost_OpensTheGate_ThroughAConnectionThatNamesNoSchemaAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_gate_step", openLivesGate: false);
    await _registerAsync(db, livesLevel: 1);
    await using var services = new ServiceCollection()
      .AddLogging()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, Schema: null))
      .BuildServiceProvider();
    var step = PerspectiveLivesGateStep.FromServices(services);

    await step.RunAsync(new MaintenanceRunContext {
      Services = services,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = DateTimeOffset.UnixEpoch,
    });

    await Assert.That(step.Name).IsEqualTo("perspective-lives-gate");
    await Assert.That(await db.ScalarAsync<long>("SELECT count(*) FROM wh_settings WHERE setting_key = 'perspective_lives'"))
      .IsEqualTo(1L).Because("every live instance keeps lives, so the pass opens the gate");
  }

  [Test]
  public async Task TheLivesGateStep_IsMadeForAHostWithNoLogging_AndRefusesNoServicesOrNoPassAsync() {
    await using var noLogging = new ServiceCollection().BuildServiceProvider();
    await Assert.That(PerspectiveLivesGateStep.FromServices(noLogging).Name).IsEqualTo("perspective-lives-gate");
    await Assert.That(() => PerspectiveLivesGateStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await new PerspectiveLivesGateStep(NullLogger<PerspectiveLivesGateStep>.Instance).RunAsync(null!))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await new PerspectiveLivesGateStep(NullLogger<PerspectiveLivesGateStep>.Instance)
        .OpenAsync(null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ADatabaseNoInstanceHasRegisteredIn_StartsWithTheLivesGateOpenAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_fresh");

    await Assert.That(await db.ScalarAsync<string>("SELECT setting_value FROM wh_settings WHERE setting_key = 'perspective_lives'"))
      .IsEqualTo("1").Because("no earlier release can be live in a database this release creates (migration 1350)");
  }

  [Test]
  public async Task BeforeTheGateOpens_ADelete_IsHeld_AndLandsOnceItOpensAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_gate_hold", openLivesGate: false);
    var order = Guid.CreateVersion7();
    var created = await db.StoreAsync(order, new LivesOrderCreated(order, "order"));
    var canceled = await db.StoreAsync(order, new LivesOrderCanceled(order));

    var held = await _runCatchingAsync(db, order, created, canceled);
    await Assert.That(held).IsTypeOf<PerspectiveLivesKeyPendingException>()
      .Because("while an instance of an earlier release may be live, it would update a deleted record as if it were live");
    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, order)).IsEmpty().Because("nothing was written");

    await _registerAsync(db, livesLevel: 1);
    await using (var services = _services(db)) {
      await new PerspectiveLivesGateStep(NullLogger<PerspectiveLivesGateStep>.Instance).OpenAsync(services, CancellationToken.None);
    }
    await Assert.That(await _runCatchingAsync(db, order, created, canceled)).IsNull();
    var lives = await db.LivesAsync(LivesDatabase.ORDER_TABLE, order);
    await Assert.That(lives.Single().DeletedId).IsEqualTo(canceled.MessageId.Value);
  }

  [Test]
  public async Task BeforeTheKeySwap_ANewLifeBesideADeletedOne_IsHeld_AndLandsAfterItAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_key_hold");
    // The orders table as the schema pass leaves an earlier release's table: the columns are there, the key is still id.
    await db.ExecuteAsync($"ALTER TABLE {LivesDatabase.ORDER_TABLE} DROP CONSTRAINT {LivesDatabase.ORDER_TABLE}_pkey");
    await db.ExecuteAsync($"ALTER TABLE {LivesDatabase.ORDER_TABLE} ADD CONSTRAINT {LivesDatabase.ORDER_TABLE}_pkey PRIMARY KEY (id)");
    var order = Guid.CreateVersion7();
    var created = await db.StoreAsync(order, new LivesOrderCreated(order, "first"));
    var canceled = await db.StoreAsync(order, new LivesOrderCanceled(order));
    var reopened = await db.StoreAsync(order, new LivesOrderReopened(order, "second"));

    await Assert.That(await _runCatchingAsync(db, order, created, canceled)).IsNull()
      .Because("a delete moves the one record aside, which the single-record key allows");
    var held = await _runCatchingAsync(db, order, reopened);
    await Assert.That(held).IsTypeOf<PerspectiveLivesKeyPendingException>();

    await _registerAsync(db, livesLevel: 1);
    await using (var services = _services(db)) {
      for (var step = 0; step < 4; step++) {
        await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, LivesDatabase.ORDER_TABLE, CancellationToken.None);
      }
    }
    await Assert.That(await _runCatchingAsync(db, order, reopened)).IsNull();

    var lives = await db.LivesAsync(LivesDatabase.ORDER_TABLE, order);
    List<Guid> expected = [PerspectiveLives.LiveKey, canceled.MessageId.Value];
    await Assert.That(lives.Select(l => l.DeletedId).ToList())
      .IsEquivalentTo(expected);
  }

  // -------------------------------------------------------------------------------------------

  private static ServiceProvider _services(LivesDatabase db) =>
    new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, "public"))
      .BuildServiceProvider();

  private static async Task<Exception?> _runCatchingAsync(LivesDatabase db, Guid order, params MessageEnvelope<IEvent>[] batch) {
    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var runner = new LivesOrdersRunner(sp, sp.GetRequiredService<ILogger<LivesOrdersRunner>>(), db.Events,
      sp.GetRequiredService<IPerspectiveStore<LivesOrder>>(), sp.GetRequiredService<IServiceScopeFactory>());
    try {
      await runner.RunWithEventsAsync(order, LivesDatabase.ORDERS, null, batch);
      return null;
    } catch (Exception ex) {
      return ex is AggregateException { InnerException: { } inner } ? inner : ex;
    }
  }

  // The table as a release before #3063 created it: keyed by id, with no life columns.
  private static Task _createEarlierTableAsync(LivesDatabase db) => db.ExecuteAsync($"""
    CREATE TABLE {EARLIER_TABLE} (
      id UUID NOT NULL PRIMARY KEY,
      data JSONB NOT NULL,
      metadata JSONB NOT NULL,
      scope JSONB NOT NULL,
      created_at TIMESTAMPTZ NOT NULL,
      updated_at TIMESTAMPTZ NOT NULL,
      version INTEGER NOT NULL)
    """);

  // The earlier release's upsert, whose conflict target is id alone.
  private static Task _writeAsEarlierReleaseAsync(LivesDatabase db, Guid id, string name) => db.ExecuteAsync($"""
    INSERT INTO {EARLIER_TABLE} (id, data, metadata, scope, created_at, updated_at, version)
    VALUES (@id, jsonb_build_object('Name', @name::text), jsonb_build_object(), jsonb_build_object(), NOW(), NOW(), 1)
    ON CONFLICT (id) DO UPDATE SET data = EXCLUDED.data, version = {EARLIER_TABLE}.version + 1
    """, ("id", id), ("name", name));

  private static async Task<bool> _earlierWriteFailsAsync(LivesDatabase db) {
    try {
      await _writeAsEarlierReleaseAsync(db, Guid.CreateVersion7(), "late");
      return false;
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidColumnReference) {
      return true;
    }
  }

  private static Task<string?> _primaryKeyAsync(LivesDatabase db, string table) => db.ScalarAsync<string>($"""
    SELECT string_agg(a.attname, ',' ORDER BY k.ord)
    FROM pg_index i
    CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
    JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
    WHERE i.indrelid = '{table}'::regclass AND i.indisprimary
    """);

  // A live instance: of this release (its heartbeat says it keeps perspective lives) or of an earlier one (says nothing).
  private static async Task<Guid> _registerAsync(LivesDatabase db, int? livesLevel) {
    var id = (Guid)TrackedGuid.New();
    var metadata = livesLevel is { } level ? $$"""{"{{HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY}}": {{level}}}""" : "{}";
    await db.ExecuteAsync("SELECT record_heartbeat(@i, 'svc', 'instance', 2, @m::jsonb)", ("i", id), ("m", metadata));
    return id;
  }
}
