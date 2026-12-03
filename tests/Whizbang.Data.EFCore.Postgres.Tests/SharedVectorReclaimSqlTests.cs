// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2630 (V7 of the vector storage plan): the maintenance sweep deletes the shared vectors no row references, in
/// batches that resume, and keeps a vector a writer holds under the sharing trigger's key-share lock, so a row being
/// written never loses the vector it references.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#reclaiming-shared-vectors</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/771_UnreferencedSharedVectorsAreReclaimed.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/SharedVectorMaintenanceStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SharedVectorReclaimSqlTests : EFCoreTestBase {
  private const string TABLE = "wh_per_sv_reclaim";
  private const string VECTORS = "wh_per_sv_reclaim__embedding_vectors";

  [Test]
  public async Task AVectorNoRowReferences_IsDeleted_AndOneARowReferences_IsKeptAsync() {
    await using var conn = await _openAsync();
    await _wireAsync(conn);
    var kept = Guid.CreateVersion7();
    var gone = Guid.CreateVersion7();
    await _insertAsync(conn, kept, "[1,2,3]");
    await _insertAsync(conn, gone, "[4,5,6]");
    await SharedVectorSqlTests._executeAsync(conn, $"DELETE FROM {TABLE} WHERE id = @id", ("id", gone));

    var (scanned, deleted, finished) = await _reclaimAsync(conn, 100);

    await Assert.That(scanned).IsEqualTo(2L);
    await Assert.That(deleted).IsEqualTo(1L);
    await Assert.That(finished).IsTrue();
    await Assert.That(await _vectorsAsync(conn)).IsEqualTo(1L);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<float[]>(conn,
      $"SELECT embedding::real[] FROM {TABLE}__read WHERE id = @id", ("id", kept))).IsEquivalentTo(_oneTwoThree);
  }

  [Test]
  public async Task AVectorAWriterHoldsUnderItsKeyShareLock_IsKept_AndItsRowCommitsAsync() {
    await using var conn = await _openAsync();
    await _wireAsync(conn);
    var first = Guid.CreateVersion7();
    await _insertAsync(conn, first, "[1,2,3]");
    await SharedVectorSqlTests._executeAsync(conn, $"DELETE FROM {TABLE} WHERE id = @id", ("id", first));
    await using var writer = await _openAsync();
    await using var transaction = await writer.BeginTransactionAsync();
    var held = Guid.CreateVersion7();
    // The writer finds the vector already there, so the trigger takes FOR KEY SHARE on it; the row is not committed.
    await _insertAsync(writer, held, "[1,2,3]", transaction);

    var (_, deleted, _) = await _reclaimAsync(conn, 100);
    await transaction.CommitAsync();

    await Assert.That(deleted).IsEqualTo(0L).Because("the vector is locked by a writer whose row is not yet visible, so it is skipped");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<float[]>(conn,
      $"SELECT embedding::real[] FROM {TABLE}__read WHERE id = @id", ("id", held))).IsEquivalentTo(_oneTwoThree);
    await Assert.That((await _reclaimAsync(conn, 100)).Deleted).IsEqualTo(0L).Because("the committed row references it");
  }

  [Test]
  public async Task AWalkInterruptedAfterOneBatch_ResumesAfterIt_AndStartsAgainOnceFinishedAsync() {
    await using var conn = await _openAsync();
    await _wireAsync(conn);
    for (var i = 0; i < 3; i++) {
      var id = Guid.CreateVersion7();
      await _insertAsync(conn, id, $"[{i},1,1]");
      await SharedVectorSqlTests._executeAsync(conn, $"DELETE FROM {TABLE} WHERE id = @id", ("id", id));
    }

    var one = await _reclaimAsync(conn, 1);
    var cursor = await SharedVectorSqlTests._scalarAsync<byte[]?>(conn,
      $"SELECT reclaim_after FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'");
    var two = await _reclaimAsync(conn, 2);
    var cleared = await SharedVectorSqlTests._scalarAsync<byte[]?>(conn,
      $"SELECT reclaim_after FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'");

    await Assert.That(one).IsEqualTo((1L, 1L, false));
    await Assert.That(cursor).IsNotNull().Because("the walk records where it stopped");
    await Assert.That(two).IsEqualTo((2L, 2L, false)).Because("the next batch resumes after the first, and a full window is not the end");
    var three = await _reclaimAsync(conn, 2);
    await Assert.That(three).IsEqualTo((0L, 0L, true));
    await Assert.That(await SharedVectorSqlTests._scalarAsync<byte[]?>(conn,
      $"SELECT reclaim_after FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'")).IsNull()
      .Because("a finished walk starts again from the beginning");
    await Assert.That(cleared).IsNotNull();
    await Assert.That(await _vectorsAsync(conn)).IsEqualTo(0L);
  }

  [Test]
  public async Task AVectorAKeptPreviousTableReferences_IsKeptAsync() {
    await using var conn = await _openAsync();
    await _wireAsync(conn);
    var previous = TABLE + "_bg_old";
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, previous);
    await SharedVectorSqlTests._executeAsync(conn, $"ALTER TABLE {previous} ADD COLUMN embedding_hash bytea");
    await SharedVectorSqlTests._executeAsync(conn, $"SELECT wh_attach_shared_vectors('{TABLE}', '{previous}')");
    var id = Guid.CreateVersion7();
    await _insertAsync(conn, id, "[1,2,3]", table: previous);

    var (_, deleted, _) = await _reclaimAsync(conn, 100);

    await Assert.That(deleted).IsEqualTo(0L).Because("every foreign key on the vector table is a reference, a kept previous table's too");
    await Assert.That(await _vectorsAsync(conn)).IsEqualTo(1L);
  }

  [Test]
  public async Task AFieldThatIsNotShared_ReclaimsNothing_AndIsFinishedAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await _reclaimAsync(conn, 10, table: "wh_per_not_shared")).IsEqualTo((0L, 0L, true));
  }

  [Test]
  public async Task TheMaintenanceStep_SweepsEverySharedField_UntilEachWalkFinishesAsync() {
    await using var conn = await _openAsync();
    await _wireAsync(conn);
    for (var i = 0; i < 5; i++) {
      var id = Guid.CreateVersion7();
      await _insertAsync(conn, id, $"[{i},2,2]");
      await SharedVectorSqlTests._executeAsync(conn, $"DELETE FROM {TABLE} WHERE id = @id", ("id", id));
    }
    var services = _services();

    var limited = await new SharedVectorMaintenanceStep(NullLogger.Instance, batchSize: 2, maxBatches: 1).RunOnceAsync(services, CancellationToken.None);
    var rest = await new SharedVectorMaintenanceStep(NullLogger.Instance, batchSize: 2, maxBatches: 10).RunOnceAsync(services, CancellationToken.None);

    var unqualified = await new SharedVectorMaintenanceStep(NullLogger.Instance, batchSize: 2, maxBatches: 10).RunOnceAsync(_services(schema: null), CancellationToken.None);

    await Assert.That(limited.VectorsReclaimed).IsEqualTo(2L).Because("a cycle stops at its batch limit");
    await Assert.That(limited.Batches).IsEqualTo(1);
    await Assert.That(rest.VectorsReclaimed).IsEqualTo(3L).Because("the next cycle resumes where the last stopped");
    await Assert.That(rest.Fields).IsEqualTo(1);
    await Assert.That(unqualified.VectorsReclaimed).IsEqualTo(0L).Because("nothing is left, and a connection's own schema is used without one named");
    await Assert.That(unqualified.Fields).IsEqualTo(1);
    await Assert.That(await _vectorsAsync(conn)).IsEqualTo(0L);
  }

  [Test]
  public async Task TheMaintenanceStep_ConvertsAFieldTurnedSharedOverInlineRows_InBatchesThatResumeAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    for (var i = 0; i < 5; i++) {
      await _insertAsync(conn, Guid.CreateVersion7(), $"[{i},3,3]", withReference: false);
    }
    await SharedVectorSqlTests._executeAsync(conn,
      $"SELECT wh_share_vector_field('{TABLE}', 'embedding', '{VECTORS}', 3, '{TABLE}__read', NULL, NULL)");

    var limited = await new SharedVectorMaintenanceStep(NullLogger.Instance, batchSize: 2, maxBatches: 1).RunOnceAsync(_services(), CancellationToken.None);
    var inlineAfterOne = await SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE} WHERE embedding IS NOT NULL");
    var rest = await new SharedVectorMaintenanceStep(NullLogger.Instance, batchSize: 2, maxBatches: 10).RunOnceAsync(_services(), CancellationToken.None);

    await Assert.That(limited.RowsConverted).IsEqualTo(2L).Because("a cycle stops at its batch limit");
    await Assert.That(inlineAfterOne).IsEqualTo(3L);
    await Assert.That(rest.RowsConverted).IsEqualTo(3L).Because("the next cycle resumes after the rows already moved");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string>(conn,
      $"SELECT state FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'")).IsEqualTo("shared");
  }

  [Test]
  public async Task TheMaintenanceStep_IsTheSameFromServices_WithOrWithoutALogger_AndRunsAsAStepAsync() {
    await using var conn = await _openAsync();
    await _wireAsync(conn);
    var withLogger = new ServiceCollection().AddLogging().BuildServiceProvider();

    var fromLogged = SharedVectorMaintenanceStep.FromServices(withLogger);
    var fromBare = SharedVectorMaintenanceStep.FromServices(new ServiceCollection().BuildServiceProvider());
    await fromBare.RunAsync(_services(), CancellationToken.None);

    await Assert.That(fromLogged.Name).IsEqualTo("shared-vectors");
    await Assert.That(fromBare.Name).IsEqualTo("shared-vectors");
    await Assert.That(() => SharedVectorMaintenanceStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => fromBare.RunOnceAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => new SharedVectorMaintenanceStep(null!)).Throws<ArgumentNullException>();
  }

  // ===== helpers =====

  private static readonly float[] _oneTwoThree = [1f, 2f, 3f];

  private static async Task _wireAsync(NpgsqlConnection conn) {
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await SharedVectorSqlTests._executeAsync(conn,
      $"SELECT wh_share_vector_field('{TABLE}', 'embedding', '{VECTORS}', 3, '{TABLE}__read', NULL, NULL)");
  }

  private static async Task _insertAsync(
      NpgsqlConnection conn, Guid id, string vector, NpgsqlTransaction? transaction = null, string table = TABLE, bool withReference = true) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = transaction;
    cmd.CommandText = $$"""
      INSERT INTO {{table}} (id, data, metadata, scope, created_at, updated_at, version, embedding{{(withReference ? ", embedding_hash" : "")}})
      VALUES (@id, '{}', '{}', '{}', now(), now(), 1, '{{vector}}'::vector{{(withReference ? ", NULL" : "")}})
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<(long Scanned, long Deleted, bool Finished)> _reclaimAsync(NpgsqlConnection conn, int batch, string table = TABLE) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT vectors_scanned, vectors_deleted, finished FROM wh_reclaim_shared_vectors(@t, 'embedding', @b)";
    cmd.Parameters.AddWithValue("t", table);
    cmd.Parameters.AddWithValue("b", batch);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetBoolean(2));
  }

  private static Task<long> _vectorsAsync(NpgsqlConnection conn) =>
    SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT count(*) FROM {VECTORS}");

  private ServiceProvider _services(string? schema = "public") =>
    new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, schema))
      .BuildServiceProvider();

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }
}
