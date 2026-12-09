// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Data.Common;
using System.Linq.Expressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.Postgres.Collective;
using Whizbang.Generators.Shared.Models;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// That an <c>[Indexed]</c> strong id in a perspective document is answered by the index the schema builds for it,
/// for every query shape and in either stored form (#2560).
/// </summary>
/// <remarks>
/// <para>
/// A query reads a strong id in either stored form, the UUID string or the object <c>{"Value": ...}</c> an earlier
/// release wrote, and compares it as a uuid (#2518). An index over any other expression is a different index: the
/// planner ignores it and the rows still come back, so the only symptom is a sequential scan. This is the guard that
/// the two stay one expression.
/// </para>
/// <para>
/// Nothing on either side is written out here. The indexes come from the generator's own discovery
/// (<see cref="JsonIndexDiscovery.From"/>) run over this fixture's compiled model, and are created with the statements
/// the schema runs (<see cref="JsonIndexSql.CreateStatements"/>). The queries come from the shipped pipelines: Entity
/// Framework with the strong-id rewrite, and the collective predicate compiler both drivers share. Sequential scans
/// are switched off for each plan, so the planner takes the index whenever it can answer the predicate at all and the
/// assertion does not depend on the table's size.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields</docs>
[Category("Integration")]
[Category("Shard5")]
public class StrongIdJsonIndexUsageTests {
  private const string TABLE = "wh_per_strong_id_index";
  private const string PREFIX = "strong_id_index";

  // Enough rows that a page of them is not the whole table; the plan does not depend on it, seqscan being off.
  private const int ROWS = 2_000;

  private readonly TestOrderId _fresh = TestOrderId.New();
  private readonly TestOrderId _old = TestOrderId.New();
  private readonly TestOrderId _parent = TestOrderId.New();

  private string _databaseName = null!;
  private string _connectionString = null!;
  private DbContextOptions<StrongIdIndexDbContext> _options = null!;

  /// <summary>A perspective model indexing every field it can: a strong id, a nullable one and a string.</summary>
  /// <remarks>
  /// The blanket declaration rather than <c>[Indexed]</c> on each id, so this fixture compiled before #2560 too, when
  /// a declaration on a strong id was refused (WHIZ303) and the blanket skipped it: the plans below were sequential
  /// scans then. <c>JsonIndexGenerationTests</c> covers the per-field declaration.
  /// </remarks>
  [IndexAllFields]
  [SuppressIndexAdvisory("this fixture exists to show which index answers a strong-id filter")]
  public sealed class StrongIdIndexDocument {
    public TestOrderId OrderId { get; init; }

    public TestOrderId? ParentId { get; init; }

    public string Status { get; init; } = "";
  }

  /// <summary>The same document read with a Guid member holding the id, for a comparison of the two.</summary>
  [SuppressIndexAdvisory("this fixture compares two members of one row")]
  public sealed class MirrorDocument {
    public TestOrderId OrderId { get; init; }
    public Guid Mirror { get; init; }
    public string Status { get; init; } = "";
    public string Label { get; init; } = "";
  }

  /// <summary>The same document read with a strong id no row stores, whose declared default the rows read as.</summary>
  [SuppressIndexAdvisory("this fixture reads a key no row has")]
  public sealed class DefaultedDocument {
    public TestOrderId Absent { get; init; }
    public string Status { get; init; } = "";
  }

