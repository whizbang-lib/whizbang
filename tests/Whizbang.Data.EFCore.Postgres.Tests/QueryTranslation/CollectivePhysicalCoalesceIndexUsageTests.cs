// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// That a collective filter using <c>??</c> on a member stored in a physical column is answered by the column's index,
/// and finds the rows whose column is NULL exactly when the fallback satisfies the filter (#2987).
/// </summary>
/// <remarks>
/// <para>
/// The compiler once wrote <c>(r.Data.Score ?? 0) &lt; 1</c> as <c>COALESCE("score", @fallback) &lt; @value</c>, an
/// expression no index is built over, so the filter scanned the table however the column was indexed. The fallback and
/// the compared value are both known when the SQL is built, so the column is compared as itself and
/// <c>OR "score" IS NULL</c> is added only when the fallback satisfies the comparison, as #2953 does for a document
/// member.
/// </para>
/// <para>
/// Run with Npgsql parameters, as the Entity Framework applier binds the compiled clause. Sequential scans are off for
/// each plan, so the planner takes the index whenever it can answer the predicate at all.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("Shard5")]
public class CollectivePhysicalCoalesceIndexUsageTests {
  private const string TABLE = "wh_per_physical_coalesce";
  private const string SCORE_INDEX = "idx_physical_coalesce_score";
  private const string SEEN_INDEX = "idx_physical_coalesce_seen_at";
  private const int ROWS = 2_000;

  private static readonly DateTimeOffset _cutoff = new(2030, 6, 1, 0, 0, 0, TimeSpan.Zero);

  /// <summary>A model whose nullable members are physical columns.</summary>
  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  public sealed class PhysicalDocument {
    public string Label { get; init; } = "";
    public int? Score { get; init; }
    public DateTimeOffset? SeenAt { get; init; }
  }

  static CollectivePhysicalCoalesceIndexUsageTests() {
    // What the perspective runner's [ModuleInitializer] registers for [PhysicalField] members. The model is this class's
    // own, so no other test reads the registrations.
    PerspectivePhysicalFieldRegistry.Register(typeof(PhysicalDocument), nameof(PhysicalDocument.Score), "score", FieldStorageMode.Split);
    PerspectivePhysicalFieldRegistry.Register(typeof(PhysicalDocument), nameof(PhysicalDocument.SeenAt), "seen_at", FieldStorageMode.Split);
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("phys_coalesce")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;

    // The bulk with a score of 1 or more and a time after the cutoff; "low" below both; "missing" with neither.
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var create = new NpgsqlCommand($$"""
      CREATE TABLE {{TABLE}} (
        id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL, score integer NULL, seen_at timestamptz NULL);
      INSERT INTO {{TABLE}} (id, data, scope, score, seen_at)
      SELECT gen_random_uuid(), jsonb_build_object('Label', 'bulk-' || g), '{}'::jsonb, g,
             @cutoff + make_interval(mins => g)
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, data, scope, score, seen_at) VALUES
        (gen_random_uuid(), '{"Label": "low"}', '{}', 0, @cutoff - interval '1 day'),
        (gen_random_uuid(), '{"Label": "missing"}', '{}', NULL, NULL);
      CREATE INDEX {{SCORE_INDEX}} ON {{TABLE}} (score);
      CREATE INDEX {{SEEN_INDEX}} ON {{TABLE}} (seen_at);
      ANALYZE {{TABLE}};
      """, db);
    create.Parameters.Add(new NpgsqlParameter("cutoff", _cutoff));
    await create.ExecuteNonQueryAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  /// <summary>Runs a filter through the collective predicate compiler: the labels it finds, its SQL and its plan.</summary>
  private async Task<(List<string> Found, string Sql, string Plan)> _collectiveAsync(
      Expression<Func<PerspectiveRow<PhysicalDocument>, bool>> filter) {
    var where = CollectivePredicateSqlCompiler<PhysicalDocument>.Compile(filter, outerTableName: TABLE);
    var sql = $"SELECT data ->> 'Label' FROM {TABLE} WHERE {where.SqlFragment}";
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

    await using (var off = new NpgsqlCommand("SET enable_seqscan = off", db)) {
      await off.ExecuteNonQueryAsync();
    }
    var lines = new List<string>();
    await using (var explain = new NpgsqlCommand($"EXPLAIN {sql}", db)) {
      foreach (var parameter in parameters()) {
        explain.Parameters.Add(parameter);
      }
      await using var reader = await explain.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }
    return (found, sql, string.Join('\n', lines));
  }

  /// <summary>The filters, each with the rows it must find and the index that must answer it.</summary>
  private static (Expression<Func<PerspectiveRow<PhysicalDocument>, bool>> Filter, string[] Rows, string Index) _case(string name) {
    var before = _cutoff.AddDays(-2);
    var after = _cutoff.AddYears(1);
    var cutoff = _cutoff;
    return name switch {
      "the fallback satisfies" => (r => (r.Data.Score ?? 0) < 1, ["low", "missing"], SCORE_INDEX),
      "the fallback does not satisfy" => (r => (r.Data.Score ?? 9999) < 1, ["low"], SCORE_INDEX),
      "value on the left" => (r => 1 > (r.Data.Score ?? 0), ["low", "missing"], SCORE_INDEX),
      "a timestamp the fallback satisfies" => (r => (r.Data.SeenAt ?? before) < cutoff, ["low", "missing"], SEEN_INDEX),
      _ => (r => (r.Data.SeenAt ?? after) < cutoff, ["low"], SEEN_INDEX),
    };
  }

  [Test]
  [Arguments("the fallback satisfies")]
  [Arguments("the fallback does not satisfy")]
  [Arguments("value on the left")]
  [Arguments("a timestamp the fallback satisfies")]
  [Arguments("a timestamp the fallback does not satisfy")]
  public async Task ACoalesceOverAPhysicalColumn_FindsTheNullsExactly_ThroughTheColumnsIndexAsync(string name) {
    var (filter, rows, index) = _case(name);

    var (found, sql, plan) = await _collectiveAsync(filter);

    await Assert.That(found).IsEquivalentTo(rows).Because($"{name}: {sql}");
    await Assert.That(plan).Contains(index, StringComparison.Ordinal).Because($"{sql}\n{plan}");
    await Assert.That(plan).Contains("Index Cond", StringComparison.Ordinal).Because($"{sql}\n{plan}");
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negated ordering is the case under test.")]
  public async Task ANegatedCoalesceOverAPhysicalColumn_ReadsTheNullsAsTheFallbackAsync() {
#pragma warning disable RCS1068 // the negation of an ordering is the shape under test
    var (found, sql, _) = await _collectiveAsync(r => !((r.Data.Score ?? 0) < 1));
#pragma warning restore RCS1068

    await Assert.That(found.Count).IsEqualTo(ROWS).Because(sql);
    await Assert.That(found).DoesNotContain("low").Because(sql);
    await Assert.That(found).DoesNotContain("missing")
      .Because($"a NULL score reads as 0, and !(0 < 1) is false, as the replay evaluates it: {sql}");
  }
}
