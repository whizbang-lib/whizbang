// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>The model of the scope index fixture.</summary>
[SuppressIndexAdvisory("index-use fixture: every query filters the scope, never the model")]
public class ScopeIndexModel {
  public string Name { get; set; } = string.Empty;
}

/// <summary>
/// The scope filters a GIN index on the scope answered on the complex mapping still reach it on a converted scope
/// (dotnet/efcore#40026, #3297), and the collection filters the converted scope compiles to jsonb operators reach it too,
/// measured with <c>EXPLAIN</c> against a table of a few thousand rows.
/// </summary>
/// <remarks>
/// Sequential scans are turned off for the plan, as in <c>GinContainmentIntegrationTests</c>: the question is whether
/// the index can answer the SQL at all, which a small table's cost estimate would otherwise hide.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ConvertedScopeMembers.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/JsonbContainment.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel] // Reads the process-wide containment mode every perspective query compiles under: runs alone.
public class ConvertedScopeIndexUseTests : EFCoreTestBase {
  private const string TABLE = "wh_per_scope_index_use";
  private const string INDEX = "idx_scope_index_use_gin";
  private const string TENANT_INDEX = "idx_scope_index_use_tenant";

  private sealed class IndexContext(DbContextOptions<IndexContext> options, bool converted) : DbContext(options) {
    public bool Converted { get; } = converted;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      PerspectiveScopeTables.Map(modelBuilder);
      modelBuilder.Entity<PerspectiveRow<ScopeIndexModel>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at");
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        entity.Property(e => e.Version).HasColumnName("version");
        entity.Ignore(e => e.DeletedId);
        entity.Ignore(e => e.DeletedAt);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        if (Converted) {
          PerspectiveScopeMapping.Map(entity);
        } else {
          // The reference: the mapping every row had before #3297.
          entity.ComplexProperty(e => e.Scope, s => {
            s.ToJson("scope");
            s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
          });
        }
      });
      modelBuilder.UseWhizbangJsonbContainment();
    }
  }

  private sealed class ModelPerMapping : IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) =>
      (context.GetType(), ((IndexContext)context).Converted, designTime);
  }

  /// <summary>Counts this fixture's compilations: the proof each containment mode compiles its own query.</summary>
  private static readonly QueryCompilationCounter _compilations = new();

  private IndexContext _context(bool converted) {
    var dataSourceBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
    dataSourceBuilder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    var options = new DbContextOptionsBuilder<IndexContext>()
      .UseNpgsql(dataSourceBuilder.Build(), npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ReplaceService<IModelCacheKeyFactory, ModelPerMapping>()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .AddInterceptors(_compilations)
      .ReplaceService<ICompiledQueryCacheKeyGenerator, CompiledQueryPerContainmentMode>()
      .Options;
    return new IndexContext(options, converted);
  }

  [Before(Test)]
  public async Task SeedAsync() {
    JsonbContainmentSwitch.Reset();
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $$"""
      CREATE TABLE {{TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL, scope jsonb NOT NULL,
        created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, version int NOT NULL);
      INSERT INTO {{TABLE}}
      SELECT gen_random_uuid(), jsonb_build_object('Name', 'row-' || g), '{"EventType": "event-a"}',
        jsonb_build_object('c', null, 'o', null, 't', 'tenant-' || (g % 50), 'u', 'user-' || g,
          'ap', jsonb_build_array('user:' || g, 'group:' || (g % 20)),
          'ex', jsonb_build_array(jsonb_build_object('k', 'region', 'v', 'r' || (g % 30))), 'dec', false, 'sys', false),
        now(), now(), 1
      FROM generate_series(1, 4000) g;
      CREATE INDEX {{INDEX}} ON {{TABLE}} USING gin (scope);
      CREATE INDEX {{TENANT_INDEX}} ON {{TABLE}} ((scope->>'t'));
      """;
    await command.ExecuteNonQueryAsync();
    // VACUUM cannot run inside the batch above: its own command.
    await using var vacuum = new NpgsqlCommand($"VACUUM (ANALYZE) {TABLE}", connection);
    await vacuum.ExecuteNonQueryAsync();
  }

  private async Task<string> _planAsync(IQueryable<PerspectiveRow<ScopeIndexModel>> query) {
    var sql = query.Select(r => r.Id).ToQueryString();
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection)) {
      await off.ExecuteNonQueryAsync();
    }
    await using var explain = new NpgsqlCommand("EXPLAIN " + sql, connection);
    var lines = new List<string>();
    await using var reader = await explain.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      lines.Add(reader.GetString(0));
    }
    return sql + "\n" + string.Join('\n', lines);
  }

  /// <summary>
  /// A tenant filter reached an index on the complex mapping, and still does: the GIN index through the containment
  /// rewrite, and the tenant expression index (as the generated schema builds both) through the extraction.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ATenantFilter_StillReachesTheScopeIndexesAsync(bool converted) {
    await using var context = _context(converted);
    var rows = context.Set<PerspectiveRow<ScopeIndexModel>>();

    var contained = await _planAsync(rows.Where(r => r.Scope.TenantId == "tenant-7"));
    JsonbContainmentSwitch.SetMode(Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment.ContainmentMode.Off);
    try {
      await using var extracting = _context(converted);
      var extracted = await _planAsync(extracting.Set<PerspectiveRow<ScopeIndexModel>>().Where(r => r.Scope.TenantId == "tenant-8"));
      await Assert.That(extracted).Contains(TENANT_INDEX, StringComparison.Ordinal);
    } finally {
      JsonbContainmentSwitch.Reset();
    }

    await Assert.That(contained).Contains(INDEX, StringComparison.Ordinal);
  }

  /// <summary>
  /// An allowed principal and an extension, which the complex mapping read with a per-row EXISTS no index covered,
  /// compile to containment of the scope on a converted scope and reach its GIN index.
  /// </summary>
  [Test]
  public async Task TheConvertedScopesCollectionOperators_ReachTheIndexAsync() {
    await using var context = _context(converted: true);
    var rows = context.Set<PerspectiveRow<ScopeIndexModel>>();

    var contains = await _planAsync(rows.Where(r => r.Scope.AllowedPrincipals.Contains("user:7")));
    var extension = await _planAsync(rows.Where(r => r.Scope.Extensions.Any(e => e.Key == "region" && e.Value == "r7")));

    await Assert.That(contains).Contains(INDEX, StringComparison.Ordinal);
    await Assert.That(extension).Contains(INDEX, StringComparison.Ordinal);
  }

  /// <summary>
  /// Each containment mode this fixture selects compiles its own query, rather than being served the query another mode
  /// compiled, so each mode's cases assert that mode's SQL.
  /// </summary>
  [Test]
  public async Task EachContainmentMode_CompilesItsOwnQueryAsync() =>
    await ContainmentModeIsolationAssert.EachModeCompilesItsOwnQueryAsync(_compilations, _ => {
      using var db = _context(converted: true);
      return db.Set<PerspectiveRow<ScopeIndexModel>>().Where(r => r.Version == 4141).Take(41).ToQueryString();
    }, [ContainmentMode.ExpressionTree, ContainmentMode.Off]);
}