  /// <summary>The perspective row mapped as the generated configuration maps it, with the shipped query pipeline.</summary>
  public sealed class StrongIdIndexDbContext(DbContextOptions<StrongIdIndexDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<StrongIdIndexDocument>>(entity => {
        entity.ToTable(TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.Version).HasColumnName("version").IsRequired();
      });

      modelBuilder.UseWhizbangJsonbContainment();
      WhizbangIdConvention.Apply(modelBuilder, this);
    }
  }

  /// <summary>
  /// Plans each query Entity Framework runs, on the query's own connection with sequential scans off, before it runs.
  /// </summary>
  private sealed class PlanCapture : DbCommandInterceptor {
    public string Plan { get; private set; } = "";

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) {
      var parameters = command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList();
      Plan = await _planAsync((NpgsqlConnection)command.Connection!, command.CommandText, parameters, cancellationToken);
      return result;
    }
  }

  /// <summary>
  /// The indexes the generator declares for <see cref="StrongIdIndexDocument"/>, found by its own discovery over the
  /// model as this assembly compiled it.
  /// </summary>
  private static ImmutableArray<JsonIndexInfo> _declaredIndexes() {
    var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
    var compilation = CSharpCompilation.Create(
      "strong_id_index_probe",
      references: trusted.Select(path => MetadataReference.CreateFromFile(path)));
    var model = compilation.GetTypeByMetadataName(typeof(StrongIdIndexDocument).FullName!)!;
    return JsonIndexDiscovery.From(model);
  }

  /// <summary>The name the schema gives a key's ordered index.</summary>
  private static string _indexFor(string key) => $"idx_{PREFIX}_{key.ToLowerInvariant()}_json";

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("strong_id_index")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;

    // The registration the generated code makes at startup, so equality and Contains keep the extraction form
    // rather than being sent to the whole-document index.
    JsonIndexRegistry.Register<StrongIdIndexDocument>(nameof(StrongIdIndexDocument.OrderId), IndexKinds.Ordered);
    JsonIndexRegistry.Register<StrongIdIndexDocument>(nameof(StrongIdIndexDocument.ParentId), IndexKinds.Ordered);

    var indexes = string.Join("\n", _declaredIndexes().SelectMany(i => JsonIndexSql.CreateStatements(i, TABLE, PREFIX)));

    // The bulk in the UUID string form with a parent, a tenth in the object form an earlier release wrote, and the
    // two rows the filters look for: one in each form, and only the fresh one without a parent.
    await _executeAsync($$"""
      CREATE TABLE {{TABLE}} (
        id uuid PRIMARY KEY,
        created_at timestamptz NOT NULL,
        updated_at timestamptz NOT NULL,
        version integer NOT NULL,
        data jsonb NOT NULL,
        metadata jsonb NOT NULL,
        scope jsonb NOT NULL
      );
      INSERT INTO {{TABLE}} (id, created_at, updated_at, version, data, metadata, scope)
      SELECT gen_random_uuid(), now(), now(), 1,
             CASE WHEN g % 10 = 0
               THEN jsonb_build_object('OrderId', jsonb_build_object('Value', gen_random_uuid()::text),
                                       'ParentId', jsonb_build_object('Value', gen_random_uuid()::text), 'Status', 'bulk')
               ELSE jsonb_build_object('OrderId', gen_random_uuid()::text, 'ParentId', gen_random_uuid()::text, 'Status', 'bulk')
             END,
             '{}'::jsonb, '{}'::jsonb
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, created_at, updated_at, version, data, metadata, scope) VALUES
        (gen_random_uuid(), now(), now(), 1,
         jsonb_build_object('OrderId', '{{_fresh.Value}}', 'ParentId', NULL::text, 'Mirror', '{{_fresh.Value}}',
                            'Status', 'fresh'), '{}', '{}'),
        (gen_random_uuid(), now(), now(), 1,
         jsonb_build_object('OrderId', jsonb_build_object('Value', '{{_old.Value}}'),
                            'ParentId', jsonb_build_object('Value', '{{_parent.Value}}'), 'Mirror', '{{_old.Value}}',
                            'Status', 'old'), '{}', '{}');
      {{indexes}}
      ANALYZE {{TABLE}};
      """);

    _options = new DbContextOptionsBuilder<StrongIdIndexDbContext>()
      .UseNpgsql(_connectionString, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private async Task _executeAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync();
  }

  /// <summary>The plan of a statement with sequential scans off, one line per node.</summary>
  private static async Task<string> _planAsync(
      NpgsqlConnection connection, string sql, IEnumerable<NpgsqlParameter> parameters, CancellationToken cancellationToken) {
    await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection)) {
      await off.ExecuteNonQueryAsync(cancellationToken);
    }

    var lines = new List<string>();
    await using (var explain = new NpgsqlCommand($"EXPLAIN {sql}", connection)) {
      foreach (var parameter in parameters) {
        explain.Parameters.Add(parameter);
      }
      await using var reader = await explain.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        lines.Add(reader.GetString(0));
      }
    }

    await using (var reset = new NpgsqlCommand("RESET enable_seqscan", connection)) {
      await reset.ExecuteNonQueryAsync(cancellationToken);
    }

    return string.Join('\n', lines);
  }

  /// <summary>Runs a filter through Entity Framework: the statuses it finds, its SQL and its plan.</summary>
  private async Task<(List<string> Found, string Sql, string Plan)> _efAsync(
      Expression<Func<PerspectiveRow<StrongIdIndexDocument>, bool>> filter) {
    var capture = new PlanCapture();
    var options = new DbContextOptionsBuilder<StrongIdIndexDbContext>(_options).AddInterceptors(capture).Options;
    await using var context = new StrongIdIndexDbContext(options);
    var query = context.Set<PerspectiveRow<StrongIdIndexDocument>>().Where(filter).Select(r => r.Data.Status);
    var sql = query.ToQueryString();
    var found = await query.ToListAsync();
    return (found, sql, capture.Plan);
  }

  /// <summary>Runs a filter through the collective predicate compiler both drivers share: the statuses and the plan.</summary>
  private async Task<(List<string> Found, string Sql, string Plan)> _collectiveAsync<TModel>(
      Expression<Func<PerspectiveRow<TModel>, bool>> filter) where TModel : class {
    var where = CollectivePredicateSqlCompiler<TModel>.Compile(filter, outerTableName: TABLE);
    var sql = $"SELECT data ->> 'Status' FROM {TABLE} WHERE {where.SqlFragment}";
    List<NpgsqlParameter> parameters() =>
      [.. where.Parameters.Select(p => new NpgsqlParameter(p.Key, p.Value ?? DBNull.Value))];

    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    var found = new List<string>();
    await using (var select = new NpgsqlCommand(sql, db)) {
      foreach (var parameter in parameters()) {
        select.Parameters.Add(parameter);
      }
      await using var reader = await select.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        found.Add(reader.GetString(0));
      }
    }

    return (found, sql, await _planAsync(db, sql, parameters(), CancellationToken.None));
  }

  /// <summary>Asserts that a plan reads the index by its condition, not by walking all of it.</summary>
  private static async Task _assertAnsweredByAsync(string plan, string index, string because) {
    await Assert.That(plan).Contains(index, StringComparison.Ordinal).Because($"{because}\n{plan}");
    await Assert.That(plan).Contains("Index Cond", StringComparison.Ordinal).Because($"{because}\n{plan}");
  }

  [Test]
  public async Task Equality_IsAnsweredByTheStrongIdIndex_InEitherStoredFormAsync() {
    foreach (var (id, status) in new[] { (_fresh, "fresh"), (_old, "old") }) {
      var (found, sql, plan) = await _efAsync(r => r.Data.OrderId == id);

      await Assert.That(found).IsEquivalentTo([status]).Because(sql);
      await _assertAnsweredByAsync(plan, _indexFor("OrderId"), $"an equality on a strong id stored {status}");
    }
  }

  [Test]
  public async Task Contains_IsAnsweredByTheStrongIdIndex_AcrossBothStoredFormsAsync() {
    var wanted = new[] { _fresh, _old };

    var (found, sql, plan) = await _efAsync(r => wanted.Contains(r.Data.OrderId));

    await Assert.That(found).IsEquivalentTo(["fresh", "old"]).Because(sql);
    await Assert.That(sql).Contains("= ANY", StringComparison.Ordinal).Because(sql);
    await _assertAnsweredByAsync(plan, _indexFor("OrderId"), "a Contains over strong ids");
  }

  [Test]
  public async Task NullComparison_OnANullableStrongId_IsAnsweredByItsIndexAsync() {
    var (found, sql, plan) = await _efAsync(r => r.Data.ParentId == null);

    await Assert.That(found).IsEquivalentTo(["fresh"]).Because(sql);
    await _assertAnsweredByAsync(plan, _indexFor("ParentId"), "a null test on a nullable strong id");
  }

  [Test]
  public async Task Equality_OnANullableStrongId_FindsTheObjectForm_ThroughItsIndexAsync() {
    TestOrderId? parent = _parent;

    var (found, sql, plan) = await _efAsync(r => r.Data.ParentId == parent);

    await Assert.That(found).IsEquivalentTo(["old"]).Because(sql);
    await _assertAnsweredByAsync(plan, _indexFor("ParentId"), "an equality on a nullable strong id");
  }

  [Test]
  public async Task CollectiveEquality_IsAnsweredByTheStrongIdIndex_InEitherStoredFormAsync() {
    foreach (var (id, status) in new[] { (_fresh, "fresh"), (_old, "old") }) {
      var (found, sql, plan) = await _collectiveAsync<StrongIdIndexDocument>(r => r.Data.OrderId == id);

      await Assert.That(found).IsEquivalentTo([status]).Because(sql);
      await _assertAnsweredByAsync(plan, _indexFor("OrderId"), $"a collective equality on a strong id stored {status}");
    }
  }

  [Test]
  public async Task CollectiveContains_IsAnsweredByTheStrongIdIndex_AcrossBothStoredFormsAsync() {
    var wanted = new List<TestOrderId> { _fresh, _old };

    var (found, sql, plan) = await _collectiveAsync<StrongIdIndexDocument>(r => wanted.Contains(r.Data.OrderId));

    await Assert.That(found).IsEquivalentTo(["fresh", "old"]).Because(sql);
    await _assertAnsweredByAsync(plan, _indexFor("OrderId"), "a collective Contains over strong ids");
  }

  [Test]
  public async Task CollectiveNullComparison_OnANullableStrongId_IsAnsweredByItsIndexAsync() {
    var (found, sql, plan) = await _collectiveAsync<StrongIdIndexDocument>(r => r.Data.ParentId == null);

    await Assert.That(found).IsEquivalentTo(["fresh"]).Because(sql);
    await _assertAnsweredByAsync(plan, _indexFor("ParentId"), "a collective null test on a nullable strong id");
  }

  [Test]
  public async Task CollectiveEquality_WithTheIdsGuid_IsAnsweredByTheStrongIdIndexAsync() {
    var guid = _old.Value;

    var (found, sql, plan) = await _collectiveAsync<StrongIdIndexDocument>(r => r.Data.OrderId == guid);

    await Assert.That(found).IsEquivalentTo(["old"]).Because(sql);
    await _assertAnsweredByAsync(plan, _indexFor("OrderId"), "a collective equality of a strong id with a Guid");
  }

  /// <summary>
  /// The guard on the collective path: the expression the compiler records as the index candidate for a strong id is
  /// the expression the schema builds the field's index over.
  /// </summary>
  [Test]
  public async Task CollectiveIndexCandidate_IsTheSchemasStrongIdExpressionAsync() {
    var id = _fresh;
    var declared = _declaredIndexes().Single(i => i.JsonKey == "OrderId");

    var where = CollectivePredicateSqlCompiler<StrongIdIndexDocument>.Compile(r => r.Data.OrderId == id, outerTableName: TABLE);

    await Assert.That(where.ReferencedJsonPaths.Single().ColumnExpression)
      .IsEqualTo(JsonIndexSql.Expression("data", declared.JsonKey, declared.Cast))
      .Because("an index candidate over another expression would be an index the comparison never uses");
  }

  [Test]
  public async Task CollectivePredicate_WithoutATable_RecordsNoIndexCandidateAsync() {
    var id = _fresh;

    var where = CollectivePredicateSqlCompiler<StrongIdIndexDocument>.Compile(r => r.Data.OrderId == id);

    await Assert.That(where.ReferencedJsonPaths).IsEmpty();
  }

  /// <summary>A strong id compared with a Guid member of the same row: both read as uuids, in either stored form.</summary>
  [Test]
  public async Task CollectiveCorrelation_OfAStrongIdWithAGuidMember_ComparesBothAsUuidsAsync() {
    var (found, sql, _) = await _collectiveAsync<MirrorDocument>(r => r.Data.Mirror == r.Data.OrderId);

    await Assert.That(found).IsEquivalentTo(["fresh", "old"]).Because(sql);
  }

  /// <summary>Two text members compared with each other still compare as text: only a strong id's partner is read as a uuid.</summary>
  [Test]
  public async Task CollectiveCorrelation_OfTwoTextMembers_ComparesThemAsTextAsync() {
    var where = CollectivePredicateSqlCompiler<MirrorDocument>.Compile(r => r.Data.Status == r.Data.Label);

    // Both can read as null, and C# holds null == null true, so the null pair is added beside the equality (#3000).
    await Assert.That(where.SqlFragment)
      .IsEqualTo("(data->>'Status' = data->>'Label' OR (data->>'Status' IS NULL AND data->>'Label' IS NULL))");
  }

  /// <summary>
  /// A strong id with a declared default reads an absent key as that default, as the replay does (#1044): compared with
  /// the default, the absent keys are added to the member's own read rather than coalesced into it (#2953).
  /// </summary>
  [Test]
  public async Task CollectiveEquality_OnAnAbsentStrongId_ReadsItsDeclaredDefaultAsync() {
    PerspectiveMemberDefaultRegistry.Register(typeof(DefaultedDocument), nameof(DefaultedDocument.Absent), _parent);
    var parent = _parent;

    var (found, sql, _) = await _collectiveAsync<DefaultedDocument>(r => r.Data.Absent == parent);

    await Assert.That(sql).EndsWith("::uuid) IS NULL)", StringComparison.Ordinal);
    await Assert.That(found.Count).IsEqualTo(ROWS + 2).Because(sql);
  }
}
