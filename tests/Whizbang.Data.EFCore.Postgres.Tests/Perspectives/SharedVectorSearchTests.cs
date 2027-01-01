// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Pgvector;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2629: a search over a settled shared vector field is driven by its vector table, so the declared vector index serves
/// it: the vectors in distance order, joined to the rows by the reference, the query's filters applied in the join, the
/// scan widened so a top-k fills. It ranks as a search over an inline copy of the same rows does, with a tenant filter
/// that rejects nearly every candidate and with hundreds of rows on one vector; an unindexed field is ranked exactly, and
/// a field that is not settled is ranked from either place.
/// </summary>
/// <docs>fundamentals/lenses/vector-search#shared-vector-fields</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/SharedVectorSearch.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/SharedVectorCommandInterceptor.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
[NotInParallel(SharedVectorStates.KEY)]   // the shared vector field states are process-wide
public class SharedVectorSearchTests : EFCoreTestBase {
  private const string VECTORS = SharedVectorDbContext.SHARED_CONTRACT + "__embedding_vectors";
  private const string RARE = "rare";

  private NpgsqlDataSource _dataSource = null!;
  private string _store = "";
  private readonly CapturingInterceptor _captured = new();

  [Before(Test)]
  public async Task SetupSharedVectorStatesAsync() {
    var builder = new NpgsqlDataSourceBuilder(ConnectionString);
    builder.UseVector();
    _dataSource = builder.Build();
    await SharedVectorDbContext.InitializeAsync(_dataSource);
    await using var connection = await _dataSource.OpenConnectionAsync();
    _store = SharedVectorFields.Store(connection.Database, "public");
    await _seedAsync();
  }

  [After(Test)]
  public async Task TeardownSharedVectorStatesAsync() {
    SharedVectorFields.Replace(_store, []);
    await _dataSource.DisposeAsync();
  }

  [Test]
  public async Task ASettledIndexedField_IsSearchedThroughItsVectorIndex_JoinedToTheRowsByTheReferenceAsync() {
    await _executeAsync($"CREATE INDEX sv_cosine ON {VECTORS} USING hnsw (vector vector_cosine_ops)");
    await _readStatesAsync();
    var search = await _vectorAsync(7);

    await using var context = _context();
    var nearest = await _rows(context).OrderByCosineDistance(m => m.Embedding, search).Take(10).ToListAsync();
    var plan = await ExplainAsync(_dataSource, _captured.Last!);
    var rare = await _rows(context).Where(r => r.Scope.TenantId == RARE)
      .OrderByCosineDistance(m => m.Embedding, search).Take(10).ToListAsync();
    var filteredPlan = await ExplainAsync(_dataSource, _captured.Last!);

    await Assert.That(_captured.Last!.CommandText).StartsWith(SharedVectorCommandInterceptor.WIDEN);
    await Assert.That(nearest).Count().IsEqualTo(10);
    await Assert.That(plan).Contains("Index Scan using sv_cosine").Because("the vector index orders the candidates");
    await Assert.That(plan).Contains("idx_shared_vector_document_embedding_hash").Because("each candidate's rows are found by their reference");
    await Assert.That(plan).DoesNotContain("Seq Scan");
    await Assert.That(rare).Count().IsEqualTo(10).Because("the widened scan fills the top 10 although 98% of the rows are filtered out");
    await Assert.That(filteredPlan).Contains("Index Scan using sv_cosine");
    await Assert.That(filteredPlan).DoesNotContain($"Seq Scan on {VECTORS}");
    Console.WriteLine("SHARED VECTOR SEARCH PLAN\n" + plan + "\nFILTERED\n" + filteredPlan);
  }

  [Test]
  [Arguments("cosine")]
  [Arguments("l2")]
  [Arguments("inner product")]
  public async Task ASettledIndexedField_RanksAsTheInlineFormDoes_UnderAFilterThatRejectsMostCandidatesAsync(string distance) {
    var ops = distance switch { "cosine" => "vector_cosine_ops", "l2" => "vector_l2_ops", _ => "vector_ip_ops" };
    await _executeAsync($"CREATE INDEX sv_ann ON {VECTORS} USING hnsw (vector {ops})");
    await _readStatesAsync();

    // Near a spread vector, and at the vector 500 more rows share.
    foreach (var n in new[] { 7, 1 }) {
      var search = await _vectorAsync(n);
      await using var context = _context();
      var shared = await _ids(_order(_rows(context).Where(r => r.Scope.TenantId == RARE), distance, search).ThenBy(r => r.Id).Take(10));
      var inline = await _ids(_order(_inline(context).Where(r => r.Scope.TenantId == RARE), distance, search).ThenBy(r => r.Id).Take(10));

      await Assert.That(_captured.Texts.Last(t => t.Contains(SharedVectorSearch.TAG, StringComparison.Ordinal))).IsNotNull();
      await Assert.That(shared).IsEquivalentTo(inline, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"{distance} near vector {n}");
      await Assert.That(shared).Count().IsEqualTo(10);
    }
  }

