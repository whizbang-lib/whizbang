// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
/// That a collective <c>Contains</c> over a list holding a null selects the rows the in-memory replay selects, through
/// the member's index (#2998).
/// </summary>
/// <remarks>
/// <para>
/// <c>wanted.Contains(r.Data.Note)</c> with a null in <c>wanted</c> is true in C# for a row whose member is null. The
/// compiler bound the null into the list, <c>IN (@p0, NULL)</c>, and SQL's <c>IN</c> never matches a NULL, so those rows
/// silently left the cohort; under <c>!</c> the NULL that <c>IN</c> yields for an unlisted value dropped rows the replay
/// keeps. The null is now taken out of the list and written as <c>OR &lt;read&gt; IS NULL</c>, which an index answers, and
/// only for a member that reads a NULL as null: one with a declared default never does (#2953). Under <c>!</c> the
/// membership is made false before it is negated, as an ordering is.
/// </para>
/// <para>
/// Each filter runs through the compiler with Npgsql parameters, as the Entity Framework applier binds it, and the
/// stored rows are read back as the replay reads them: the document deserialized, an absent key taking the member's
/// initializer, and the physical column set from its column. The two must select the same rows.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("Shard5")]
public class CollectiveContainsNullTests {
  // A fixed stamp: these tests compare which rows a filter selects, never when a row was written.
  private static readonly DateTime _rowStamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

  private const string TABLE = "wh_per_contains_null";
  private const string NOTE_INDEX = "idx_contains_null_note";
  private const string STATUS_INDEX = "idx_contains_null_status";
  private const string LETTER_INDEX = "idx_contains_null_letter";
  private const string SCORE_INDEX = "idx_contains_null_score";
  private const int ROWS = 2_000;

  private static readonly JsonSerializerOptions _json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

  /// <summary>A model with a nullable member, a defaulted one, a nullable char and a nullable physical column.</summary>
  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  public sealed class NullableDocument {
    public string Label { get; init; } = "";
    public string? Note { get; init; }
    public string Status { get; init; } = "Draft";
    public char? Letter { get; init; }
    public int? Score { get; init; }
  }

  static CollectiveContainsNullTests() {
    // What the perspective runner's [ModuleInitializer] registers. The model is this class's own.
    PerspectiveMemberDefaultRegistry.Register(typeof(NullableDocument), nameof(NullableDocument.Status), "Draft");
    PerspectivePhysicalFieldRegistry.Register(typeof(NullableDocument), nameof(NullableDocument.Score), "score", FieldStorageMode.Split);
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("contains_null")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
    }.ConnectionString;

