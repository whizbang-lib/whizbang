// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3063: a read model's contract (<c>wh_per_&lt;model&gt;</c>) is what consumers read, and it shows the live record of
/// each stream only, whatever deleted records the store keeps beside it. <c>&lt;contract&gt;__lives</c> reads every
/// record, live and deleted, and refuses writes. An earlier release that writes through the contract or through its
/// write-through read view, while the window is open, writes the live record and never a deleted one.
/// </summary>
/// <docs>fundamentals/perspectives/read-contract#deleted-records</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1350_APerspectiveRecordHasLives.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ReadContractLivesSqlTests : EFCoreTestBase {
  private const string CONTRACT = "wh_per_rcl_items";
  private const string STORE = "wh_per_rcl_items__store";
  private const string LIVES = "wh_per_rcl_items__lives";
  private const string VECTORS = "wh_per_rcl_items__embedding_vectors";
  private const string READ_ALIAS = "wh_per_rcl_items__read";
  private const string CLR_TYPE = "Rcl.Items";
  private const string LIVE = "00000000-0000-0000-0000-000000000000";

  /// <summary>Every test starts with the window open, as a database an earlier release is still writing has it.</summary>
  [Before(Test)]
  public async Task OpenTheWindowAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, "DELETE FROM wh_read_contract_window");
  }

  [Test]
  public async Task TheContract_ReadsTheLiveRecordOnly_AndTheLivesView_ReadsEveryRecordAsync() {
    await using var conn = await _openAsync();
    var (live, deleted) = await _storeWithLivesAsync(conn, readAlias: null);

    foreach (var closed in new[] { false, true }) {
      if (closed) {
        await Assert.That(await _scalarAsync<string>(conn, "SELECT wh_close_read_contract_window()")).IsEqualTo("closed now");
      }
      await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT} WHERE id = @id", ("id", deleted)))
        .IsEqualTo(1L).Because("a stream deleted and then given a new life shows its live record only");
      await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT}")).IsEqualTo(2L)
        .Because("the contract reads one record per stream: the two live ones");
      await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT} WHERE deleted_id <> '{LIVE}'"))
        .IsEqualTo(0L);
      await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {LIVES}")).IsEqualTo(3L)
        .Because("the lives view reads every record: both live ones and the deleted one");
      await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {LIVES} WHERE id = @id AND deleted_at IS NOT NULL", ("id", deleted)))
        .IsEqualTo(1L);
    }
    await Assert.That(live).IsNotEqualTo(deleted);
  }

  [Test]
  public async Task TheLivesView_RefusesWrites_NamingItself_InEitherWindowAsync() {
    await using var conn = await _openAsync();
    _ = await _storeWithLivesAsync(conn, readAlias: null);

    foreach (var closed in new[] { false, true }) {
      if (closed) {
        await _scalarAsync<string>(conn, "SELECT wh_close_read_contract_window()");
      }
      await Assert.That(await _scalarAsync<bool>(conn, $"SELECT to_regclass('{LIVES}') IS NOT NULL")).IsTrue()
        .Because("the refusal is the view's own, not a missing relation's");
      var refused = await Assert.ThrowsAsync<PostgresException>(() => _executeAsync(conn,
        $"INSERT INTO {LIVES} (id, data, metadata, scope, created_at, updated_at, version) VALUES (@id, '{{}}', '{{}}', '{{}}', now(), now(), 1)",
        ("id", Guid.CreateVersion7())));
      await Assert.That(refused!.MessageText).Contains(LIVES);
    }
  }

  [Test]
  public async Task AnEarlierReleaseWritingThroughTheOpenContract_WritesTheLiveRecord_AndNeverADeletedOneAsync() {
    await using var conn = await _openAsync();
    var (_, deleted) = await _storeWithLivesAsync(conn, readAlias: null);
    var added = Guid.CreateVersion7();

    // An earlier release names neither life column: its insert takes the live record's key.
    await _executeAsync(conn, $"INSERT INTO {CONTRACT} (id, data, metadata, scope, created_at, updated_at, version) VALUES (@id, '{{}}', '{{}}', '{{}}', now(), now(), 1)",
      ("id", added));
    await _executeAsync(conn, $"UPDATE {CONTRACT} SET version = 40 WHERE id = @id", ("id", deleted));

    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {STORE} WHERE id = @id AND deleted_id = '{LIVE}'", ("id", added)))
      .IsEqualTo(1L);
    await Assert.That(await _scalarAsync<int>(conn, $"SELECT version FROM {STORE} WHERE id = @id AND deleted_id = '{LIVE}'", ("id", deleted)))
      .IsEqualTo(40);
    await Assert.That(await _scalarAsync<int>(conn, $"SELECT version FROM {STORE} WHERE id = @id AND deleted_id <> '{LIVE}'", ("id", deleted)))
      .IsEqualTo(7).Because("an update through the contract reaches the live record only");
  }

  [Test]
  public async Task AnEarlierReleaseWritingThroughItsReadView_WritesTheLiveRecord_AndNeverADeletedOneAsync() {
    await using var conn = await _openAsync();
    var (_, deleted) = await _storeWithLivesAsync(conn, readAlias: READ_ALIAS);
    var added = Guid.CreateVersion7();

    // The write-through read view of a shared vector model, as an earlier release writes it: no life columns named.
    await _executeAsync(conn, $"INSERT INTO {READ_ALIAS} (id, data, metadata, scope, created_at, updated_at, version) VALUES (@id, '{{}}', '{{}}', '{{}}', now(), now(), 1)",
      ("id", added));
    await _executeAsync(conn, $"UPDATE {READ_ALIAS} SET version = 40 WHERE id = @id", ("id", deleted));

    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {STORE} WHERE id = @id AND deleted_id = '{LIVE}'", ("id", added)))
      .IsEqualTo(1L).Because("an insert that names no life column is the live record");
    await Assert.That(await _scalarAsync<int>(conn, $"SELECT version FROM {STORE} WHERE id = @id AND deleted_id = '{LIVE}'", ("id", deleted)))
      .IsEqualTo(40);
    await Assert.That(await _scalarAsync<int>(conn, $"SELECT version FROM {STORE} WHERE id = @id AND deleted_id <> '{LIVE}'", ("id", deleted)))
      .IsEqualTo(7).Because("the write-through view updates the live record by its key, never a deleted record of the stream");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {READ_ALIAS} WHERE id = @id", ("id", deleted)))
      .IsEqualTo(1L).Because("the read view reads the live record only");
  }

  [Test]
  public async Task DroppingTheContract_DropsTheLivesView_AndDefiningItAgain_RestoresItAsync() {
    await using var conn = await _openAsync();
    _ = await _storeWithLivesAsync(conn, readAlias: null);

    await _executeAsync(conn, $"SELECT wh_drop_read_contract('{STORE}')");
    var afterDrop = await _scalarAsync<bool>(conn, $"SELECT to_regclass('{LIVES}') IS NULL");
    await _executeAsync(conn, $"SELECT wh_define_read_contract('{STORE}')");

    await Assert.That(afterDrop).IsTrue().Because("a rebuild's swap drops every view over the store before it replaces it");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {LIVES}")).IsEqualTo(3L);
  }

  [Test]
  public async Task AStoreWithoutLifeColumns_HasNoLivesView_AndItsContractReadsEveryRowAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    _ = await _followRenamesAsync(conn, readAlias: null);
    await _insertAsync(conn, STORE, Guid.CreateVersion7());

    await Assert.That(await _scalarAsync<bool>(conn, $"SELECT to_regclass('{LIVES}') IS NULL")).IsTrue();
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {CONTRACT}")).IsEqualTo(1L);
  }

  /// <summary>
  /// A store with the life columns, as the schema pass leaves it, keyed by (id, deleted_id): one stream live, and one
  /// deleted (version 7) and live again (version 1). Returns the two streams.
  /// </summary>
  private static async Task<(Guid Live, Guid Deleted)> _storeWithLivesAsync(NpgsqlConnection conn, string? readAlias) {
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, CONTRACT);
    if (readAlias is not null) {
      await _executeAsync(conn, $"SELECT wh_share_vector_field('{CONTRACT}', 'embedding', '{VECTORS}', 3, '{readAlias}', NULL, NULL)");
    }
    _ = await _followRenamesAsync(conn, readAlias);
    await _executeAsync(conn, $"""
      ALTER TABLE {STORE} ADD COLUMN IF NOT EXISTS deleted_id UUID NOT NULL DEFAULT '{LIVE}';
      ALTER TABLE {STORE} ADD COLUMN IF NOT EXISTS deleted_at TIMESTAMPTZ;
      ALTER TABLE {STORE} DROP CONSTRAINT {CONTRACT}_pkey, ADD PRIMARY KEY (id, deleted_id);
      """);
    await _executeAsync(conn, $"SELECT wh_define_read_contract('{STORE}')");
    var live = Guid.CreateVersion7();
    var deleted = Guid.CreateVersion7();
    await _insertAsync(conn, STORE, live);
    await _executeAsync(conn, $"""
      INSERT INTO {STORE} (id, deleted_id, deleted_at, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, @d, now(), jsonb_build_object(), jsonb_build_object(), jsonb_build_object(), now(), now(), 7)
      """, ("id", deleted), ("d", Guid.CreateVersion7()));
    await _insertAsync(conn, STORE, deleted);
    return (live, deleted);
  }

  private static string _payload(string? readAlias) =>
    $$"""[{"ClrTypeName":"{{CLR_TYPE}}","TableName":"{{STORE}}","ContractName":"{{CONTRACT}}","ServiceName":"svc"{{(readAlias is null ? "" : $",\"ReadAlias\":\"{readAlias}\"")}}}]""";

  private static async Task<List<string>> _followRenamesAsync(NpgsqlConnection conn, string? readAlias) {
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

  private static Task _insertAsync(NpgsqlConnection conn, string relation, Guid id) =>
    _executeAsync(conn, $$"""
      INSERT INTO {{relation}} (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, '{}', '{}', '{}', now(), now(), 1)
      """, ("id", id));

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
