// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable RCS1068, S1940 // the negations are the shapes under test

using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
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
/// That an inequality, or an equality under <c>!</c>, on a member that can read as NULL selects the rows the in-memory
/// replay selects (#3000), and that a positive equality is still answered by the member's index.
/// </summary>
/// <remarks>
/// <para>
/// C# compares a null by value: <c>null != "a"</c> and <c>null == null</c> are true. SQL compares a NULL as unknown, and a
/// row whose condition is unknown leaves the cohort, so <c>x &lt;&gt; @p</c>, <c>NOT (x = @p)</c> and <c>a = b</c> each
/// dropped rows the replay keeps. The compiler now writes those as two-valued comparisons, and leaves <c>x = @p</c>
/// alone, which is exact outside a negation and is the form an index answers.
/// </para>
/// <para>
/// Each filter runs through the compiler with Npgsql parameters, as the Entity Framework applier binds it, and the
/// stored rows are read back as the replay reads them: the document deserialized, an absent key taking the member's
/// initializer, the physical column and the row id set from their columns. The two must select the same rows.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("Shard5")]
public class CollectiveNegatedNullTests {
  // A fixed stamp: these tests compare which rows a filter selects, never when a row was written.
  private static readonly DateTime _rowStamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

  private const string TABLE = "wh_per_negated_null";
  private const string NOTE_INDEX = "idx_negated_null_note";
  private const string LETTER_INDEX = "idx_negated_null_letter";
  private const string SCORE_INDEX = "idx_negated_null_score";
  private const int ROWS = 2_000;

  private static readonly Guid _hitId = Guid.Parse("01938a4e-0000-7000-8000-000000003000");
  private static readonly JsonSerializerOptions _json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

  /// <summary>A model with nullable members, a defaulted one, a nullable char, a nullable physical column and a Guid.</summary>
  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  public sealed class NullableDocument {
    public string Label { get; init; } = "";
    public string? Note { get; init; }
    public string? Other { get; init; }
    public string Status { get; init; } = "Draft";
    public char? Letter { get; init; }
    public int? Score { get; init; }
    public Guid? Ref { get; init; }
  }

  static CollectiveNegatedNullTests() {
    // What the perspective runner's [ModuleInitializer] registers. The model is this class's own.
    PerspectiveMemberDefaultRegistry.Register(typeof(NullableDocument), nameof(NullableDocument.Status), "Draft");
    PerspectivePhysicalFieldRegistry.Register(typeof(NullableDocument), nameof(NullableDocument.Score), "score", FieldStorageMode.Split);
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("negated_null")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
    }.ConnectionString;

    // The bulk with every member set, Other equal to Note on even rows; "nulls" holding JSON nulls; "missing" written
    // before every member but Label existed; "hit" holding the compared values, Ref its own id; "half" with Note set and
    // Other null.
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var create = new NpgsqlCommand($$"""
      CREATE TABLE {{TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL, score integer NULL);
      INSERT INTO {{TABLE}} (id, data, scope, score)
      SELECT gen_random_uuid(),
             jsonb_build_object('Label', 'bulk-' || g, 'Note', 'note-' || g,
                                'Other', CASE WHEN g % 2 = 0 THEN 'note-' || g ELSE 'other-' || g END,
                                'Status', 'Active', 'Letter', chr(97 + g % 20), 'Ref', gen_random_uuid()::text),
             '{}'::jsonb, g
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, data, scope, score) VALUES
        (gen_random_uuid(), '{"Label": "nulls", "Note": null, "Other": null, "Letter": null, "Ref": null}', '{}', NULL),
        (gen_random_uuid(), '{"Label": "missing"}', '{}', NULL),
        (@hit, jsonb_build_object('Label', 'hit', 'Note', 'a', 'Other', 'a', 'Status', 'Draft', 'Letter', 'z',
                                  'Ref', @hit::text), '{}', 3),
        (gen_random_uuid(), '{"Label": "half", "Note": "a", "Other": null, "Status": "X", "Letter": "y"}', '{}', 4);
      CREATE INDEX {{NOTE_INDEX}} ON {{TABLE}} ((data ->> 'Note'));
      CREATE INDEX {{LETTER_INDEX}} ON {{TABLE}} (((data ->> 'Letter')::character(1)));
      CREATE INDEX {{SCORE_INDEX}} ON {{TABLE}} (score);
      ANALYZE {{TABLE}};
      """, db);
    create.Parameters.Add(new NpgsqlParameter("hit", _hitId));
    await create.ExecuteNonQueryAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  /// <summary>The plan of a statement with sequential scans off, one line per node.</summary>
  private static async Task<string> _planAsync(NpgsqlConnection db, string sql, IEnumerable<NpgsqlParameter> parameters) {
    await using (var off = new NpgsqlCommand("SET enable_seqscan = off", db)) {
      await off.ExecuteNonQueryAsync();
    }
    var lines = new List<string>();
    await using (var explain = new NpgsqlCommand($"EXPLAIN {sql}", db)) {
      foreach (var parameter in parameters) {
        explain.Parameters.Add(parameter);
      }
      await using var reader = await explain.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }
    await using (var reset = new NpgsqlCommand("RESET enable_seqscan", db)) {
      await reset.ExecuteNonQueryAsync();
    }
    return string.Join('\n', lines);
  }

