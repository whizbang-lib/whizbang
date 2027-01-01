// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq.Expressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;
using Whizbang.Generators.Shared.Models;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// That a collective filter on an <c>[Indexed]</c> member that declares a default is answered by the member's index,
/// and finds the rows whose key is absent exactly when the default satisfies the filter (#2953).
/// </summary>
/// <remarks>
/// <para>
/// A document written before a member existed has no key for it, and the replay reads it as the member's declared
/// default (#1044). The collective compiler once read such a member as <c>COALESCE(&lt;member&gt;, @default)</c>, an
/// expression no index is built over, so every such filter scanned the table while the collective index analyzer
/// (WHIZ309) counted the member's index as backing it. Both the default and the compared value are known when the SQL is
/// built, so the filter compares the indexed expression itself and adds <c>OR &lt;member&gt; IS NULL</c> only when the
/// default satisfies it.
/// </para>
/// <para>
/// The indexes are the ones the generator's discovery declares, kept to those the analyzer counts
/// (<see cref="JsonIndexSql.AnswersCollectiveFilter"/>), created with the statements the schema runs. Sequential scans
/// are off for each plan.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("Shard5")]
public class CollectiveDefaultedIndexUsageTests {
  private const string TABLE = "wh_per_defaulted_index";
  private const string SIBLING_TABLE = "wh_per_defaulted_sibling";
  private const string PREFIX = "defaulted_index";
  private const string SIBLING_PREFIX = "defaulted_sibling";
  private const int ROWS = 2_000;

  /// <summary>A model whose indexed members declare defaults, and one that does not.</summary>
  [IndexAllFields]
  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  public sealed class DefaultedDocument {
    public string Label { get; init; } = "";
    public string Status { get; init; } = "Draft";
    public long Ordinal { get; init; } = 5;
    public int? Score { get; init; }
    public long Big { get; init; }
    public char Grade { get; init; } = 'D';
  }

  /// <summary>A sibling perspective whose indexed member declares a default, for a correlated cohort.</summary>
  [IndexAllFields]
  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  public sealed class SiblingDocument {
    public long Ordinal { get; init; } = 5;
  }

  /// <summary>The query context a collective handler is given, naming the sibling's table.</summary>
  private sealed class SiblingQuery : ICollectiveQuery, ICollectiveSiblingTableSource {
    public IQueryable<PerspectiveRow<TOther>> Of<TOther>() where TOther : class =>
      Array.Empty<PerspectiveRow<TOther>>().AsQueryable();

    public string TableFor(Type modelType) => SIBLING_TABLE;
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  static CollectiveDefaultedIndexUsageTests() {
    // What the perspective runner's [ModuleInitializer] registers for members whose declarations carry initializers.
    // The models are this class's own, so the registrations are never removed and no other test reads them.
    PerspectiveMemberDefaultRegistry.Register(typeof(DefaultedDocument), nameof(DefaultedDocument.Status), "Draft");
    PerspectiveMemberDefaultRegistry.Register(typeof(DefaultedDocument), nameof(DefaultedDocument.Ordinal), 5L);
    PerspectiveMemberDefaultRegistry.Register(typeof(DefaultedDocument), nameof(DefaultedDocument.Grade), 'D');
    PerspectiveMemberDefaultRegistry.Register(typeof(SiblingDocument), nameof(SiblingDocument.Ordinal), 5L);
  }

  private static ImmutableArray<JsonIndexInfo> _declaredIndexes<TModel>() {
    var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
    var compilation = CSharpCompilation.Create(
      "defaulted_index_probe",
      references: trusted.Select(path => MetadataReference.CreateFromFile(path)));
    return JsonIndexDiscovery.From(compilation.GetTypeByMetadataName(typeof(TModel).FullName!));
  }

  /// <summary>The schema's statements for every index the collective analyzer counts as backing a filter.</summary>
  private static string _indexStatements<TModel>(string table, string prefix) =>
    string.Join("\n", _declaredIndexes<TModel>()
      .Where(JsonIndexSql.AnswersCollectiveFilter)
      .SelectMany(i => JsonIndexSql.CreateStatements(i, table, prefix)));

