// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2631: turning <c>Shared</c> off is finished during start, once the perspective registry describes this build, before
/// the build reads the field's column directly; the conversion records who started it; one that fails stops the start.
/// The registry convergence both drivers run is where it happens.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/SharedVectorConversion.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PerspectiveRegistryCurrency.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SharedVectorConversionPhaseTests : EFCoreTestBase {
  private const string TABLE = "wh_per_sv_phase";
  private static readonly float[] _vector = [1f, 2f, 3f];

  [Test]
  public async Task TheRegistryConvergence_ConvertsAFieldNoLongerDeclaredShared_ToTheEnd_AndRecordsWhoDidAsync() {
    await using var conn = await _openAsync();
    await _sharedTableWithRowsAsync(conn, rows: 3);
    await _registerWithoutReferenceAsync(conn);

    PerspectiveRegistryConvergence outcome;
    using (StoredFormApplier.ScopeTo(new StoredFormApplier("9.0.0", "2.0.0"))) {
      outcome = await PerspectiveRegistryCurrency.ConvergeAsync(conn, "public", [], 30, null, NullLogger.Instance, CancellationToken.None);
    }

    await Assert.That(outcome).IsEqualTo(PerspectiveRegistryConvergence.Current);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE} WHERE embedding IS NOT NULL")).IsEqualTo(3L)
      .Because("every row holds its vector inline again before the start goes on");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<long>(conn,
      $"SELECT count(*) FROM wh_shared_vector_fields WHERE table_name = '{TABLE}'")).IsEqualTo(0L);
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string>(conn,
      $"SELECT applied_library_version FROM wh_stored_form_migrations WHERE name = '{TABLE}.embedding:inline-vectors'")).IsEqualTo("9.0.0");
  }

  [Test]
  public async Task ConvertOut_InBatches_ReturnsTheRowsItConverted_AndWithoutAnApplier_RecordsNobodyAsync() {
    await using var conn = await _openAsync();
    await _sharedTableWithRowsAsync(conn, rows: 3);
    await _registerWithoutReferenceAsync(conn);

    var converted = await SharedVectorConversion.ConvertOutAsync(conn, "public", 30, NullLogger.Instance, CancellationToken.None, batchSize: 2);
    var again = await SharedVectorConversion.ConvertOutAsync(conn, "public", 30, NullLogger.Instance, CancellationToken.None);

    await Assert.That(converted).IsEqualTo(3L).Because("two batches of two and one");
    await Assert.That(again).IsEqualTo(0L).Because("nothing is left to convert");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<string?>(conn,
      $"SELECT applied_library_version FROM wh_stored_form_migrations WHERE name = '{TABLE}.embedding:inline-vectors'")).IsNull();
  }

  [Test]
  public async Task AConversionThatFails_StopsTheStart_NamingTheFieldsSchemaAsync() {
    await using var conn = await _openAsync();
    await SharedVectorSqlTests._executeAsync(conn, """
      INSERT INTO wh_shared_vector_fields (table_name, column_name, vector_table, view_name, dimensions, state)
      VALUES ('wh_per_sv_gone', 'embedding', 'wh_per_sv_gone__embedding_vectors', 'wh_per_sv_gone__read', 3, 'converting_out')
      """);

    var refusal = await Assert.ThrowsAsync<StoredFormConversionBlockedException>(() =>
      PerspectiveRegistryCurrency.ConvergeAsync(conn, "public", [], 30, null, NullLogger.Instance, CancellationToken.None));

    await Assert.That(refusal!.Message).Contains("could not be converted back to its inline form in public");
    await Assert.That(() => PerspectiveRegistryCurrency.ConvergeAsync(
        () => new NpgsqlConnection(ConnectionString), "public", [], 30, null, NullLogger.Instance, CancellationToken.None))
      .Throws<StoredFormConversionBlockedException>().Because("the convergence that opens its own connection stops the start too");
  }

  [Test]
  public async Task ConvertOut_InASchemaTheMigrationsHaveNotReached_ConvertsNothingAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await SharedVectorConversion.ConvertOutAsync(conn, "no_such_schema", 30, NullLogger.Instance, CancellationToken.None))
      .IsEqualTo(0L);
  }

  [Test]
  public async Task ConvertOut_RefusesNoConnection_AndNoLoggerAsync() {
    await using var conn = await _openAsync();

    await Assert.That(() => SharedVectorConversion.ConvertOutAsync(null!, "public", 30, NullLogger.Instance, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(() => SharedVectorConversion.ConvertOutAsync(conn, "public", 30, null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  // ===== helpers =====

  private static async Task _sharedTableWithRowsAsync(NpgsqlConnection conn, int rows) {
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, TABLE);
    await SharedVectorSqlTests._executeAsync(conn,
      $"SELECT wh_share_vector_field('{TABLE}', 'embedding', '{TABLE}__embedding_vectors', 3, '{TABLE}__read', NULL, NULL)");
    for (var i = 0; i < rows; i++) {
      await SharedVectorSqlTests._executeAsync(conn, $"""
        INSERT INTO {TABLE} (id, data, metadata, scope, created_at, updated_at, version, embedding)
        VALUES (@id, '{"{}"}', '{"{}"}', '{"{}"}', now(), now(), 1, @v::real[]::vector)
        """, ("id", Guid.CreateVersion7()), ("v", _vector));
    }
  }

  // The build that wrote this registry declares the field without Shared: no reference column.
  private static Task _registerWithoutReferenceAsync(NpgsqlConnection conn) =>
    SharedVectorSqlTests._executeAsync(conn, """
      INSERT INTO wh_perspective_registry (clr_type_name, table_name, schema_json, schema_hash, service_name, created_at, updated_at)
      VALUES (@t, @t, '{"columns": [{"name": "embedding"}]}'::jsonb, 'h', 'svc', now(), now())
      """, ("t", TABLE));

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }
}
