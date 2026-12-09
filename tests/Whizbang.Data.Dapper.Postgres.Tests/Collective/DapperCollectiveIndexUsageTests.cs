// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Data;
using System.Data.Common;
using System.Linq.Expressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// The Dapper twin of <c>CollectivePhysicalCoalesceIndexUsageTests</c>: a <c>??</c> over a physical column, which once
/// scanned, is answered by the column's index (#2987). Each compiled clause is bound as the Dapper applier binds it, one
/// <see cref="DbCommand.CreateParameter"/> per name, and each filter must find exactly its rows, NULLs and absent keys
/// included, through the index.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
public class DapperCollectiveIndexUsageTests : PostgresTestBase {
  private const string TABLE = "wh_per_dapper_index_usage";
  private const string SCORE_INDEX = "idx_dapper_index_usage_score";
  private const int ROWS = 2_000;

  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  private sealed class UsageModel {
    public string Label { get; init; } = "";
    public int? Score { get; init; }
  }

  static DapperCollectiveIndexUsageTests() {
    // What the perspective runner's [ModuleInitializer] registers. The model is this class's own.
    PerspectivePhysicalFieldRegistry.Register(typeof(UsageModel), nameof(UsageModel.Score), "score", FieldStorageMode.Split);
  }

  // The bulk with a score of 1 or more; "target" within it; "absent" with no score; "other" with a score below the bulk's.
  private async Task _seedAsync() {
    await _executeAsync($$"""
      CREATE TABLE {{TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL, score integer NULL);
      INSERT INTO {{TABLE}} (id, data, scope, score)
      SELECT gen_random_uuid(),
             jsonb_build_object('Label', 'bulk-' || g), '{}'::jsonb, g
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, data, scope, score) VALUES
        (gen_random_uuid(), '{"Label": "target"}', '{}', 5),
        (gen_random_uuid(), '{"Label": "absent"}', '{}', NULL),
        (gen_random_uuid(), '{"Label": "other"}', '{}', 0);
      CREATE INDEX {{SCORE_INDEX}} ON {{TABLE}} (score);
      ANALYZE {{TABLE}};
      """);
  }

  private async Task _executeAsync(string sql) {
    using var connection = await ConnectionFactory.CreateConnectionAsync();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  // As the Dapper applier binds a compiled clause: one parameter per name, a null as DBNull.
  private static void _bind(IDbCommand command, IReadOnlyDictionary<string, object?> parameters) {
    foreach (var (name, value) in parameters) {
      var parameter = command.CreateParameter();
      parameter.ParameterName = name;
      parameter.Value = value ?? DBNull.Value;
      command.Parameters.Add(parameter);
    }
  }

  /// <summary>Runs a filter through the collective predicate compiler: the labels it finds, its SQL and its plan.</summary>
  private async Task<(List<string> Found, string Sql, string Plan)> _collectiveAsync(
      Expression<Func<PerspectiveRow<UsageModel>, bool>> filter) {
    var where = CollectivePredicateSqlCompiler<UsageModel>.Compile(filter, outerTableName: TABLE);
    var sql = $"SELECT data ->> 'Label' FROM {TABLE} WHERE {where.SqlFragment}";

    using var connection = await ConnectionFactory.CreateConnectionAsync();
    var found = new List<string>();
    using (var select = connection.CreateCommand()) {
      select.CommandText = sql;
      _bind(select, where.Parameters);
      using var reader = select.ExecuteReader();
      while (reader.Read()) {
        found.Add(reader.GetString(0));
      }
    }

    using (var off = connection.CreateCommand()) {
      off.CommandText = "SET enable_seqscan = off";
      off.ExecuteNonQuery();
    }
    var lines = new List<string>();
    using (var explain = connection.CreateCommand()) {
      explain.CommandText = $"EXPLAIN {sql}";
      _bind(explain, where.Parameters);
      using var reader = explain.ExecuteReader();
      while (reader.Read()) {
        lines.Add(reader.GetString(0));
      }
    }
    return (found, sql, string.Join('\n', lines));
  }

  /// <summary>The filters, each with the rows it must find and the index that must answer it.</summary>
  private static (Expression<Func<PerspectiveRow<UsageModel>, bool>> Filter, string[] Rows, string Index) _case(string name) {
    return name switch {
      "physical coalesce, the fallback satisfies" => (r => (r.Data.Score ?? 0) < 1, ["absent", "other"], SCORE_INDEX),
      "physical coalesce, the fallback does not satisfy" => (r => (r.Data.Score ?? 9999) < 1, ["other"], SCORE_INDEX),
      _ => (r => 1 > (r.Data.Score ?? 0), ["absent", "other"], SCORE_INDEX),
    };
  }

  [Test]
  [Arguments("physical coalesce, the fallback satisfies")]
  [Arguments("physical coalesce, the fallback does not satisfy")]
  [Arguments("physical coalesce, value on the left")]
  public async Task ACollectiveFilter_FindsExactlyItsRows_ThroughTheIndexAsync(string name) {
    await _seedAsync();
    var (filter, rows, index) = _case(name);

    var (found, sql, plan) = await _collectiveAsync(filter);

    await Assert.That(found).IsEquivalentTo(rows).Because($"{name}: {sql}");
    await Assert.That(plan).Contains(index, StringComparison.Ordinal).Because($"{name}: {sql}\n{plan}");
    await Assert.That(plan).Contains("Index Cond", StringComparison.Ordinal).Because($"{name}: {sql}\n{plan}");
  }
}