  private static string _indexFor<TModel>(string key, string table, string prefix) =>
    JsonIndexSql.OrderedIndex(_declaredIndexes<TModel>().Single(i => i.JsonKey == key), table, prefix)!.Value.Name;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("dflt_index")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;

    // The bulk with every key set; "absent", written before Status, Ordinal and Score existed; "draft" holding the
    // defaults; "other" holding other values. The sibling's bulk matches nothing, and one sibling row lacks Ordinal.
    await _executeAsync($$"""
      CREATE TABLE {{TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL);
      CREATE TABLE {{SIBLING_TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL);
      INSERT INTO {{TABLE}} (id, data, scope)
      SELECT gen_random_uuid(),
             jsonb_build_object('Label', 'bulk-' || g, 'Status', 'bulk-' || g, 'Ordinal', g + 100, 'Score', g,
                                'Big', -g, 'Grade', chr(97 + g % 20)),
             '{}'::jsonb
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, data, scope) VALUES
        (gen_random_uuid(), '{"Label": "absent", "Big": 5}', '{}'),
        (gen_random_uuid(), '{"Label": "draft", "Status": "Draft", "Ordinal": 5, "Big": 150, "Grade": "D"}', '{}'),
        (gen_random_uuid(), '{"Label": "other", "Status": "Other", "Ordinal": 1, "Big": -1, "Grade": "O"}', '{}');
      INSERT INTO {{SIBLING_TABLE}} (id, data, scope)
      SELECT gen_random_uuid(), jsonb_build_object('Ordinal', g + 100), '{}'::jsonb FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{SIBLING_TABLE}} (id, data, scope) VALUES (gen_random_uuid(), '{}', '{}');
      {{_indexStatements<DefaultedDocument>(TABLE, PREFIX)}}
      {{_indexStatements<SiblingDocument>(SIBLING_TABLE, SIBLING_PREFIX)}}
      ANALYZE {{TABLE}};
      ANALYZE {{SIBLING_TABLE}};
      """);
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

