// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2773: a read model's name is its read contract. The rows live in <c>&lt;table&gt;__store</c>, and
/// <c>wh_per_&lt;model&gt;</c> is a view the framework keeps over it. The schema pass opens each contract by renaming the
/// table to its store and putting a plain, trigger-free view in its place, so an earlier release still writing the old
/// name during a rolling deploy writes the store. Once every live instance reads contracts the window closes: a shared
/// vector model's view joins its vector table, and every contract view refuses writes.
/// </summary>
/// <docs>fundamentals/perspectives/read-contract</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/898_AReadModelsNameIsItsReadContract.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ReadContractSqlTests : EFCoreTestBase {
  private const string CONTRACT = "wh_per_rc_items";
  private const string STORE = "wh_per_rc_items__store";
  private const string VECTORS = "wh_per_rc_items__embedding_vectors";
  private const string READ_ALIAS = "wh_per_rc_items__read";
  private const string WRITE_VIEW = "wh_per_rc_items__rw";
  private const string EMPTY_JSON_OBJECT = "{}";
  private const string CLR_TYPE = "Rc.Items";

  private static readonly float[] _oneTwoThree = [1f, 2f, 3f];
  private static readonly float[] _fourFiveSix = [4f, 5f, 6f];

  /// <summary>
  /// Every test starts with the window open, as a database an earlier release is still writing has it. The test template
  /// ran its schema pass with no instance live, which closes the window.
  /// </summary>
  [Before(Test)]
  public async Task OpenTheWindowAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, "DELETE FROM wh_read_contract_window");
  }

  [Test]
  public async Task Open_RenamesTheTableToItsStore_KeepsItsRows_AndPutsAPlainViewAtItsNameAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    var id = Guid.CreateVersion7();
    await _insertAsync(conn, CONTRACT, id, null);

    var actions = await _followRenamesAsync(conn);

    await Assert.That(actions).IsEquivalentTo(["contract_opened"]);
    await Assert.That(await _kindAsync(conn, STORE)).IsEqualTo("r");
    await Assert.That(await _kindAsync(conn, CONTRACT)).IsEqualTo("v");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT} WHERE id = @id", ("id", id))).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>(conn,
      $"SELECT count(*) FROM pg_trigger WHERE tgrelid = '{CONTRACT}'::regclass AND NOT tgisinternal")).IsEqualTo(0L)
      .Because("while the window is open the view carries no trigger, so an earlier release's upserts reach the store");
  }

  [Test]
  public async Task Open_MovesEveryRowThatNamesTheTable_ToTheStoreAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    await _executeAsync(conn, $"""
      INSERT INTO wh_perspective_registry (clr_type_name, table_name, schema_json, schema_hash, service_name, created_at, updated_at)
      VALUES ('{CLR_TYPE}', '{CONTRACT}', '{EMPTY_JSON_OBJECT}', 'h', 'svc', now(), now())
      """);
    await _executeAsync(conn, $"INSERT INTO wh_stored_form_migrations (name, table_name, kind) VALUES ('{CONTRACT}.form', '{CONTRACT}', 'generated')");

    _ = await _followRenamesAsync(conn);

    // Every framework table with a table_name column, found from the catalog rather than listed by hand.
    var stillNamingTheContract = await _scalarAsync<long>(conn, $$"""
      SELECT count(*) FROM (
        SELECT (xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM %I.%I WHERE table_name::text = %L',
                 c.table_schema, c.table_name, '{{CONTRACT}}'), false, true, '')))[1]::text::bigint AS n
        FROM information_schema.columns c
        WHERE c.table_schema = current_schema() AND c.column_name = 'table_name' AND c.table_name LIKE 'wh\_%'
          AND c.table_name NOT LIKE 'wh\_per\_%'
          AND EXISTS (SELECT 1 FROM pg_class r WHERE r.relname = c.table_name AND r.relkind IN ('r', 'p')
                      AND r.relnamespace = current_schema()::regnamespace)
      ) counts WHERE n > 0
      """);
    await Assert.That(stillNamingTheContract).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<string>(conn,
      $"SELECT table_name FROM wh_perspective_registry WHERE clr_type_name = '{CLR_TYPE}'")).IsEqualTo(STORE);
    await Assert.That(await _scalarAsync<string>(conn,
      $"SELECT table_name FROM wh_stored_form_migrations WHERE name = '{CONTRACT}.form'")).IsEqualTo(STORE);
  }

  [Test]
  public async Task Open_IsIdempotent_AndAModelWithNoTableYet_IsOnlyRecordedAsync() {
    await using var conn = await _openAsync();

    var fresh = await _followRenamesAsync(conn);
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, STORE);
    await _defineAsync(conn);
    var again = await _followRenamesAsync(conn);

    await Assert.That(fresh).IsEmpty();
    await Assert.That(again).IsEmpty();
    await Assert.That(await _scalarAsync<string>(conn,
      $"SELECT store_name FROM wh_read_contracts WHERE contract_name = '{CONTRACT}'")).IsEqualTo(STORE);
    await Assert.That(await _kindAsync(conn, CONTRACT)).IsEqualTo("v");
  }

  [Test]
  public async Task Open_WhenTheStoreIsATableAlready_RenamesNothing_AndSaysBothExistAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, STORE);

    var actions = await _followRenamesAsync(conn);

    await Assert.That(actions).IsEquivalentTo(["both_exist"]);
    await Assert.That(await _kindAsync(conn, CONTRACT)).IsEqualTo("r");
  }

  [Test]
  public async Task Open_WaitsForAnEarlierReleasesRebuildInFlight_AndALaterStartCompletesItAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    var id = Guid.CreateVersion7();
    await _insertAsync(conn, CONTRACT, id, null);
    // An earlier release, still live, is rebuilding the table blue-green: its shadow holds the rows it replays, and its
    // swap will rename the table away and put the shadow in its place (keeping the previous one).
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT + "_bg");
    var older = await _registerInstanceAsync(conn, "{}");

    var refused = await Assert.ThrowsAsync<PostgresException>(() => _followRenamesAsync(conn));
    var kindWhileWaiting = await _kindAsync(conn, CONTRACT);
    var storeWhileWaiting = await _kindAsync(conn, STORE);
    // The rebuild swaps and the earlier release goes; the next start opens the contract.
    await _executeAsync(conn, $"DROP TABLE {CONTRACT}_bg");
    await _executeAsync(conn, "DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", older));
    var actions = await _followRenamesAsync(conn);

    await Assert.That(refused!.MessageText).Contains("rebuild").And.Contains(CONTRACT + "_bg");
    await Assert.That(kindWhileWaiting).IsEqualTo("r").Because("nothing is renamed while the rebuild may still swap the table");
    await Assert.That(storeWhileWaiting).IsNull().Because("no store is created beside the table the rows are in");
    await Assert.That(actions).IsEquivalentTo(["contract_opened"]);
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT} WHERE id = @id", ("id", id))).IsEqualTo(1L);
  }

  [Test]
  public async Task Open_AShadowNoLiveEarlierReleaseCanSwap_DoesNotHoldItBackAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT + "_bg");
    _ = await _registerInstanceAsync(conn, "{\"read_contract_level\": 1}");

    var actions = await _followRenamesAsync(conn);

    await Assert.That(actions).IsEquivalentTo(["contract_opened"])
      .Because("a shadow left by a crash, with no earlier release live to swap it, is no rebuild in flight");
  }

  [Test]
  public async Task WhileTheWindowIsOpen_EveryWriteThroughTheContract_LandsInTheStoreAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    _ = await _followRenamesAsync(conn);
    var upserted = Guid.CreateVersion7();
    var copied = Guid.CreateVersion7();

    await _upsertAsync(conn, CONTRACT, upserted, 1);
    await _upsertAsync(conn, CONTRACT, upserted, 2);
    await _executeAsync(conn, $"UPDATE {CONTRACT} SET version = version + 10 WHERE id = @id", ("id", upserted));
    // A plain insert as well as the upsert: an earlier release's set-based writer inserts new rows this way. (No writer
    // COPYs into a read model's name: a rebuild's staging load copies into its shadow table.)
    await _insertAsync(conn, CONTRACT, copied, null);
    var beforeDelete = await _scalarAsync<long>(conn, $"SELECT count(*) FROM {STORE}");
    await _executeAsync(conn, $"DELETE FROM {CONTRACT} WHERE id = @id", ("id", copied));

    await Assert.That(await _scalarAsync<int>(conn, $"SELECT version FROM {STORE} WHERE id = @id", ("id", upserted))).IsEqualTo(13)
      .Because("the second upsert met the row on its key, and the update added ten");
    await Assert.That(beforeDelete).IsEqualTo(2L).Because("the insert through the view wrote the store");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {STORE}")).IsEqualTo(1L);
  }

  [Test]
  public async Task AnEarlierReleaseWritingThroughTheOpening_AndANewWriter_LoseNoRowsAsync() {
    await using var setup = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(setup, CONTRACT);
    await using var old = await _openAsync();
    await using var migrator = await _openAsync();
    var oldIds = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).ToList();
    var newIds = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).ToList();
    var shared = Guid.CreateVersion7();

    // An earlier release is part way through a transaction against the table when the new release opens the contract.
    await using var oldTransaction = await old.BeginTransactionAsync();
    await _upsertAsync(old, CONTRACT, oldIds[0], 1);
    await _upsertAsync(old, CONTRACT, shared, 1);
    var opening = _followRenamesAsync(migrator);
    await _awaitBlockedAsync(setup, migrator, opening);
    await oldTransaction.CommitAsync();
    var actions = await opening;

    // Both releases keep writing, each through its own name, one row in common.
    for (var i = 1; i < oldIds.Count; i++) {
      await _upsertAsync(old, CONTRACT, oldIds[i], 1);
      await _upsertAsync(migrator, STORE, newIds[i], 1);
    }
    await _upsertAsync(migrator, STORE, newIds[0], 1);
    await _upsertAsync(migrator, STORE, shared, 1);
    await _upsertAsync(old, CONTRACT, shared, 1);

    await Assert.That(actions).IsEquivalentTo(["contract_opened"]);
    await Assert.That(await _scalarAsync<long>(setup, $"SELECT count(*) FROM {STORE}")).IsEqualTo((long)(oldIds.Count + newIds.Count + 1));
    await Assert.That(await _scalarAsync<int>(setup, $"SELECT version FROM {STORE} WHERE id = @id", ("id", shared))).IsEqualTo(3)
      .Because("three upserts of one row, from both releases, all met it on its key");
  }

  [Test]
  public async Task TheWindow_StaysOpenWhileALiveInstanceDoesNotReadContracts_AndClosesOnceItDoesAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    _ = await _followRenamesAsync(conn);
    var older = await _registerInstanceAsync(conn, "{}");
    _ = await _registerInstanceAsync(conn, "{\"read_contract_level\": 1}");

    var first = await _closeAsync(conn);
    var stillWritable = Guid.CreateVersion7();
    await _upsertAsync(conn, CONTRACT, stillWritable, 1);
    await _executeAsync(conn,
      "UPDATE wh_service_instances SET metadata = metadata || '{\"read_contract_level\": 1}'::jsonb WHERE instance_id = @i", ("i", older));
    var second = await _closeAsync(conn);
    var third = await _closeAsync(conn);

    await Assert.That(first).IsEqualTo("open (1 of 2 live instances read the read contracts)");
    await Assert.That(second).IsEqualTo("closed now");
    await Assert.That(third).IsEqualTo("closed");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {STORE} WHERE id = @id", ("id", stillWritable))).IsEqualTo(1L);
  }

  [Test]
  public async Task OnceClosed_EveryConsumerWriteThroughTheContract_IsRefusedNamingIt_AndTheStoreStillTakesWritesAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    var id = Guid.CreateVersion7();
    await _insertAsync(conn, CONTRACT, id, null);
    _ = await _followRenamesAsync(conn);
    await Assert.That(await _closeAsync(conn)).IsEqualTo("closed now").Because("no live instance, so nothing older to wait for");

    var insert = await Assert.ThrowsAsync<PostgresException>(() => _insertAsync(conn, CONTRACT, Guid.CreateVersion7(), null));
    var upsert = await Assert.ThrowsAsync<PostgresException>(() => _upsertAsync(conn, CONTRACT, id, 1));
    var update = await Assert.ThrowsAsync<PostgresException>(() =>
      _executeAsync(conn, $"UPDATE {CONTRACT} SET version = 5 WHERE id = @id", ("id", id)));
    var delete = await Assert.ThrowsAsync<PostgresException>(() =>
      _executeAsync(conn, $"DELETE FROM {CONTRACT} WHERE id = @id", ("id", id)));
    await _upsertAsync(conn, STORE, id, 1);

    await Assert.That(insert!.MessageText).Contains($"{CONTRACT} is the read contract of a Whizbang read model");
    await Assert.That(upsert).IsNotNull().Because("an INSERT ... ON CONFLICT is refused too");
    await Assert.That(update!.MessageText).Contains("read-only");
    await Assert.That(delete!.MessageText).Contains("read-only");
    await Assert.That(await _scalarAsync<int>(conn, $"SELECT version FROM {CONTRACT} WHERE id = @id", ("id", id))).IsEqualTo(2);
  }

  [Test]
  public async Task AClosedSharedContract_ReadsEveryVector_TheAliasReadsTheSameRows_AndOnlyTheWriteViewWritesAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    // An earlier release shared the field under the table's own name, and read it through <table>__read.
    await _executeAsync(conn, $"SELECT wh_share_vector_field('{CONTRACT}', 'embedding', '{VECTORS}', 3, '{READ_ALIAS}', NULL, NULL)");
    var a = Guid.CreateVersion7();
    var b = Guid.CreateVersion7();
    await _insertAsync(conn, CONTRACT, a, _oneTwoThree);

    _ = await _followRenamesAsync(conn, READ_ALIAS);
    await _executeAsync(conn, $"SELECT wh_share_vector_field('{STORE}', 'embedding', '{VECTORS}', 3, '{WRITE_VIEW}', NULL, NULL)");
    var duringWindow = await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT} WHERE embedding IS NOT NULL");
    await _insertAsync(conn, READ_ALIAS, b, _fourFiveSix);
    await Assert.That(await _closeAsync(conn)).IsEqualTo("closed now");

    await Assert.That(duringWindow).IsEqualTo(0L).Because("while the window is open the contract is the store as it is");
    foreach (var (id, vector) in new[] { (a, _oneTwoThree), (b, _fourFiveSix) }) {
      await Assert.That(await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {CONTRACT} WHERE id = @id", ("id", id)))
        .IsEquivalentTo(vector);
      await Assert.That(await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {READ_ALIAS} WHERE id = @id", ("id", id)))
        .IsEquivalentTo(vector);
    }
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT} WHERE embedding IS NOT NULL")).IsEqualTo(2L);
    var aliasWrite = await Assert.ThrowsAsync<PostgresException>(() => _insertAsync(conn, READ_ALIAS, Guid.CreateVersion7(), _oneTwoThree));
    await Assert.That(aliasWrite!.MessageText).Contains(READ_ALIAS);
    var written = Guid.CreateVersion7();
    await _insertAsync(conn, WRITE_VIEW, written, _fourFiveSix);
    await Assert.That(await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {CONTRACT} WHERE id = @id", ("id", written)))
      .IsEquivalentTo(_fourFiveSix);
  }

  [Test]
  public async Task AnEarlierReleasesSwapOfTheContractName_IsRefused_AndASwapOfTheStore_KeepsTheContractAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    _ = await _followRenamesAsync(conn);
    _ = await _closeAsync(conn);

    // An earlier release's rebuild captured the old name as its live table before the contract opened.
    var refused = await Assert.ThrowsAsync<PostgresException>(() =>
      _executeAsync(conn, $"SELECT wh_drop_shared_vector_view('{CONTRACT}')"));
    await Assert.That(refused!.MessageText).Contains("rebuild started by an earlier release");

    // This release's swap: the views go before the store is replaced and are defined again over the one swapped in.
    var id = Guid.CreateVersion7();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, STORE + "_bg");
    await _insertAsync(conn, STORE + "_bg", id, null);
    await _executeAsync(conn, $"""
      BEGIN;
      SELECT wh_drop_shared_vector_view('{STORE}');
      DROP TABLE {STORE};
      ALTER TABLE {STORE}_bg RENAME TO {STORE};
      SELECT wh_define_shared_vector_view('{STORE}');
      COMMIT;
      """);

    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT} WHERE id = @id", ("id", id))).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>(conn,
      $"SELECT count(*) FROM pg_trigger WHERE tgrelid = '{CONTRACT}'::regclass AND NOT tgisinternal")).IsEqualTo(1L)
      .Because("the closed contract refuses writes again over the rebuilt store");
  }

  [Test]
  public async Task AColumnAddedToTheStore_IsReadThroughTheContract_AndAnUnchangedOneIsNotRecreatedAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    _ = await _followRenamesAsync(conn);
    _ = await _closeAsync(conn);
    var oid = await _scalarAsync<uint>(conn, $"SELECT '{CONTRACT}'::regclass::oid");
    await _defineAsync(conn);
    var unchanged = await _scalarAsync<uint>(conn, $"SELECT '{CONTRACT}'::regclass::oid");

    await _executeAsync(conn, $"ALTER TABLE {STORE} ADD COLUMN label text");
    await _defineAsync(conn);
    var id = Guid.CreateVersion7();
    await _executeAsync(conn, $$"""
      INSERT INTO {{STORE}} (id, data, metadata, scope, created_at, updated_at, version, label)
      VALUES (@id, '{}', '{}', '{}', now(), now(), 1, 'kept')
      """, ("id", id));

    await Assert.That(unchanged).IsEqualTo(oid);
    await Assert.That(await _scalarAsync<string>(conn, $"SELECT label FROM {CONTRACT} WHERE id = @id", ("id", id))).IsEqualTo("kept");
  }

  [Test]
  public async Task ClearReadModels_EmptiesEachStore_NamedByItsReadModel_AndTheContractStillRefusesWritesAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    await _insertAsync(conn, CONTRACT, Guid.CreateVersion7(), null);
    _ = await _followRenamesAsync(conn);
    _ = await _closeAsync(conn);
    await _insertAsync(conn, STORE, Guid.CreateVersion7(), null);

    // A test fixture's reset, as it was written before the read contract: the name is a view now.
    var truncate = await Assert.ThrowsAsync<PostgresException>(() => _executeAsync(conn, $"TRUNCATE TABLE {CONTRACT} CASCADE"));
    var cleared = await _scalarAsync<int>(conn, $"SELECT wh_clear_read_models(ARRAY['{CONTRACT}'])");
    var again = await _scalarAsync<int>(conn, $"SELECT wh_clear_read_models(ARRAY['{STORE}', '{CONTRACT}'])");
    var write = await Assert.ThrowsAsync<PostgresException>(() => _insertAsync(conn, CONTRACT, Guid.CreateVersion7(), null));

    await Assert.That(truncate!.SqlState).IsEqualTo("42809").Because("control: TRUNCATE of a read model's name meets the view");
    await Assert.That(cleared).IsEqualTo(1);
    await Assert.That(again).IsEqualTo(1).Because("the read model's name and its store's are one read model");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {STORE}")).IsEqualTo(0L);
    await Assert.That(write!.MessageText).Contains("read-only").Because("clearing changes nothing about who writes the rows");
  }

  [Test]
  public async Task ClearReadModels_WithNoNames_EmptiesEveryReadModelOfTheSchemaAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    _ = await _followRenamesAsync(conn);
    await _insertAsync(conn, STORE, Guid.CreateVersion7(), null);

    var cleared = await _scalarAsync<int>(conn, "SELECT wh_clear_read_models()");

    await Assert.That(cleared).IsGreaterThanOrEqualTo(1);
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {STORE}")).IsEqualTo(0L);
  }

  [Test]
  public async Task ClearReadModels_RefusesANameThatIsNoReadModel_NamingItAsync() {
    await using var conn = await _openAsync();

    var refused = await Assert.ThrowsAsync<PostgresException>(() =>
      _executeAsync(conn, "SELECT wh_clear_read_models(ARRAY['wh_outbox'])"));

    await Assert.That(refused!.MessageText).Contains("wh_outbox").And.Contains("not a read model");
  }

  // ===== helpers =====

  private static string _payload(string? readAlias) =>
    $$"""[{"ClrTypeName":"{{CLR_TYPE}}","TableName":"{{STORE}}","ContractName":"{{CONTRACT}}","ServiceName":"svc"{{(readAlias is null ? "" : $",\"ReadAlias\":\"{readAlias}\"")}}}]""";

  private static async Task<List<string>> _followRenamesAsync(NpgsqlConnection conn, string? readAlias = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT o_action FROM wh_follow_perspective_table_renames(@p::jsonb, 'svc')";
    cmd.Parameters.AddWithValue("p", _payload(readAlias));
    var actions = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      actions.Add(reader.GetString(0));
    }
    return actions;
  }

  private static Task _defineAsync(NpgsqlConnection conn) =>
    _executeAsync(conn, $"SELECT wh_define_read_contract('{STORE}')");

  private static Task<string> _closeAsync(NpgsqlConnection conn) =>
    _scalarAsync<string>(conn, "SELECT wh_close_read_contract_window()");

  private static Task<string> _kindAsync(NpgsqlConnection conn, string relation) =>
    _scalarAsync<string>(conn, $"SELECT relkind::text FROM pg_class WHERE oid = to_regclass('{relation}')");

  private static async Task<Guid> _registerInstanceAsync(NpgsqlConnection conn, string metadata) {
    var id = Guid.CreateVersion7();
    await _executeAsync(conn, "SELECT record_heartbeat(@i, 'rc-svc', 'host', 1, @m::jsonb)", ("i", id), ("m", metadata));
    return id;
  }

  // Waits for the migrator's statement to be blocked by a lock another session holds: the state itself, read from the
  // database, never a guess at how long it takes.
  // A statement that does not wait (an opening that never touches the table) ends the wait too, and the test's assertions
  // then say what it did instead.
  private static async Task _awaitBlockedAsync(NpgsqlConnection observer, NpgsqlConnection blocked, Task waiting) {
    var pid = blocked.ProcessID;
    while (!waiting.IsCompleted
           && await _scalarAsync<int>(observer, "SELECT cardinality(pg_blocking_pids(@p))", ("p", pid)) == 0) {
      // Each probe is a round trip to the database; the loop ends on the lock wait it observes.
    }
  }

  // A row with a vector names the reference beside it, as every writer of a shared field does; a row without one names
  // neither, so it fits a table that has no shared field.
  private static Task _insertAsync(NpgsqlConnection conn, string relation, Guid id, float[]? vector) =>
    vector is null
      ? _executeAsync(conn, $$"""
          INSERT INTO {{relation}} (id, data, metadata, scope, created_at, updated_at, version)
          VALUES (@id, '{}', '{}', '{}', now(), now(), 1)
          """, ("id", id))
      : _executeAsync(conn, $$"""
          INSERT INTO {{relation}} (id, data, metadata, scope, created_at, updated_at, version, embedding, embedding_hash)
          VALUES (@id, '{}', '{}', '{}', now(), now(), 1, @v::real[]::vector, NULL)
          """, ("id", id), ("v", vector));

  private static Task _upsertAsync(NpgsqlConnection conn, string relation, Guid id, int version) =>
    _executeAsync(conn, $$"""
      INSERT INTO {{relation}} (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, '{}', '{}', '{}', now(), now(), @v)
      ON CONFLICT (id) DO UPDATE SET version = {{relation}}.version + EXCLUDED.version
      """, ("id", id), ("v", version));

  private static Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object? Value)[] parameters) =>
    SharedVectorSqlTests._scalarAsync<T>(conn, sql, parameters);

  private static Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object? Value)[] parameters) =>
    SharedVectorSqlTests._executeAsync(conn, sql, parameters);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }
}