  [Test]
  public async Task AThresholdBesideTheOrdering_KeepsOnlyTheRowsWithinIt_AsTheInlineFormDoesAsync() {
    await _executeAsync($"CREATE INDEX sv_cosine ON {VECTORS} USING hnsw (vector vector_cosine_ops)");
    await _readStatesAsync();
    var search = await _vectorAsync(1);

    await using var context = _context();
    var shared = await _ids(_rows(context).Where(r => r.Scope.TenantId == RARE).WithinCosineDistance(m => m.Embedding, search, 0.05)
      .OrderByCosineDistance(m => m.Embedding, search).ThenByDescending(r => r.Version).ThenBy(r => r.Id).Take(25));
    var inline = await _ids(_inline(context).Where(r => r.Scope.TenantId == RARE).WithinCosineDistance(m => m.Embedding, search, 0.05)
      .OrderByCosineDistance(m => m.Embedding, search).ThenByDescending(r => r.Version).ThenBy(r => r.Id).Take(25));

    await Assert.That(shared).IsEquivalentTo(inline, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(shared.Count).IsGreaterThan(0);
  }

  [Test]
  public async Task AnUnindexedSharedField_IsRankedExactlyAsync() {
    await _readStatesAsync();
    var search = await _vectorAsync(11);

    await using var context = _context();
    var shared = await _ids(_rows(context).OrderByL2Distance(m => m.Embedding, search).ThenBy(r => r.Id).Take(200));
    var plan = await ExplainAsync(_dataSource, _captured.Last!);
    var inline = await _ids(_inline(context).OrderByL2Distance(m => m.Embedding, search).ThenBy(r => r.Id).Take(200));

    await Assert.That(shared).IsEquivalentTo(inline, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("with no vector index the vector table is read whole and sorted, which is exact");
    await Assert.That(plan).Contains($"Seq Scan on {VECTORS}").Because("the search is still driven by the vector table");
  }

  [Test]
  public async Task AFieldThatIsNotSettled_IsRankedFromEitherPlace_WithoutTheVectorTableAsync() {
    await _executeAsync($"CREATE INDEX sv_cosine ON {VECTORS} USING hnsw (vector vector_cosine_ops)");
    await _executeAsync($"UPDATE wh_shared_vector_fields SET state = 'converting_in' WHERE table_name = '{SharedVectorDbContext.SHARED_TABLE}'");
    await _readStatesAsync();
    var search = await _vectorAsync(3);

    await using var context = _context();
    var shared = await _ids(_rows(context).Where(r => r.Scope.TenantId == RARE).OrderByCosineDistance(m => m.Embedding, search).ThenBy(r => r.Id).Take(10));
    var sharedText = _captured.Last!.CommandText;
    var inline = await _ids(_inline(context).Where(r => r.Scope.TenantId == RARE).OrderByCosineDistance(m => m.Embedding, search).ThenBy(r => r.Id).Take(10));

    await Assert.That(sharedText).DoesNotContain(SharedVectorSearch.TAG)
      .Because("rows written before the field was shared may still hold their vector inline, which the vector table does not");
    await Assert.That(shared).IsEquivalentTo(inline, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  // ===== helpers =====

  private SharedVectorDbContext _context() =>
    new(new DbContextOptionsBuilder<SharedVectorDbContext>(SharedVectorDbContext.Options(_dataSource)).AddInterceptors(_captured).Options);

  private static IQueryable<PerspectiveRow<SharedVectorDocument>> _rows(SharedVectorDbContext context) =>
    context.Set<PerspectiveRow<SharedVectorDocument>>().AsNoTracking();

  private static IQueryable<PerspectiveRow<InlineVectorDocument>> _inline(SharedVectorDbContext context) =>
    context.Set<PerspectiveRow<InlineVectorDocument>>().AsNoTracking();

  private static IOrderedQueryable<PerspectiveRow<SharedVectorDocument>> _order(
      IQueryable<PerspectiveRow<SharedVectorDocument>> query, string distance, float[] search) =>
    distance switch {
      "cosine" => query.OrderByCosineDistance(m => m.Embedding, search),
      "l2" => query.OrderByL2Distance(m => m.Embedding, search),
      _ => query.OrderByInnerProductDistance(m => m.Embedding, search),
    };

  private static IOrderedQueryable<PerspectiveRow<InlineVectorDocument>> _order(
      IQueryable<PerspectiveRow<InlineVectorDocument>> query, string distance, float[] search) =>
    distance switch {
      "cosine" => query.OrderByCosineDistance(m => m.Embedding, search),
      "l2" => query.OrderByL2Distance(m => m.Embedding, search),
      _ => query.OrderByInnerProductDistance(m => m.Embedding, search),
    };

  private static async Task<List<Guid>> _ids<TModel>(IQueryable<PerspectiveRow<TModel>> query) where TModel : class =>
    [.. (await query.ToListAsync()).Select(r => r.Id)];

  private async Task _readStatesAsync() {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = SharedVectorFieldStates.Select("");
    SharedVectorFieldStates.Apply(_store, (string?)await command.ExecuteScalarAsync());
  }

  /// <summary>
  /// 2,000 spread vectors, ten rows on each and 500 more on vector 1; every 50th row is the rare tenant's. The same rows
  /// (the same ids) in both tables, the shared one written through its trigger.
  /// </summary>
  private async Task _seedAsync() {
    await using (var context = _context()) {
      var store = new EFCorePostgresPerspectiveStore<SharedVectorDocument>(context, SharedVectorDbContext.SHARED_TABLE);
      await store.UpsertWithPhysicalFieldsAsync(Guid.Empty, new SharedVectorDocument { Title = "template", Embedding = [] },
        new Dictionary<string, object?> { ["embedding"] = null, ["embedding_hash"] = null });
    }
    await _executeAsync("""
      SELECT setseed(0.2629);
      CREATE TABLE sv_source AS
        SELECT n, ARRAY[random() * 2 - 1, random() * 2 - 1, random() * 2 - 1]::real[] AS v FROM generate_series(1, 2000) n;
      CREATE TABLE sv_rows AS
        SELECT md5('row' || g)::uuid AS id, s.v, CASE WHEN g % 50 = 0 THEN 'rare' ELSE 'common' END AS tenant
        FROM generate_series(1, 20500) g
        JOIN sv_source s ON s.n = CASE WHEN g > 20000 THEN 1 ELSE 1 + g % 2000 END;
      """);
    foreach (var table in new[] { SharedVectorDbContext.SHARED_TABLE, SharedVectorDbContext.INLINE_TABLE }) {
      var reference = table == SharedVectorDbContext.SHARED_TABLE ? ", embedding_hash" : "";
      var nothing = table == SharedVectorDbContext.SHARED_TABLE ? ", NULL" : "";
      await _executeAsync($$"""
        INSERT INTO {{table}} (id, data, metadata, scope, created_at, updated_at, version, embedding{{reference}})
        SELECT r.id, t.data, t.metadata, jsonb_set(t.scope, '{t}', to_jsonb(r.tenant)), t.created_at, t.updated_at, 1, r.v::vector{{nothing}}
        FROM sv_rows r CROSS JOIN (SELECT * FROM {{SharedVectorDbContext.SHARED_TABLE}} WHERE id = '{{Guid.Empty}}') t
        """);
    }
    await _executeAsync($"DELETE FROM {SharedVectorDbContext.SHARED_TABLE} WHERE id = '{Guid.Empty}'");
    await _executeAsync($"ANALYZE {SharedVectorDbContext.SHARED_TABLE}; ANALYZE {SharedVectorDbContext.INLINE_TABLE}; ANALYZE {VECTORS}");
  }

  private async Task<float[]> _vectorAsync(int n) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT v FROM sv_source WHERE n = @n";
    command.Parameters.AddWithValue(nameof(n), n);
    return (float[])(await command.ExecuteScalarAsync())!;
  }

  /// <summary>The plan of a statement the context ran, with the widening it ran under.</summary>
  internal static async Task<string> ExplainAsync(NpgsqlDataSource dataSource, RanCommand ran) {
    await using var connection = await dataSource.OpenConnectionAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    var text = ran.CommandText;
    if (text.StartsWith(SharedVectorCommandInterceptor.WIDEN, StringComparison.Ordinal)) {
      await using var widen = new NpgsqlCommand(SharedVectorCommandInterceptor.WIDEN, connection, transaction);
      await widen.ExecuteNonQueryAsync();
      text = text[SharedVectorCommandInterceptor.WIDEN.Length..];
    }
    await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, COSTS OFF) " + text, connection, transaction);
    foreach (var parameter in ran.Parameters) {
      explain.Parameters.Add(parameter.Clone());
    }
    var lines = new List<string>();
    await using (var reader = await explain.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }
    await transaction.RollbackAsync();
    return string.Join('\n', lines);
  }

  private async Task _executeAsync(string sql) {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    await command.ExecuteNonQueryAsync();
  }

  /// <summary>A statement as it ran: its text and a copy of its parameters.</summary>
  internal sealed record RanCommand(string CommandText, IReadOnlyList<NpgsqlParameter> Parameters);

  /// <summary>Records each command the context runs, after the framework's interceptors rewrote it.</summary>
  internal sealed class CapturingInterceptor : DbCommandInterceptor {
    public List<string> Texts { get; } = [];

    public RanCommand? Last { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) {
      Texts.Add(command.CommandText);
      Last = new RanCommand(command.CommandText, [.. command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone())]);
      return ValueTask.FromResult(result);
    }
  }
}

/// <summary>The lock every test that reads shared vector field states for the fixture's tables takes.</summary>
internal static class SharedVectorStates {
  public const string KEY = "shared-vector-states";
}