  /// <summary>Runs a filter through the collective predicate compiler: the labels it finds, its SQL and its plan.</summary>
  private async Task<(List<string> Found, string Sql, string Plan)> _collectiveAsync(
      Expression<Func<PerspectiveRow<DefaultedDocument>, bool>> filter) {
    var where = CollectivePredicateSqlCompiler<DefaultedDocument>.Compile(filter, outerTableName: TABLE);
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

  private static string _statusIndex => _indexFor<DefaultedDocument>("Status", TABLE, PREFIX);
  private static string _ordinalIndex => _indexFor<DefaultedDocument>("Ordinal", TABLE, PREFIX);
  private static string _scoreIndex => _indexFor<DefaultedDocument>("Score", TABLE, PREFIX);
  private static string _gradeIndex => _indexFor<DefaultedDocument>("Grade", TABLE, PREFIX);

  private static async Task _assertAnsweredByAsync(string plan, string sql, string index) {
    await Assert.That(plan).Contains(index, StringComparison.Ordinal).Because($"{sql}\n{plan}");
    await Assert.That(plan).Contains("Index Cond", StringComparison.Ordinal).Because($"{sql}\n{plan}");
  }

  /// <summary>The filters on a defaulted member, each with the rows it must find and the index that must answer it.</summary>
  private static (Expression<Func<PerspectiveRow<DefaultedDocument>, bool>> Filter, string[] Rows, string Index) _case(string name) {
    var drafts = new List<string> { "Draft", "Nowhere" };
    var others = new List<string> { "Other" };
    var grades = new List<char> { 'D', 'X' };
    return name switch {
      "equality, the default" => (r => r.Data.Status == "Draft", ["absent", "draft"], _statusIndex),
      "equality, not the default" => (r => r.Data.Status == "Other", ["other"], _statusIndex),
      "contains, with the default" => (r => drafts.Contains(r.Data.Status), ["absent", "draft"], _statusIndex),
      "contains, without the default" => (r => others.Contains(r.Data.Status), ["other"], _statusIndex),
      "ordering the default satisfies" => (r => r.Data.Ordinal <= 5, ["absent", "draft", "other"], _ordinalIndex),
      "ordering the default does not satisfy" => (r => r.Data.Ordinal < 3, ["other"], _ordinalIndex),
      "value on the left" => (r => 3 > r.Data.Ordinal, ["other"], _ordinalIndex),
      "char equality, the default" => (r => r.Data.Grade == 'D', ["absent", "draft"], _gradeIndex),
      "char equality, not the default" => (r => r.Data.Grade == 'O', ["other"], _gradeIndex),
      "char contains, with the default" => (r => grades.Contains(r.Data.Grade), ["absent", "draft"], _gradeIndex),
      _ => (r => (r.Data.Score ?? 9999) > 1998, ["bulk-1999", "bulk-2000", "absent", "draft", "other"], _scoreIndex),
    };
  }

  [Test]
  [Arguments("equality, the default")]
  [Arguments("equality, not the default")]
  [Arguments("contains, with the default")]
  [Arguments("contains, without the default")]
  [Arguments("ordering the default satisfies")]
  [Arguments("ordering the default does not satisfy")]
  [Arguments("value on the left")]
  [Arguments("char equality, the default")]
  [Arguments("char equality, not the default")]
  [Arguments("char contains, with the default")]
  [Arguments("an explicit coalesce")]
  public async Task AFilterOnADefaultedMember_FindsTheAbsentKeysExactly_ThroughTheIndexAsync(string name) {
    var (filter, rows, index) = _case(name);

    var (found, sql, plan) = await _collectiveAsync(filter);

    await Assert.That(found).IsEquivalentTo(rows).Because($"{name}: {sql}");
    await _assertAnsweredByAsync(plan, sql, index);
  }

  /// <summary>
  /// A negated equality on a defaulted char reads an absent key as the default, through COALESCE of two characters, and
  /// so leaves the absent row out exactly when the default matches (#2986).
  /// </summary>
  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negated equality is the case under test.")]
  public async Task ANegatedEqualityOnADefaultedChar_ReadsTheAbsentKeyAsTheDefaultAsync() {
#pragma warning disable RCS1068 // the negation of an equality is the shape under test
    var (notDefault, sql, _) = await _collectiveAsync(r => !(r.Data.Grade == 'D'));
    var (notOther, otherSql, _) = await _collectiveAsync(r => !(r.Data.Grade == 'O'));
#pragma warning restore RCS1068

    await Assert.That(notDefault.Count).IsEqualTo(ROWS + 1).Because(sql);
    await Assert.That(notDefault).Contains("other").Because(sql);
    await Assert.That(notDefault).DoesNotContain("absent").Because($"an absent key reads as 'D': {sql}");
    await Assert.That(notOther.Count).IsEqualTo(ROWS + 2).Because(otherSql);
    await Assert.That(notOther).Contains("absent").Because($"an absent key reads as 'D', not 'O': {otherSql}");
  }

  [Test]
  public async Task ANullTestOnADefaultedMember_FindsNothingWithoutReadingTheTableAsync() {
    var (found, sql, plan) = await _collectiveAsync(r => r.Data.Status == null);

    await Assert.That(found).IsEmpty().Because(sql);
    await Assert.That(plan).DoesNotContain("Scan on", StringComparison.Ordinal)
      .Because($"a member with a declared default is never null, so nothing need be read: {sql}\n{plan}");
  }

  [Test]
  public async Task ACorrelationWithADefaultedSiblingMember_IsAnsweredByTheSiblingsIndexAsync() {
    var q = new SiblingQuery();

    var (found, sql, plan) = await _collectiveAsync(r => q.Of<SiblingDocument>().Any(s => s.Data.Ordinal == r.Data.Big));

    await Assert.That(found).IsEquivalentTo(["absent", "draft"])
      .Because($"a sibling row without the key reads as 5, and one sibling holds 150: {sql}");
    await _assertAnsweredByAsync(plan, sql, _indexFor<SiblingDocument>("Ordinal", SIBLING_TABLE, SIBLING_PREFIX));
  }
}
