// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>
/// #2629 (V6 of the vector storage plan): what a shared vector field stores and how its reads and searches are planned,
/// measured beside an inline copy of the same rows. A measurement, never part of the gate.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ROWS"/> rows of <see cref="DIMENSIONS"/>-dimension vectors drawn from <see cref="DISTINCT"/> distinct
/// vectors (90% of rows repeat a vector, the duplication the plan measured on a read model), written into an inline
/// table with an HNSW index on its column and a shared table whose HNSW index is on its vector table. Reported: each
/// form's total size, and EXPLAIN (ANALYZE, BUFFERS) of a by-id read of the vector (what hydration runs), an exact top-10
/// cosine search, and a top-10 search that requires the vector (which lets the planner use the index on the vector table).
/// </para>
/// </remarks>
/// <docs>fundamentals/lenses/vector-search#shared-vector-fields</docs>
[Category("Benchmark")]
[NotInParallel]   // times loads and plans, which other tests' load would skew
[Category("Performance")]
public class SharedVectorPlanScenarioTests : EFCoreTestBase {
  private const int ROWS = 20_000;
  private const int DISTINCT = 2_000;
  private const int DIMENSIONS = 768;
  private const string INLINE = "wh_per_plan_inline";
  private const string SHARED = "wh_per_plan_shared";

