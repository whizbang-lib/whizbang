// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text;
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
/// That a collective filter on an <c>[Indexed]</c> member is answered by the index the schema builds for it, for every
/// member type the collective predicate compiler handles (#2823).
/// </summary>
/// <remarks>
/// <para>
/// The collective index analyzer (WHIZ309) counts an ordered index on a member as backing a collective filter on it.
/// That holds only when the compiler compares the member through the expression the index is built over: an index over
/// <c>((data -&gt;&gt; 'Rank')::integer)</c> answers nothing a comparison of <c>data -&gt;&gt; 'Rank'</c> as text, or
/// of <c>(data -&gt;&gt; 'Rank')::numeric</c>, asks. The planner ignores it, the rows still come back, and the only
/// symptom is a sequential scan on every apply.
/// </para>
/// <para>
/// Nothing on either side is written out here. The indexes come from the generator's own discovery
/// (<see cref="JsonIndexDiscovery.From"/>) over this fixture's compiled model and are created with the statements the
/// schema runs (<see cref="JsonIndexSql.CreateStatements"/>); the filters go through the compiler both drivers share.
/// Sequential scans are off for each plan, so the planner takes the index whenever it can answer the predicate at all.
/// A strong id is covered by <see cref="StrongIdJsonIndexUsageTests"/>.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("Shard5")]
public class CollectiveJsonIndexUsageTests {
  private const string TABLE = "wh_per_collective_index";
  private const string PREFIX = "collective_index";
  private const string TARGET = "target";

  // Enough rows that a page of them is not the whole table; the plan does not depend on it, seqscan being off.
  private const int ROWS = 2_000;

  public enum Grade { Low = 0, Mid = 1, High = 2 }

  /// <summary>A perspective model with one member of every type the collective compiler compares, each indexed.</summary>
  [IndexAllFields]
  [SuppressIndexAdvisory("this fixture exists to show which index answers a collective filter")]
  public sealed class CollectiveIndexDocument {
    public string Title { get; init; } = "";
    public bool Flag { get; init; }
    public byte Tiny { get; init; }
    public short Small { get; init; }
    public ushort Unsigned16 { get; init; }
    public int Rank { get; init; }
    public uint Unsigned32 { get; init; }
    public long Big { get; init; }
    public decimal Money { get; init; }
    public float Flt { get; init; }
    public double Dbl { get; init; }
    public Grade Level { get; init; }
    public Guid Reference { get; init; }
    public DateTimeOffset Stamp { get; init; }
    public DateTime At { get; init; }
    public DateOnly Day { get; init; }
    public TimeOnly Clock { get; init; }
    public TimeSpan Span { get; init; }
    public int? Optional { get; init; }
    public char Initial { get; init; }
    public char? MaybeInitial { get; init; }
  }

  private static readonly Guid _targetReference = Guid.Parse("01938a4e-0000-7000-8000-000000002823");
  private static readonly DateTimeOffset _targetStamp = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly DateTime _targetAt = new(2030, 6, 1, 12, 0, 0, DateTimeKind.Utc);
  private static readonly DateOnly _targetDay = new(2030, 6, 1);
  private static readonly TimeOnly _targetClock = new(23, 59, 59);
  private static readonly TimeSpan _targetSpan = TimeSpan.FromDays(400);

  private string _databaseName = null!;
  private string _connectionString = null!;

  /// <summary>
  /// The indexes the generator declares for <see cref="CollectiveIndexDocument"/>, found by its own discovery over the
  /// model as this assembly compiled it.
  /// </summary>
  private static ImmutableArray<JsonIndexInfo> _declaredIndexes() {
    var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
    var compilation = CSharpCompilation.Create(
      "collective_index_probe",
      references: trusted.Select(path => MetadataReference.CreateFromFile(path)));
    var model = compilation.GetTypeByMetadataName(typeof(CollectiveIndexDocument).FullName!)!;
    return JsonIndexDiscovery.From(model);
  }

