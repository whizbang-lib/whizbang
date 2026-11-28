// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2629 (V6 of the vector storage plan): a <c>[VectorField(Shared = true)]</c> field stores each exact vector once, in
/// a vector table keyed by the SHA-256 of its binary32 bits. The schema calls <c>wh_share_vector_field</c>, which wires
/// the table: the hash column and its foreign key, a trigger that moves every vector a writer puts in the field's
/// column into the vector table under a key-share lock, and a read view that joins it back. These tests drive the SQL
/// directly, the way every writer of either driver reaches it.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/770_ASharedVectorFieldStoresEachExactVectorOnce.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SharedVectorSqlTests : EFCoreTestBase {
  private const string TABLE = "wh_per_sv_items";
  private const string VECTORS = "wh_per_sv_items__embedding_vectors";
  private const string VIEW = "wh_per_sv_items__read";

  /// <summary>Vectors whose bits a lossy store would lose: negative zero, the smallest subnormal and the extremes.</summary>
  private static readonly float[] _edge = [-0f, float.Epsilon, float.MaxValue];
  private static readonly float[] _oneTwoThree = [1f, 2f, 3f];
  private static readonly float[] _fourFiveSix = [4f, 5f, 6f];
  private static readonly float[] _sevenEightNine = [7f, 8f, 9f];
  private static readonly float[] _zeroOneTwo = [0f, 1f, 2f];
  private static readonly float[] _negativeZeroOneTwo = [-0f, 1f, 2f];

  [Test]
  public async Task TwoRowsWithTheSameVector_StoreOneVectorRow_AndEachReadsItBackBitExactAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _shareAsync(conn);

    var a = Guid.CreateVersion7();
    var b = Guid.CreateVersion7();
    var c = Guid.CreateVersion7();
    await _insertAsync(conn, a, _edge);
    await _insertAsync(conn, b, _edge);
    await _insertAsync(conn, c, _zeroOneTwo);

    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {VECTORS}")).IsEqualTo(2L)
      .Because("two rows with the same bits share one vector row");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE} WHERE embedding IS NOT NULL")).IsEqualTo(0L)
      .Because("the row keeps the reference, never the vector");
    foreach (var (id, expected) in new[] { (a, _edge), (b, _edge), (c, _zeroOneTwo) }) {
      var read = await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id));
      await Assert.That(_bits(read)).IsEquivalentTo(_bits(expected));
    }
  }

  [Test]
  public async Task TheKey_IsTheSha256OfTheBigEndianBinary32Bits_SoNegativeZeroIsNotZeroAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _shareAsync(conn);
    var negative = Guid.CreateVersion7();
    var positive = Guid.CreateVersion7();
    await _insertAsync(conn, negative, _negativeZeroOneTwo);
    await _insertAsync(conn, positive, _zeroOneTwo);

    var stored = await _scalarAsync<byte[]>(conn, $"SELECT embedding_hash FROM {TABLE} WHERE id = @id", ("id", negative));

    await Assert.That(stored).IsEquivalentTo(_sha256(_negativeZeroOneTwo));
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {VECTORS}")).IsEqualTo(2L)
      .Because("the key is the exact bits: -0 and 0 compare equal as numbers but are different vectors");
  }

  [Test]
  public async Task AnUpsertThatReplacesTheVector_ReferencesTheNewOne_AndOneThatClearsIt_ClearsTheReferenceAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _shareAsync(conn);
    var id = Guid.CreateVersion7();
    await _upsertAsync(conn, id, _oneTwoThree);

    await _upsertAsync(conn, id, _fourFiveSix);
    var replaced = await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id));
    await _upsertAsync(conn, id, null);
    var cleared = await _scalarAsync<byte[]?>(conn, $"SELECT embedding_hash FROM {TABLE} WHERE id = @id", ("id", id));

    await Assert.That(replaced).IsEquivalentTo(_fourFiveSix)
      .Because("the conflict path writes the hash the insert computed, as every writer's statement names both columns");
    await Assert.That(cleared).IsNull();
  }

  [Test]
  public async Task AnUpdateThatLeavesTheVectorOut_KeepsTheReference_AndOneThatSetsIt_MovesItAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _shareAsync(conn);
    var id = Guid.CreateVersion7();
    await _insertAsync(conn, id, _oneTwoThree);

    await _executeAsync(conn, $"UPDATE {TABLE} SET version = version + 1 WHERE id = @id", ("id", id));
    var kept = await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id));
    await _executeAsync(conn, $"UPDATE {TABLE} SET embedding = @v::real[]::vector, embedding_hash = NULL WHERE id = @id",
      ("id", id), ("v", _sevenEightNine));
    var moved = await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id));

    await Assert.That(kept).IsEquivalentTo(_oneTwoThree);
    await Assert.That(moved).IsEquivalentTo(_sevenEightNine);
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE} WHERE embedding IS NOT NULL")).IsEqualTo(0L);
  }

  [Test]
  public async Task Wiring_IsIdempotent_AndAColumnAddedLater_IsReadThroughTheViewAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _shareAsync(conn);
    var comment = await _scalarAsync<string>(conn, $"SELECT obj_description('{VIEW}'::regclass, 'pg_class')");
    await _shareAsync(conn);
    var oid = await _scalarAsync<uint>(conn, $"SELECT '{VIEW}'::regclass::oid");
    await _shareAsync(conn);
    var unchangedOid = await _scalarAsync<uint>(conn, $"SELECT '{VIEW}'::regclass::oid");
    await _executeAsync(conn, $"ALTER TABLE {TABLE} ADD COLUMN label text");
    await _shareAsync(conn);
    var id = Guid.CreateVersion7();
    await _executeAsync(conn, $"""
      INSERT INTO {TABLE} (id, data, metadata, scope, created_at, updated_at, version, label)
      VALUES (@id, '{"{}"}', '{"{}"}', '{"{}"}', now(), now(), 1, 'kept')
      """, ("id", id));

    await Assert.That(comment).StartsWith("whizbang:");
    await Assert.That(unchangedOid).IsEqualTo(oid).Because("an unchanged definition is not dropped and recreated");
    await Assert.That(await _scalarAsync<string>(conn, $"SELECT label FROM {VIEW} WHERE id = @id", ("id", id))).IsEqualTo("kept");
    await Assert.That(await _scalarAsync<long>(conn,
      $"SELECT count(*) FROM pg_constraint WHERE conrelid = '{TABLE}'::regclass AND contype = 'f'")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>(conn,
      $"SELECT count(*) FROM pg_trigger WHERE tgrelid = '{TABLE}'::regclass AND NOT tgisinternal")).IsEqualTo(1L);
  }

  [Test]
  public async Task WritesThroughTheView_ReachTheTable_AndShareTheirVectorAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _shareAsync(conn);
    var id = Guid.CreateVersion7();

    await _executeAsync(conn, $"""
      INSERT INTO {VIEW} (id, data, metadata, scope, created_at, updated_at, version, embedding, embedding_hash)
      VALUES (@id, '{"{}"}', '{"{}"}', '{"{}"}', now(), now(), 1, @v::real[]::vector, NULL)
      """, ("id", id), ("v", _oneTwoThree));
    var inserted = await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id));
    await _executeAsync(conn, $"UPDATE {VIEW} SET embedding = @v::real[]::vector WHERE id = @id", ("id", id), ("v", _fourFiveSix));
    var updated = await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id));
    await _executeAsync(conn, $"UPDATE {VIEW} SET version = 2 WHERE id = @id", ("id", id));
    var kept = await _scalarAsync<float[]>(conn, $"SELECT embedding::real[] FROM {VIEW} WHERE id = @id", ("id", id));
    await _executeAsync(conn, $"DELETE FROM {VIEW} WHERE id = @id", ("id", id));

    await Assert.That(inserted).IsEquivalentTo(_oneTwoThree);
    await Assert.That(updated).IsEquivalentTo(_fourFiveSix);
    await Assert.That(kept).IsEquivalentTo(_fourFiveSix).Because("an update that leaves the vector alone writes back the one it read");
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE} WHERE embedding IS NOT NULL")).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<long>(conn, $"SELECT count(*) FROM {TABLE}")).IsEqualTo(0L)
      .Because("a delete through the view deletes the row");
  }

  [Test]
  public async Task AHashColumnOfAnotherType_IsRefused_NamingTheColumnAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _executeAsync(conn, $"ALTER TABLE {TABLE} ADD COLUMN embedding_hash text");

    var refusal = await Assert.ThrowsAsync<PostgresException>(() => _shareAsync(conn));

    await Assert.That(refusal!.MessageText).Contains("embedding_hash");
  }

  [Test]
  public async Task ADeclaredIndex_IsBuiltOnTheVectorTable_NotOnTheRowsAsync() {
    await using var conn = await _openAsync();
    await _createTableAsync(conn);
    await _executeAsync(conn,
      $"SELECT wh_share_vector_field('{TABLE}', 'embedding', '{VECTORS}', 3, '{VIEW}', 'ix_sv_items_embedding_vec', 'USING hnsw (vector vector_l2_ops)')");

    var definition = await _scalarAsync<string>(conn,
      "SELECT pg_get_indexdef(indexrelid) FROM pg_index WHERE indexrelid = 'ix_sv_items_embedding_vec'::regclass");

    await Assert.That(definition).Contains(VECTORS);
    await Assert.That(definition).Contains("hnsw");
    await Assert.That(definition).Contains("vector_l2_ops");
  }

  // ===== helpers =====

  internal static async Task CreateItemsTableAsync(NpgsqlConnection conn, string table) {
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS vector");
    await _executeAsync(conn, $"""
      CREATE TABLE {table} (
        id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL, scope jsonb NOT NULL,
        created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, sys_created_at timestamptz,
        sys_updated_at timestamptz, expires_at timestamptz, version integer NOT NULL, embedding vector(3))
      """);
  }

  private static Task _createTableAsync(NpgsqlConnection conn) => CreateItemsTableAsync(conn, TABLE);

  private static Task _shareAsync(NpgsqlConnection conn) =>
    _executeAsync(conn, $"SELECT wh_share_vector_field('{TABLE}', 'embedding', '{VECTORS}', 3, '{VIEW}', NULL, NULL)");

  private static Task _insertAsync(NpgsqlConnection conn, Guid id, float[] vector) =>
    _executeAsync(conn, $"""
      INSERT INTO {TABLE} (id, data, metadata, scope, created_at, updated_at, version, embedding, embedding_hash)
      VALUES (@id, '{"{}"}', '{"{}"}', '{"{}"}', now(), now(), 1, @v::real[]::vector, NULL)
      """, ("id", id), ("v", vector));

  // The upsert shape every writer uses: both columns named, the conflict path copying both from EXCLUDED.
  private static Task _upsertAsync(NpgsqlConnection conn, Guid id, float[]? vector) =>
    _executeAsync(conn, $"""
      INSERT INTO {TABLE} (id, data, metadata, scope, created_at, updated_at, version, embedding, embedding_hash)
      VALUES (@id, '{"{}"}', '{"{}"}', '{"{}"}', now(), now(), 1, @v::real[]::vector, NULL)
      ON CONFLICT (id) DO UPDATE SET embedding = EXCLUDED.embedding, embedding_hash = EXCLUDED.embedding_hash,
        version = {TABLE}.version + 1
      """, ("id", id), ("v", (object?)vector ?? DBNull.Value));

  internal static byte[] _sha256(float[] vector) {
    var bits = new byte[vector.Length * 4];
    for (var i = 0; i < vector.Length; i++) {
      BinaryPrimitives.WriteSingleBigEndian(bits.AsSpan(i * 4), vector[i]);
    }
    return SHA256.HashData(bits);
  }

  private static int[] _bits(float[] vector) => [.. vector.Select(BitConverter.SingleToInt32Bits)];

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  internal static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object? Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
    var result = await cmd.ExecuteScalarAsync();
    return result is DBNull or null ? default! : (T)result;
  }

  internal static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object? Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
