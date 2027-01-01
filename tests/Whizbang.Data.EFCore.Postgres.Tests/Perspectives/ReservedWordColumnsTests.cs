// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Issue #2670: promoted fields whose column names are PostgreSQL reserved words (<c>only</c>, <c>order</c>,
/// <c>default</c>, <c>check</c>, <c>group</c>, <c>limit</c>, <c>select</c>) produce a schema the
/// database accepts, on a new table and on one an earlier release created without them, and the columns are
/// read and filtered through the model.
/// </summary>
/// <docs>fundamentals/perspectives/physical-fields#column-names</docs>
[Category("Integration")]
[Category("Shard1")]
public class ReservedWordColumnsTests {
  private const string TABLE = "wh_per_keyword_columns__store";

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("reserved_cols");
    _databaseName = database.Name;
    _connectionString = database.ConnectionString;
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private ReservedWordColumnsDbContext _context() => new(
    new DbContextOptionsBuilder<ReservedWordColumnsDbContext>()
      .UseNpgsql(_connectionString)
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private async Task _initializeAsync() {
    await using var context = _context();
    await context.EnsureWhizbangDatabaseInitializedAsync();
  }

  private async Task _executeAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<Dictionary<string, string>> _rowsAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    var rows = new Dictionary<string, string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows[reader.GetString(0)] = reader.GetString(1);
    }
    return rows;
  }

  private Task<Dictionary<string, string>> _columnsAsync() => _rowsAsync(
    $"SELECT column_name, data_type FROM information_schema.columns WHERE table_name = '{TABLE}'");

  private Task<Dictionary<string, string>> _indexesAsync() => _rowsAsync(
    $"SELECT indexname, indexdef FROM pg_indexes WHERE tablename = '{TABLE}'");

  private Task<Dictionary<string, string>> _constraintsAsync() => _rowsAsync(
    $"SELECT conname, pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = '{TABLE}'::regclass AND contype = 'c'");

  private static readonly string[] _promoted = ["only", "order", "default", "check", "group", "limit", "select"];

  /// <summary>The column definitions of a new table: every reserved-word column is created.</summary>
  [Test]
  public async Task ANewTable_HasEveryReservedWordColumnAsync() {
    await _initializeAsync();

    var columns = await _columnsAsync();
    foreach (var column in _promoted) {
      await Assert.That(columns.ContainsKey(column)).IsTrue().Because($"the column {column} is created");
    }
  }

  /// <summary>The plain, composite, trigram, search and containment indexes over reserved-word columns.</summary>
  [Test]
  public async Task ANewTable_HasEveryIndexOverAReservedWordColumnAsync() {
    await _initializeAsync();

    var indexes = await _indexesAsync();
    await Assert.That(indexes["idx_keyword_columns_order"]).Contains("btree (\"order\")");
    await Assert.That(indexes["idx_keyword_columns_group_trgm"]).Contains("gin (\"group\" gin_trgm_ops)");
    await Assert.That(indexes["idx_keyword_columns_limit_fold_trgm"]).Contains("wh_fold(\"limit\")");
    await Assert.That(indexes["idx_keyword_columns_select_gin"]).Contains("gin (\"select\" jsonb_path_ops)");
    await Assert.That(indexes.Values.Any(d => d.Contains("btree (\"order\", \"only\")", StringComparison.Ordinal))).IsTrue()
      .Because("the composite index covers both columns");
  }

  /// <summary>The length check and the size budget over reserved-word columns, and the declared storage.</summary>
  [Test]
  public async Task ANewTable_HasTheChecksAndStorageOfReservedWordColumnsAsync() {
    await _initializeAsync();

    var constraints = await _constraintsAsync();
    await Assert.That(constraints.Values.Any(d => d.Contains("length(\"default\") <= 20", StringComparison.Ordinal))).IsTrue();
    await Assert.That(constraints.Values.Any(d => d.Contains("pg_column_size(\"check\") <= 4096", StringComparison.Ordinal))).IsTrue();
    var storage = await _rowsAsync(
      $"SELECT attname, attstorage::text FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attname = 'check'");
    await Assert.That(storage["check"]).IsEqualTo("e");
  }

  /// <summary>
  /// A table an earlier release created without the promoted columns gains them on the next start, through
  /// <c>ADD COLUMN</c>, filled from the document.
  /// </summary>
  [Test]
  public async Task AnExistingTable_GainsTheReservedWordColumnsAsync() {
    await _initializeAsync();
    await _executeAsync($$"""
      SELECT wh_drop_read_contract('{{TABLE}}');
      ALTER TABLE {{TABLE}} DROP COLUMN "only", DROP COLUMN "order";
      INSERT INTO {{TABLE}} (id, data, metadata, scope, created_at, updated_at, sys_created_at, sys_updated_at, version)
      VALUES (gen_random_uuid(), '{"Only":"o","Order":7}', '{}', '{}', now(), now(), now(), now(), 1);
      DELETE FROM wh_schema_migrations WHERE file_name = 'perspective:{{Whizbang.Core.Perspectives.PerspectiveStoreNames.ContractOf(TABLE)}}';
      """);

    await _initializeAsync();

    var rows = await _rowsAsync($"SELECT \"only\", \"order\"::text FROM {TABLE}");
    await Assert.That(rows["o"]).IsEqualTo("7").Because("both columns were added and filled from the document");
  }

  /// <summary>The model reads and filters its reserved-word columns through the lens.</summary>
  [Test]
  public async Task TheModel_ReadsAndFiltersReservedWordColumnsAsync() {
    await _initializeAsync();
    var id = Guid.CreateVersion7();
    await _executeAsync($$"""
      INSERT INTO {{TABLE}} (id, data, metadata, scope, created_at, updated_at, sys_created_at, sys_updated_at, version, "only", "order")
      VALUES ('{{id}}', '{"Only":"o","Order":7}', '{}', '{}', now(), now(), now(), now(), 1, 'o', 7);
      """);

    await using var context = _context();
    var row = await context.Set<PerspectiveRow<KeywordColumnsModel>>().AsNoTracking()
      .Where(r => r.Data.Order == 7 && r.Data.Only == "o")
      .SingleAsync();

    await Assert.That(row.Id).IsEqualTo(id);
    await Assert.That(row.Data.Order).IsEqualTo(7);
  }

  /// <summary>
  /// A Split model's columns are read by the store's own statement while a blue-green rebuild redirects the table,
  /// so that statement quotes them too.
  /// </summary>
  [Test]
  public async Task ARedirectedRead_ReadsReservedWordColumnsAsync() {
    await _initializeAsync();
    var id = Guid.CreateVersion7();
    await _executeAsync($$"""
      CREATE TABLE wh_per_keyword_split_bg (LIKE wh_per_keyword_split INCLUDING ALL);
      INSERT INTO wh_per_keyword_split_bg (id, deleted_id, data, metadata, scope, created_at, updated_at, version, "only", "order")
      VALUES ('{{id}}', '00000000-0000-0000-0000-000000000000', '{}', '{}', '{}', now(), now(), 1, 'o', 7);
      """);

    using (PerspectiveTableRedirect.Begin("wh_per_keyword_split__store", "wh_per_keyword_split_bg")) {
      await using var context = _context();
      var store = new EFCorePostgresPerspectiveStore<KeywordSplitModel>(context, "wh_per_keyword_split__store");

      var model = await store.GetByStreamIdAsync(id);

      await Assert.That(model!.Only).IsEqualTo("o");
      await Assert.That(model.Order).IsEqualTo(7);
    }
  }
}