  /// <summary>The name the schema gives a key's ordered index.</summary>
  private static string _indexFor(string key) =>
    JsonIndexSql.OrderedIndex(_declaredIndexes().Single(i => i.JsonKey == key), TABLE, PREFIX)!.Value.Name;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("coll_index")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
      Timezone = "UTC",
    }.ConnectionString;

    var indexes = string.Join("\n", _declaredIndexes().SelectMany(i => JsonIndexSql.CreateStatements(i, TABLE, PREFIX)));

    // The bulk with small values and no Optional, and one target row holding the largest value of every member, each
    // in its stored form: a number as a JSON number, a temporal as its microsecond count, an enumeration as its number.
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
             jsonb_build_object(
               'Title', 'bulk-' || g, 'Flag', false, 'Tiny', g % 100, 'Small', g, 'Unsigned16', g, 'Rank', g,
               'Unsigned32', g, 'Big', g, 'Money', (g || '.25')::numeric, 'Flt', g + 0.25, 'Dbl', g + 0.5,
               'Level', g % 2, 'Reference', gen_random_uuid()::text, 'Stamp', g, 'At', g, 'Day', g, 'Clock', g,
               'Span', g, 'Optional', g, 'Initial', chr(97 + g % 20), 'MaybeInitial', chr(97 + g % 20)),
             '{}'::jsonb, '{}'::jsonb
      FROM generate_series(1, {{ROWS}}) g;
      INSERT INTO {{TABLE}} (id, created_at, updated_at, version, data, metadata, scope) VALUES
        (gen_random_uuid(), now(), now(), 1,
         jsonb_build_object(
           'Title', '{{TARGET}}', 'Flag', true, 'Tiny', 250, 'Small', 30000, 'Unsigned16', 60000, 'Rank', 1000000,
           'Unsigned32', 4000000000, 'Big', 10000000000, 'Money', 999999.75, 'Flt', 99999.5, 'Dbl', 999999.5,
           'Level', 2, 'Reference', '{{_targetReference}}',
           'Stamp', {{CanonicalTemporalFormat.ToEpochMicroseconds(_targetStamp)}},
           'At', {{CanonicalTemporalFormat.ToEpochMicroseconds(_targetAt)}},
           'Day', {{CanonicalTemporalFormat.ToEpochMicroseconds(_targetDay)}},
           'Clock', {{CanonicalTemporalFormat.ToMicrosecondsOfDay(_targetClock)}},
           'Span', {{CanonicalTemporalFormat.ToMicroseconds(_targetSpan)}},
           'Optional', NULL::int, 'Initial', 'z', 'MaybeInitial', NULL::text),
         '{}', '{}');
      {{indexes}}
      ANALYZE {{TABLE}};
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

  /// <summary>The plan of a statement with sequential scans off, one line per node.</summary>
  private static async Task<string> _planAsync(NpgsqlConnection connection, string sql, IEnumerable<NpgsqlParameter> parameters) {
    await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection)) {
      await off.ExecuteNonQueryAsync();
    }

    var lines = new List<string>();
    await using (var explain = new NpgsqlCommand($"EXPLAIN {sql}", connection)) {
      foreach (var parameter in parameters) {
        explain.Parameters.Add(parameter);
      }
      await using var reader = await explain.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        lines.Add(reader.GetString(0));
      }
    }

    await using (var reset = new NpgsqlCommand("RESET enable_seqscan", connection)) {
      await reset.ExecuteNonQueryAsync();
    }

    return string.Join('\n', lines);
  }

  /// <summary>Runs a filter through the collective predicate compiler both drivers share: the titles, the SQL and the plan.</summary>
  private async Task<(List<string> Found, string Sql, string Plan)> _collectiveAsync(
      Expression<Func<PerspectiveRow<CollectiveIndexDocument>, bool>> filter) {
    var where = CollectivePredicateSqlCompiler<CollectiveIndexDocument>.Compile(filter, outerTableName: TABLE);
    var sql = $"SELECT data ->> 'Title' FROM {TABLE} WHERE {where.SqlFragment}";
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

    return (found, sql, await _planAsync(db, sql, parameters()));
  }

  /// <summary>
  /// The filters a collective handler writes on one member: an equality and a Contains on the target's value, and for a
  /// member that orders, a range only the target's value is in. Each must find the target row alone.
  /// </summary>
  private static (string Key, (string Shape, Expression<Func<PerspectiveRow<CollectiveIndexDocument>, bool>> Filter)[] Filters)
    _casesFor(string type) {
    switch (type) {
      case "string": {
          var titles = new[] { TARGET };
          return ("Title", [("equality", r => r.Data.Title == TARGET), ("contains", r => titles.Contains(r.Data.Title))]);
        }
      case "bool": {
          var flags = new List<bool> { true };
#pragma warning disable S1125, RCS1033 // The comparison with true is the shape under test: an equality on a bool member.
          return ("Flag", [("equality", r => r.Data.Flag == true), ("contains", r => flags.Contains(r.Data.Flag))]);
#pragma warning restore S1125, RCS1033
        }
      case "byte": {
          var values = new List<byte> { 250 };
          return ("Tiny", [("equality", r => r.Data.Tiny == 250), ("contains", r => values.Contains(r.Data.Tiny)),
          ("ordering", r => r.Data.Tiny > 200)]);
        }
      case "short": {
          var values = new List<short> { 30000 };
          return ("Small", [("equality", r => r.Data.Small == 30000), ("contains", r => values.Contains(r.Data.Small)),
          ("ordering", r => r.Data.Small > 20000)]);
        }
      case "ushort": {
          var values = new List<ushort> { 60000 };
          return ("Unsigned16", [("equality", r => r.Data.Unsigned16 == 60000), ("contains", r => values.Contains(r.Data.Unsigned16)),
          ("ordering", r => r.Data.Unsigned16 > 50000)]);
        }
      case "int": {
          var values = new List<int> { 1000000 };
          return ("Rank", [("equality", r => r.Data.Rank == 1000000), ("contains", r => values.Contains(r.Data.Rank)),
          ("ordering", r => r.Data.Rank > 500000)]);
        }
      case "uint": {
          var values = new List<uint> { 4000000000 };
          return ("Unsigned32", [("equality", r => r.Data.Unsigned32 == 4000000000), ("contains", r => values.Contains(r.Data.Unsigned32)),
          ("ordering", r => r.Data.Unsigned32 > 3000000000)]);
        }
      case "long": {
          var values = new List<long> { 10000000000 };
          return ("Big", [("equality", r => r.Data.Big == 10000000000), ("contains", r => values.Contains(r.Data.Big)),
          ("ordering", r => r.Data.Big > 5000000000)]);
        }
      case "decimal": {
          var values = new List<decimal> { 999999.75m };
          return ("Money", [("equality", r => r.Data.Money == 999999.750m), ("contains", r => values.Contains(r.Data.Money)),
          ("ordering", r => r.Data.Money > 500000m)]);
        }
      case "float": {
          var values = new List<float> { 99999.5f };
          return ("Flt", [("equality", r => r.Data.Flt == 99999.5f), ("contains", r => values.Contains(r.Data.Flt)),
          ("ordering", r => r.Data.Flt > 50000f)]);
        }
      case "double": {
          var values = new List<double> { 999999.5d };
          return ("Dbl", [("equality", r => r.Data.Dbl == 999999.5d), ("contains", r => values.Contains(r.Data.Dbl)),
          ("ordering", r => r.Data.Dbl > 500000d)]);
        }
      case "enum": {
          var values = new List<Grade> { Grade.High };
          return ("Level", [("equality", r => r.Data.Level == Grade.High), ("contains", r => values.Contains(r.Data.Level)),
          ("ordering", r => r.Data.Level > Grade.Mid)]);
        }
      case "guid": {
          var reference = _targetReference;
          var values = new List<Guid> { reference };
          return ("Reference", [("equality", r => r.Data.Reference == reference), ("contains", r => values.Contains(r.Data.Reference))]);
        }
      case "datetimeoffset": {
          var stamp = _targetStamp;
          var bound = stamp.AddDays(-1);
          var values = new List<DateTimeOffset> { stamp };
          return ("Stamp", [("equality", r => r.Data.Stamp == stamp), ("contains", r => values.Contains(r.Data.Stamp)),
          ("ordering", r => r.Data.Stamp > bound)]);
        }
      case "datetime": {
          var at = _targetAt;
          var bound = at.AddDays(-1);
          var values = new List<DateTime> { at };
          return ("At", [("equality", r => r.Data.At == at), ("contains", r => values.Contains(r.Data.At)),
          ("ordering", r => r.Data.At > bound)]);
        }
      case "dateonly": {
          var day = _targetDay;
          var bound = day.AddDays(-1);
          var values = new List<DateOnly> { day };
          return ("Day", [("equality", r => r.Data.Day == day), ("contains", r => values.Contains(r.Data.Day)),
          ("ordering", r => r.Data.Day > bound)]);
        }
      case "timeonly": {
          var clock = _targetClock;
          var bound = clock.AddHours(-1);
          var values = new List<TimeOnly> { clock };
          return ("Clock", [("equality", r => r.Data.Clock == clock), ("contains", r => values.Contains(r.Data.Clock)),
          ("ordering", r => r.Data.Clock > bound)]);
        }
      case "timespan": {
          var span = _targetSpan;
          var bound = span.Subtract(TimeSpan.FromDays(1));
          var values = new List<TimeSpan> { span };
          return ("Span", [("equality", r => r.Data.Span == span), ("contains", r => values.Contains(r.Data.Span)),
          ("ordering", r => r.Data.Span > bound)]);
        }
      case "char": {
          // A char is stored as the one-character string it is (#2954) and compared through the character(1) cast
          // Entity Framework compares it by, which its index is built over (#2986).
          var values = new List<char> { 'z' };
          return ("Initial", [("equality", r => r.Data.Initial == 'z'), ("contains", r => values.Contains(r.Data.Initial))]);
        }
      case "nullable char": {
          return ("MaybeInitial", [("null test", r => r.Data.MaybeInitial == null)]);
        }
      default:
        return ("Optional", [("null test", r => r.Data.Optional == null)]);
    }
  }

  /// <summary>Every filter on a member of <paramref name="type"/> finds the target row alone, through the member's index.</summary>
  [Test]
  [Arguments("string")]
  [Arguments("bool")]
  [Arguments("byte")]
  [Arguments("short")]
  [Arguments("ushort")]
  [Arguments("int")]
  [Arguments("uint")]
  [Arguments("long")]
  [Arguments("decimal")]
  [Arguments("float")]
  [Arguments("double")]
  [Arguments("enum")]
  [Arguments("guid")]
  [Arguments("datetimeoffset")]
  [Arguments("datetime")]
  [Arguments("dateonly")]
  [Arguments("timeonly")]
  [Arguments("timespan")]
  [Arguments("nullable")]
  [Arguments("char")]
  [Arguments("nullable char")]
  public async Task ACollectiveFilter_IsAnsweredByTheMembersIndexAsync(string type) {
    var (key, filters) = _casesFor(type);

    foreach (var (shape, filter) in filters) {
      var (found, sql, plan) = await _collectiveAsync(filter);

      await Assert.That(found).IsEquivalentTo([TARGET]).Because($"a collective {shape} on a {type} member: {sql}");
      await Assert.That(plan).Contains(_indexFor(key), StringComparison.Ordinal)
        .Because($"a collective {shape} on an indexed {type} member must be answered by its index: {sql}\n{plan}");
      await Assert.That(plan).Contains("Index Cond", StringComparison.Ordinal)
        .Because($"the index must be read by the {shape}'s condition, not walked: {sql}\n{plan}");
    }
  }

  /// <summary>
  /// A negated filter on a char member, which no index answers, finds every other row: <c>!=</c> and <c>!(==)</c> on a
  /// char, and a null test negated on a <c>char?</c>. The bound value is cast to <c>character(1)</c> under a negation as
  /// well, so the comparison is between two characters, never between a character and text (#2986).
  /// </summary>
  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1940:Boolean checks should not be inverted", Justification = "The negated equality is the case under test.")]
  public async Task ANegatedCharFilter_FindsEveryOtherRowAsync() {
#pragma warning disable RCS1068 // the negation of an equality is the shape under test
    var (notEqual, sql, _) = await _collectiveAsync(r => r.Data.Initial != 'z');
    var (negated, negatedSql, _) = await _collectiveAsync(r => !(r.Data.Initial == 'z'));
    var (notNull, notNullSql, _) = await _collectiveAsync(r => !(r.Data.MaybeInitial == null));
#pragma warning restore RCS1068

    await Assert.That(notEqual.Count).IsEqualTo(ROWS).Because(sql);
    await Assert.That(notEqual).DoesNotContain(TARGET).Because(sql);
    await Assert.That(negated.Count).IsEqualTo(ROWS).Because(negatedSql);
    await Assert.That(negated).DoesNotContain(TARGET).Because(negatedSql);
    await Assert.That(notNull.Count).IsEqualTo(ROWS).Because(notNullSql);
    await Assert.That(notNull).DoesNotContain(TARGET).Because($"the target's char? is null: {notNullSql}");
  }

  /// <summary>
  /// A Guid member compared with a strong id, which converts to a Guid implicitly, binds the id's Guid and is answered by
  /// the member's index.
  /// </summary>
  [Test]
  public async Task ACollectiveEquality_OfAGuidMemberWithAStrongId_BindsTheIdsGuidAsync() {
    var id = TestOrderId.From(_targetReference);

    var (found, sql, plan) = await _collectiveAsync(r => r.Data.Reference == id);

    await Assert.That(found).IsEquivalentTo([TARGET]).Because(sql);
    await Assert.That(plan).Contains(_indexFor("Reference"), StringComparison.Ordinal).Because($"{sql}\n{plan}");
  }

  /// <summary>
  /// The guard between the analyzer and the compiler: for every index the collective index analyzer counts as backing a
  /// collective filter, the expression the compiler compares is the expression the index is built over, for an equality
  /// and, where the member orders, for an ordering. A new member type or a new cast that breaks the agreement fails here.
  /// </summary>
  [Test]
  public async Task EveryIndexTheAnalyzerCounts_IsOverTheExpressionTheCompilerComparesAsync() {
    var counted = _declaredIndexes().Where(JsonIndexSql.AnswersCollectiveFilter).ToList();
    var mismatches = new List<string>();

    foreach (var type in _memberTypes) {
      var (key, filters) = _casesFor(type);
      var index = counted.Single(i => i.PropertyName == key);
      var expected = _normalized(JsonIndexSql.Expression("data", index.JsonKey, index.Cast));
      foreach (var (shape, filter) in filters) {
        var where = CollectivePredicateSqlCompiler<CollectiveIndexDocument>.Compile(filter, outerTableName: TABLE);
        var compared = _normalized(where.ReferencedJsonPaths.Single().ColumnExpression);
        if (compared != expected) {
          mismatches.Add($"{type} {shape}: compares {compared}, index is over {expected}");
        }
      }
    }

    await Assert.That(mismatches).IsEmpty()
      .Because("an index the analyzer counts must be over the expression the compiler compares: " + string.Join("; ", mismatches));
  }

  private static readonly string[] _memberTypes = [
    "string", "bool", "byte", "short", "ushort", "int", "uint", "long", "decimal", "float", "double", "enum", "guid",
    "datetimeoffset", "datetime", "dateonly", "timeonly", "timespan", "nullable", "char", "nullable char",
  ];

  /// <summary>An expression with its whitespace and enclosing parentheses removed, so two spellings of one expression compare equal.</summary>
  private static string _normalized(string expression) {
    var text = new StringBuilder();
    foreach (var c in expression.Where(c => !char.IsWhiteSpace(c))) {
      text.Append(c);
    }
    var result = text.ToString();
    while (result.Length > 1 && result[0] == '(' && result[^1] == ')' && _enclosesAll(result)) {
      result = result[1..^1];
    }
    return result;
  }

  /// <summary>Whether the first parenthesis of <paramref name="text"/> closes at its last character.</summary>
  private static bool _enclosesAll(string text) {
    var depth = 0;
    for (var i = 0; i < text.Length; i++) {
      depth += text[i] switch { '(' => 1, ')' => -1, _ => 0 };
      if (depth == 0) {
        return i == text.Length - 1;
      }
    }
    return false;
  }
}
