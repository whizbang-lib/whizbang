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
/// The Dapper twin of <c>CollectiveJsonIndexUsageTests</c>, <c>CollectiveDefaultedIndexUsageTests</c> and
/// <c>CollectivePhysicalCoalesceIndexUsageTests</c> for the two shapes that once scanned: a filter on a <c>char</c>
/// member, answered by the index over the <c>character(1)</c> cast of its extraction (#2986), and a <c>??</c> over a
/// physical column, answered by
/// the column's index (#2987). Each compiled clause is bound as the Dapper applier binds it, one
/// <see cref="DbCommand.CreateParameter"/> per name, and each filter must find exactly its rows, NULLs and absent keys
/// included, through the index.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
public class DapperCollectiveIndexUsageTests : PostgresTestBase {
  private const string TABLE = "wh_per_dapper_index_usage";
  private const string INITIAL_INDEX = "idx_dapper_index_usage_initial";
  private const string MAYBE_INITIAL_INDEX = "idx_dapper_index_usage_maybeinitial";
  private const string GRADE_INDEX = "idx_dapper_index_usage_grade";
  private const string SCORE_INDEX = "idx_dapper_index_usage_score";
  private const int ROWS = 2_000;

  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  private sealed class UsageModel {
    public string Label { get; init; } = "";
    public char Initial { get; init; }
    public char? MaybeInitial { get; init; }
    public char Grade { get; init; } = 'D';
    public int? Score { get; init; }
  }

  static DapperCollectiveIndexUsageTests() {
    // What the perspective runner's [ModuleInitializer] registers. The model is this class's own.
    PerspectiveMemberDefaultRegistry.Register(typeof(UsageModel), nameof(UsageModel.Grade), 'D');
    PerspectivePhysicalFieldRegistry.Register(typeof(UsageModel), nameof(UsageModel.Score), "score", FieldStorageMode.Split);
  }

  // The indexes are written out because this project does not reference the generator's discovery: each is the
  // expression JsonIndexSql.Expression builds for its member, which the Entity Framework twins derive and plan.
  // The bulk: letters 'a' to 't' and a score of 1 or more. "target" holds 'z' and the default grade; "absent" was written
  // before Grade and Score existed; "other" holds another grade and a score below the bulk's.
  private async Task _seedAsync() {
    await _executeAsync($$"""
      CREATE TABLE {{TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL, score integer NULL);
      INSERT INTO {{TABLE}} (id, data, scope, score)
      SELECT gen_random_uuid(),
             jsonb_build_object('Label', 'bulk-' || g, 'Initial', chr(97 + g % 20), 'MaybeInitial', chr(97 + g % 20),
                                'Grade', chr(97 + g % 20)),
             '{}'::jsonb, g
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, data, scope, score) VALUES
        (gen_random_uuid(), '{"Label": "target", "Initial": "z", "MaybeInitial": null, "Grade": "D"}', '{}', 5),
        (gen_random_uuid(), '{"Label": "absent", "Initial": "a", "MaybeInitial": "a"}', '{}', NULL),
        (gen_random_uuid(), '{"Label": "other", "Initial": "a", "MaybeInitial": "a", "Grade": "O"}', '{}', 0);
      CREATE INDEX {{INITIAL_INDEX}} ON {{TABLE}} (((data ->> 'Initial')::character(1)));
      CREATE INDEX {{MAYBE_INITIAL_INDEX}} ON {{TABLE}} (((data ->> 'MaybeInitial')::character(1)));
      CREATE INDEX {{GRADE_INDEX}} ON {{TABLE}} (((data ->> 'Grade')::character(1)));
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
    var initials = new List<char> { 'z' };
    var grades = new List<char> { 'D', 'X' };
    return name switch {
      "char equality" => (r => r.Data.Initial == 'z', ["target"], INITIAL_INDEX),
      "char contains" => (r => initials.Contains(r.Data.Initial), ["target"], INITIAL_INDEX),
      "char null test" => (r => r.Data.MaybeInitial == null, ["target"], MAYBE_INITIAL_INDEX),
      "char equality, the default" => (r => r.Data.Grade == 'D', ["target", "absent"], GRADE_INDEX),
      "char equality, not the default" => (r => r.Data.Grade == 'O', ["other"], GRADE_INDEX),
      "char contains, with the default" => (r => grades.Contains(r.Data.Grade), ["target", "absent"], GRADE_INDEX),
      "physical coalesce, the fallback satisfies" => (r => (r.Data.Score ?? 0) < 1, ["absent", "other"], SCORE_INDEX),
      "physical coalesce, the fallback does not satisfy" => (r => (r.Data.Score ?? 9999) < 1, ["other"], SCORE_INDEX),
      _ => (r => 1 > (r.Data.Score ?? 0), ["absent", "other"], SCORE_INDEX),
    };
  }

  [Test]
  [Arguments("char equality")]
  [Arguments("char contains")]
  [Arguments("char null test")]
  [Arguments("char equality, the default")]
  [Arguments("char equality, not the default")]
  [Arguments("char contains, with the default")]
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

  /// <summary>
  /// A negated filter on a char, which no index answers, finds every other row, and an absent key on a defaulted char
  /// reads as its default under the negation as well.
  /// </summary>
  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negated equality is the case under test.")]
  public async Task ANegatedCharFilter_FindsEveryOtherRowAsync() {
    await _seedAsync();

#pragma warning disable RCS1068 // the negation of an equality is the shape under test
    var (notEqual, sql, _) = await _collectiveAsync(r => r.Data.Initial != 'z');
    var (negated, negatedSql, _) = await _collectiveAsync(r => !(r.Data.Initial == 'z'));
    var (notNull, notNullSql, _) = await _collectiveAsync(r => !(r.Data.MaybeInitial == null));
    var (notDefault, defaultSql, _) = await _collectiveAsync(r => !(r.Data.Grade == 'D'));
#pragma warning restore RCS1068

    await Assert.That(notEqual.Count).IsEqualTo(ROWS + 2).Because(sql);
    await Assert.That(notEqual).DoesNotContain("target").Because(sql);
    await Assert.That(negated.Count).IsEqualTo(ROWS + 2).Because(negatedSql);
    await Assert.That(negated).DoesNotContain("target").Because(negatedSql);
    await Assert.That(notNull.Count).IsEqualTo(ROWS + 2).Because(notNullSql);
    await Assert.That(notNull).DoesNotContain("target").Because($"the target's char? is null: {notNullSql}");
    await Assert.That(notDefault.Count).IsEqualTo(ROWS + 1).Because(defaultSql);
    await Assert.That(notDefault).Contains("other").Because(defaultSql);
    await Assert.That(notDefault).DoesNotContain("absent").Because($"an absent key reads as 'D': {defaultSql}");
  }
}