  /// <summary>The labels the compiled filter selects, its SQL, its plan, and the labels the replay selects.</summary>
  private async Task<(HashSet<string> Found, HashSet<string> Replayed, string Sql, string Plan)> _runAsync(
      Expression<Func<PerspectiveRow<NullableDocument>, bool>> filter) {
    var where = CollectivePredicateSqlCompiler<NullableDocument>.Compile(filter, outerTableName: TABLE);
    var sql = $"SELECT data ->> 'Label' FROM {TABLE} WHERE {where.SqlFragment}";
    List<NpgsqlParameter> parameters() =>
      [.. where.Parameters.Select(p => new NpgsqlParameter(p.Key, p.Value ?? DBNull.Value))];

    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    var found = new HashSet<string>(StringComparer.Ordinal);
    await using (var select = new NpgsqlCommand(sql, db)) {
      foreach (var parameter in parameters()) {
        select.Parameters.Add(parameter);
      }
      await using var reader = await select.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        found.Add(reader.GetString(0));
      }
    }

    var replayed = new HashSet<string>(StringComparer.Ordinal);
    var matches = filter.Compile();
    await using (var all = new NpgsqlCommand($"SELECT id, data::text, score FROM {TABLE}", db)) {
      await using var reader = await all.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        var stored = JsonSerializer.Deserialize<NullableDocument>(reader.GetString(1), _json)!;
        var document = new NullableDocument {
          Label = stored.Label,
          Note = stored.Note,
          Other = stored.Other,
          Status = stored.Status,
          Letter = stored.Letter,
          Score = reader.IsDBNull(2) ? null : reader.GetInt32(2),
          Ref = stored.Ref,
        };
        var row = new PerspectiveRow<NullableDocument> {
          Id = reader.GetGuid(0),
          Data = document,
          Metadata = new PerspectiveMetadata(),
          Scope = new PerspectiveScope(),
          CreatedAt = _rowStamp,
          UpdatedAt = _rowStamp,
          Version = 1,
        };
        if (matches(row)) {
          replayed.Add(document.Label);
        }
      }
    }

    return (found, replayed, sql, await _planAsync(db, sql, parameters()));
  }

  /// <summary>Each filter, rows the replay must select, rows it must not, and the index a positive equality must use.</summary>
  private static (Expression<Func<PerspectiveRow<NullableDocument>, bool>> Filter, string[] In, string[] Out, string? Index) _case(
      string name) {
    var hit = _hitId;
    return name switch {
      "nullable ==" => (r => r.Data.Note == "a", ["hit", "half"], ["nulls", "missing"], NOTE_INDEX),
      "nullable !=" => (r => r.Data.Note != "a", ["nulls", "missing", "bulk-1"], ["hit", "half"], null),
      "nullable !(==)" => (r => !(r.Data.Note == "a"), ["nulls", "missing", "bulk-1"], ["hit", "half"], null),
      "nullable != null" => (r => r.Data.Note != null, ["hit", "half", "bulk-1"], ["nulls", "missing"], null),
      "defaulted !=" => (r => r.Data.Status != "Draft", ["half", "bulk-1"], ["hit", "nulls", "missing"], null),
      "defaulted !(==)" => (r => !(r.Data.Status == "X"), ["hit", "nulls", "missing", "bulk-1"], ["half"], null),
      "char ==" => (r => r.Data.Letter == 'z', ["hit"], ["nulls", "missing", "half"], LETTER_INDEX),
      "char !=" => (r => r.Data.Letter != 'z', ["nulls", "missing", "half"], ["hit"], null),
      "char !(==)" => (r => !(r.Data.Letter == 'z'), ["nulls", "missing", "half"], ["hit"], null),
      "physical ==" => (r => r.Data.Score == 3, ["hit"], ["nulls", "missing"], SCORE_INDEX),
      "physical !=" => (r => r.Data.Score != 3, ["nulls", "missing", "half"], ["hit"], null),
      "physical !(==)" => (r => !(r.Data.Score == 3), ["nulls", "missing", "half"], ["hit"], null),
      "row id !=" => (r => r.Id != hit, ["nulls", "missing", "half"], ["hit"], null),
      "row id !(==)" => (r => !(r.Id == hit), ["nulls", "missing", "half"], ["hit"], null),
      "members ==" => (r => r.Data.Note == r.Data.Other, ["hit", "nulls", "missing", "bulk-2"], ["half", "bulk-1"], null),
      "members !=" => (r => r.Data.Note != r.Data.Other, ["half", "bulk-1"], ["hit", "nulls", "missing", "bulk-2"], null),
      "members !(==)" => (r => !(r.Data.Note == r.Data.Other), ["half", "bulk-1"], ["hit", "nulls", "missing", "bulk-2"], null),
      "member != defaulted member" => (r => r.Data.Note != r.Data.Status, ["nulls", "missing", "hit", "half"], [], null),
      "member != row id" => (r => r.Data.Ref != r.Id, ["nulls", "missing", "half", "bulk-1"], ["hit"], null),
      _ => (r => !(r.Data.Note == "a" && r.Data.Score == 3), ["nulls", "missing", "half", "bulk-1"], ["hit"], null),
    };
  }

  [Test]
  [Arguments("nullable ==")]
  [Arguments("nullable !=")]
  [Arguments("nullable !(==)")]
  [Arguments("nullable != null")]
  [Arguments("defaulted !=")]
  [Arguments("defaulted !(==)")]
  [Arguments("char ==")]
  [Arguments("char !=")]
  [Arguments("char !(==)")]
  [Arguments("physical ==")]
  [Arguments("physical !=")]
  [Arguments("physical !(==)")]
  [Arguments("row id !=")]
  [Arguments("row id !(==)")]
  [Arguments("members ==")]
  [Arguments("members !=")]
  [Arguments("members !(==)")]
  [Arguments("member != defaulted member")]
  [Arguments("member != row id")]
  [Arguments("and under not")]
  public async Task AComparisonOnAMemberThatCanBeNull_SelectsTheReplaysRowsAsync(string name) {
    var (filter, included, excluded, index) = _case(name);

    var (found, replayed, sql, plan) = await _runAsync(filter);

    foreach (var label in included) {
      await Assert.That(replayed).Contains(label).Because($"{name}: the replay keeps {label}");
    }
    foreach (var label in excluded) {
      await Assert.That(replayed).DoesNotContain(label).Because($"{name}: the replay drops {label}");
    }
    await Assert.That(found).IsEquivalentTo(replayed).Because($"{name}: SQL and replay must agree: {sql}");
    if (index is not null) {
      await Assert.That(plan).Contains(index, StringComparison.Ordinal).Because($"{name}: {sql}\n{plan}");
      await Assert.That(plan).Contains("Index Cond", StringComparison.Ordinal).Because($"{name}: {sql}\n{plan}");
    }
  }

  /// <summary>
  /// What an index can answer, measured: a positive equality is answered by the member's btree, and no inequality is,
  /// in any of the forms that keep a null row: <c>&lt;&gt;</c> alone, <c>(x &lt;&gt; @p OR x IS NULL)</c>, or
  /// <c>IS DISTINCT FROM</c>. A btree has no operator for "not equal", so the null-safe form costs nothing an index ever
  /// gave; the compiler uses <c>(x &lt;&gt; @p OR x IS NULL)</c>, the form #2953 already writes for a defaulted member.
  /// </summary>
  [Test]
  public async Task OnlyAPositiveEquality_IsAnsweredByTheIndexAsync() {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    NpgsqlParameter[] value() => [new NpgsqlParameter("p", "a")];

    var equality = await _planAsync(db, $"SELECT 1 FROM {TABLE} WHERE data ->> 'Note' = @p", value());
    var bare = await _planAsync(db, $"SELECT 1 FROM {TABLE} WHERE data ->> 'Note' <> @p", value());
    var orNull = await _planAsync(db, $"SELECT 1 FROM {TABLE} WHERE (data ->> 'Note' <> @p OR data ->> 'Note' IS NULL)", value());
    var distinct = await _planAsync(db, $"SELECT 1 FROM {TABLE} WHERE data ->> 'Note' IS DISTINCT FROM @p", value());

    await Assert.That(equality).Contains("Index Cond", StringComparison.Ordinal).Because(equality);
    await Assert.That(bare).DoesNotContain("Index Cond", StringComparison.Ordinal).Because(bare);
    await Assert.That(orNull).DoesNotContain("Index Cond", StringComparison.Ordinal).Because(orNull);
    await Assert.That(distinct).DoesNotContain("Index Cond", StringComparison.Ordinal).Because(distinct);
  }
}