  [Test]
  [Timeout(1_800_000)]
  public async Task SharedAndInline_SizesAndPlans_ReportAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, INLINE);
    await _executeAsync(conn, $"ALTER TABLE {INLINE} ALTER COLUMN embedding TYPE vector({DIMENSIONS})");
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, SHARED);
    await _executeAsync(conn, $"ALTER TABLE {SHARED} ALTER COLUMN embedding TYPE vector({DIMENSIONS})");
    await _executeAsync(conn,
      $"SELECT wh_share_vector_field('{SHARED}', 'embedding', '{SHARED}__embedding_vectors', {DIMENSIONS}, '{SHARED}__read', "
      + $"'ix_{SHARED}_embedding_vec', 'USING hnsw (vector vector_cosine_ops)')");
    await _executeAsync(conn, $"CREATE INDEX ix_{SHARED}_embedding_hash ON {SHARED} (embedding_hash)");

    // The distinct vectors, then every row naming one of them (deterministic: setseed).
    await _executeAsync(conn, $"""
      SELECT setseed(0.42);
      CREATE TABLE wb_plan_vectors AS
        SELECT n, ARRAY(SELECT (random() * 0.1 - 0.05)::real FROM generate_series(1, {DIMENSIONS}) WHERE n > 0)::vector({DIMENSIONS}) AS v
        FROM generate_series(1, {DISTINCT}) n;
      """);
    var inlineLoad = await _timedAsync(conn, _load(INLINE));
    var sharedLoad = await _timedAsync(conn, _load(SHARED));
    // The same load into an inline table whose vector index exists already, as an import into a live table meets it, and
    // into a shared field with no vector index.
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, INLINE + "_ix");
    await _executeAsync(conn, $"ALTER TABLE {INLINE}_ix ALTER COLUMN embedding TYPE vector({DIMENSIONS})");
    await _executeAsync(conn, $"CREATE INDEX ix_{INLINE}_ix_vec ON {INLINE}_ix USING hnsw (embedding vector_cosine_ops)");
    var indexedInlineLoad = await _timedAsync(conn, _load(INLINE + "_ix"));
    await SharedVectorSqlTests.CreateItemsTableAsync(conn, SHARED + "_nx");
    await _executeAsync(conn, $"ALTER TABLE {SHARED}_nx ALTER COLUMN embedding TYPE vector({DIMENSIONS})");
    await _executeAsync(conn,
      $"SELECT wh_share_vector_field('{SHARED}_nx', 'embedding', '{SHARED}_nx__embedding_vectors', {DIMENSIONS}, '{SHARED}_nx__read', NULL, NULL)");
    var unindexedSharedLoad = await _timedAsync(conn, _load(SHARED + "_nx"));
    await _executeAsync(conn, $"CREATE INDEX ix_{INLINE}_embedding_vec ON {INLINE} USING hnsw (embedding vector_cosine_ops)");
    foreach (var table in new[] { INLINE, SHARED, SHARED + "__embedding_vectors" }) {
      await _executeAsync(conn, $"VACUUM ANALYZE {table}");
    }

    var inlineBytes = await SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT pg_total_relation_size('{INLINE}')");
    var sharedRowBytes = await SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT pg_total_relation_size('{SHARED}')");
    var vectorBytes = await SharedVectorSqlTests._scalarAsync<long>(conn, $"SELECT pg_total_relation_size('{SHARED}__embedding_vectors')");
    var id = await SharedVectorSqlTests._scalarAsync<Guid>(conn, $"SELECT id FROM {SHARED} ORDER BY id OFFSET {ROWS / 2} LIMIT 1");
    var inlineId = await SharedVectorSqlTests._scalarAsync<Guid>(conn, $"SELECT id FROM {INLINE} ORDER BY id OFFSET {ROWS / 2} LIMIT 1");
    const string QUERY = "(SELECT v FROM wb_plan_vectors WHERE n = 7)";

    var report = new List<string> {
      $"rows {ROWS}, distinct vectors {DISTINCT}, dimensions {DIMENSIONS}",
      $"load: inline, no index {inlineLoad} ms; inline, index present {indexedInlineLoad} ms; "
        + $"shared, index present {sharedLoad} ms; shared, no index {unindexedSharedLoad} ms",
      $"size: inline {inlineBytes:N0} B; shared rows {sharedRowBytes:N0} B + vectors {vectorBytes:N0} B = {sharedRowBytes + vectorBytes:N0} B",
      await _planAsync(conn, "by-id read, inline", $"SELECT embedding::real[] FROM {INLINE} WHERE id = '{inlineId}'"),
      await _planAsync(conn, "by-id read, shared view", $"SELECT embedding::real[] FROM {SHARED}__read WHERE id = '{id}'"),
      await _planAsync(conn, "by-id read, shared subselect (Dapper)",
        $"SELECT COALESCE(embedding, (SELECT wb_v.vector FROM {SHARED}__embedding_vectors wb_v WHERE wb_v.vector_hash = embedding_hash))::real[] FROM {SHARED} WHERE id = '{id}'"),
      await _planAsync(conn, "document only, shared view", $"SELECT data FROM {SHARED}__read WHERE id = '{id}'"),
      await _planAsync(conn, "top-10 cosine, inline", $"SELECT id FROM {INLINE} ORDER BY embedding <=> {QUERY} LIMIT 10"),
      await _planAsync(conn, "top-10 cosine, shared view", $"SELECT id FROM {SHARED}__read ORDER BY embedding <=> {QUERY} LIMIT 10"),
      await _planAsync(conn, "top-10 cosine, shared, driven by the vector table (the search the framework runs)",
        $"SELECT r.id FROM {SHARED}__read r JOIN {SHARED}__embedding_vectors v ON r.embedding_hash = v.vector_hash "
        + $"ORDER BY v.vector <=> {QUERY} LIMIT 10", widen: true),
      await _planAsync(conn, "exact top-10 cosine, inline (no index)",
        $"SELECT id FROM {INLINE} ORDER BY embedding <=> {QUERY} LIMIT 10", exact: true),
      await _planAsync(conn, "exact top-10 cosine, shared view (no index)",
        $"SELECT id FROM {SHARED}__read ORDER BY embedding <=> {QUERY} LIMIT 10", exact: true),
    };
    Console.WriteLine("SHARED VECTOR PLAN REPORT\n" + string.Join("\n", report));

    await Assert.That(sharedRowBytes + vectorBytes).IsLessThan(inlineBytes)
      .Because("with 90% of rows repeating a vector, sharing stores less");
  }

  private static string _load(string table) => $"""
    INSERT INTO {table} (id, data, metadata, scope, created_at, updated_at, version, embedding)
    SELECT gen_random_uuid(), '{"{}"}', '{"{}"}', '{"{}"}', now(), now(), 1, w.v
    FROM generate_series(1, {ROWS}) g JOIN wb_plan_vectors w ON w.n = 1 + (g * 7919) % {DISTINCT}
    """;

  private static async Task<long> _timedAsync(NpgsqlConnection conn, string sql) {
    var started = TimeProvider.System.GetTimestamp(); // review-checks:allow a reported load timing, never asserted on
    await _executeAsync(conn, sql);
    return (long)TimeProvider.System.GetElapsedTime(started).TotalMilliseconds; // review-checks:allow a reported load timing, never asserted on
  }

  private static async Task<string> _planAsync(NpgsqlConnection conn, string name, string sql, bool exact = false, bool widen = false) {
    await using var transaction = await conn.BeginTransactionAsync();
    if (widen) {
      await using var wider = new NpgsqlCommand(Whizbang.Data.EFCore.Postgres.QueryTranslation.SharedVectorCommandInterceptor.WIDEN, conn, transaction);
      await wider.ExecuteNonQueryAsync();
    }
    if (exact) {
      await using var off = new NpgsqlCommand("SET LOCAL enable_indexscan = off", conn, transaction);
      await off.ExecuteNonQueryAsync();
    }
    await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, conn, transaction);
    var json = (string)(await command.ExecuteScalarAsync())!;
    await transaction.RollbackAsync();
    using var plan = JsonDocument.Parse(json);
    var root = plan.RootElement[0];
    var nodes = new List<string>();
    _walk(root.GetProperty("Plan"), nodes, 0);
    var time = root.GetProperty("Execution Time").GetDouble().ToString("0.000", CultureInfo.InvariantCulture);
    return $"{name}: {time} ms | {string.Join(" > ", nodes)}";
  }

  private static void _walk(JsonElement node, List<string> nodes, int depth) {
    var label = node.GetProperty("Node Type").GetString()!;
    if (node.TryGetProperty("Index Name", out var index)) {
      label += $" ({index.GetString()})";
    } else if (node.TryGetProperty("Relation Name", out var relation)) {
      label += $" ({relation.GetString()})";
    }
    var hits = node.TryGetProperty("Shared Hit Blocks", out var h) ? h.GetInt64() : 0;
    nodes.Add($"{new string('-', depth)}{label} rows={node.GetProperty("Actual Rows").GetDouble()} hit={hits}");
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _walk(child, nodes, depth + 1);
      }
    }
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var command = new NpgsqlCommand(sql, conn) { CommandTimeout = 1200 };
    await command.ExecuteNonQueryAsync();
  }
}