    // The bulk with every member set; "nulls" holding JSON nulls; "missing" written before Note, Status and Letter
    // existed; "hit" holding the values the filters list. Score is a column, NULL for "nulls" and "missing".
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var create = new NpgsqlCommand($$"""
      CREATE TABLE {{TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL, score integer NULL);
      INSERT INTO {{TABLE}} (id, data, scope, score)
      SELECT gen_random_uuid(),
             jsonb_build_object('Label', 'bulk-' || g, 'Note', 'note-' || g, 'Status', 'Active',
                                'Letter', chr(97 + g % 20)),
             '{}'::jsonb, g
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, data, scope, score) VALUES
        (gen_random_uuid(), '{"Label": "nulls", "Note": null, "Letter": null}', '{}', NULL),
        (gen_random_uuid(), '{"Label": "missing"}', '{}', NULL),
        (gen_random_uuid(), '{"Label": "hit", "Note": "n", "Status": "Draft", "Letter": "z"}', '{}', 0);
      CREATE INDEX {{NOTE_INDEX}} ON {{TABLE}} ((data ->> 'Note'));
      CREATE INDEX {{STATUS_INDEX}} ON {{TABLE}} ((data ->> 'Status'));
      CREATE INDEX {{LETTER_INDEX}} ON {{TABLE}} (((data ->> 'Letter')::character(1)));
      CREATE INDEX {{SCORE_INDEX}} ON {{TABLE}} (score);
      ANALYZE {{TABLE}};
      """, db);
    await create.ExecuteNonQueryAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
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
    await using (var all = new NpgsqlCommand($"SELECT data::text, score FROM {TABLE}", db)) {
      await using var reader = await all.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        var stored = JsonSerializer.Deserialize<NullableDocument>(reader.GetString(0), _json)!;
        var document = new NullableDocument {
          Label = stored.Label,
          Note = stored.Note,
          Status = stored.Status,
          Letter = stored.Letter,
          Score = reader.IsDBNull(1) ? null : reader.GetInt32(1),
        };
        var row = new PerspectiveRow<NullableDocument> {
          Id = Guid.NewGuid(),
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
    return (found, replayed, sql, string.Join('\n', lines));
  }

  private static IEnumerable<string> _bulk => Enumerable.Range(1, ROWS).Select(g => "bulk-" + g);

  /// <summary>Each filter, the rows it must select, and the index that must answer it (none under a negation).</summary>
  private static (Expression<Func<PerspectiveRow<NullableDocument>, bool>> Filter, string[] Rows, string? Index) _case(string name) {
    var noteOrNull = new List<string?> { null, "n" };
    var onlyNull = new List<string?> { null };
    var noteOnly = new List<string?> { "n" };
    var draftOrNull = new List<string?> { null, "Draft" };
    var letterOrNull = new List<char?> { null, 'z' };
    var onlyNullLetter = new List<char?> { null };
    var scoreOrNull = new List<int?> { null, 0 };
    var onlyNullScore = new List<int?> { null };
    var none = new List<string?>();
#pragma warning disable RCS1068, S1940 // the negations are the shapes under test
    return name switch {
      "nullable, a null and a value" => (r => noteOrNull.Contains(r.Data.Note), ["nulls", "missing", "hit"], NOTE_INDEX),
      "nullable, only a null" => (r => onlyNull.Contains(r.Data.Note), ["nulls", "missing"], NOTE_INDEX),
      "nullable negated, a null and a value" => (r => !noteOrNull.Contains(r.Data.Note), [.. _bulk], null),
      "nullable negated, no null" => (r => !noteOnly.Contains(r.Data.Note), [.. _bulk, "nulls", "missing"], null),
      "nullable negated, an empty list" => (r => !none.Contains(r.Data.Note), [.. _bulk, "nulls", "missing", "hit"], null),
      "defaulted, a null and the default" => (r => draftOrNull.Contains(r.Data.Status), ["nulls", "missing", "hit"], STATUS_INDEX),
      "defaulted, only a null" => (r => onlyNull.Contains(r.Data.Status), [], null),
      "defaulted negated, only a null" => (r => !onlyNull.Contains(r.Data.Status), [.. _bulk, "nulls", "missing", "hit"], null),
      "defaulted negated, a null and the default" => (r => !draftOrNull.Contains(r.Data.Status), [.. _bulk], null),
      "char, a null and a value" => (r => letterOrNull.Contains(r.Data.Letter), ["nulls", "missing", "hit"], LETTER_INDEX),
      "char negated, only a null" => (r => !onlyNullLetter.Contains(r.Data.Letter), [.. _bulk, "hit"], null),
      "physical, a null and a value" => (r => scoreOrNull.Contains(r.Data.Score), ["nulls", "missing", "hit"], SCORE_INDEX),
      _ => (r => !onlyNullScore.Contains(r.Data.Score), [.. _bulk, "hit"], null),
    };
#pragma warning restore RCS1068, S1940
  }

  [Test]
  [Arguments("nullable, a null and a value")]
  [Arguments("nullable, only a null")]
  [Arguments("nullable negated, a null and a value")]
  [Arguments("nullable negated, no null")]
  [Arguments("nullable negated, an empty list")]
  [Arguments("defaulted, a null and the default")]
  [Arguments("defaulted, only a null")]
  [Arguments("defaulted negated, only a null")]
  [Arguments("defaulted negated, a null and the default")]
  [Arguments("char, a null and a value")]
  [Arguments("char negated, only a null")]
  [Arguments("physical, a null and a value")]
  [Arguments("physical negated, only a null")]
  public async Task AContainsOverAListHoldingANull_SelectsTheReplaysRows_ThroughTheIndexAsync(string name) {
    var (filter, rows, index) = _case(name);

    var (found, replayed, sql, plan) = await _runAsync(filter);

    await Assert.That(replayed).IsEquivalentTo(rows).Because($"{name}: the replay's own answer");
    await Assert.That(found).IsEquivalentTo(replayed).Because($"{name}: SQL and replay must agree: {sql}");
    if (index is not null) {
      await Assert.That(plan).Contains(index, StringComparison.Ordinal).Because($"{name}: {sql}\n{plan}");
      await Assert.That(plan).Contains("Index Cond", StringComparison.Ordinal).Because($"{name}: {sql}\n{plan}");
    }
  }
}
