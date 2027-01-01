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
/// A <c>char</c> member is stored as the one-character string it is, so a collective filter on it compares that string
/// (#2954). C# compares two chars as their code points, so the predicate carries the code point (<c>'x'</c> is 120), and
/// the compiler once bound that number's text, which no stored character ever equals. Run with Npgsql parameters, as the
/// Entity Framework applier binds the compiled clause.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("Shard5")]
public class CollectiveCharMemberTests {
  private const string TABLE = "wh_per_ef_char_member";

  [SuppressIndexAdvisory("test fixture; a char member has no index")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed", Justification = "The members are read by the expression trees under test.")]
  private sealed class CharModel {
    public string Label { get; init; } = "";
    public char Letter { get; init; }
    public char? MaybeLetter { get; init; }
  }

  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _databaseName = (await PerTestDatabaseFactory.CreateAsync("efcharmember")).Name;
    _connectionString = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _databaseName,
    }.ConnectionString;
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var create = new NpgsqlCommand($$"""
      CREATE TABLE {{TABLE}} (id uuid PRIMARY KEY, data jsonb NOT NULL, scope jsonb NOT NULL);
      INSERT INTO {{TABLE}} (id, data, scope) VALUES
        (gen_random_uuid(), '{"Label": "x", "Letter": "x", "MaybeLetter": "x"}', '{}'),
        (gen_random_uuid(), '{"Label": "y", "Letter": "y", "MaybeLetter": null}', '{}');
      """, db);
    await create.ExecuteNonQueryAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_databaseName);
    }
  }

  private async Task<List<string>> _findAsync(Expression<Func<PerspectiveRow<CharModel>, bool>> filter) {
    var where = CollectivePredicateSqlCompiler<CharModel>.Compile(filter, outerTableName: TABLE);
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var select = new NpgsqlCommand($"SELECT data ->> 'Label' FROM {TABLE} WHERE {where.SqlFragment}", db);
    foreach (var (name, value) in where.Parameters) {
      select.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
    }
    var found = new List<string>();
    await using var reader = await select.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      found.Add(reader.GetString(0));
    }
    return found;
  }

  [Test]
  public async Task Equality_OnACharMember_FindsTheStoredCharacterAsync() {
    await Assert.That(await _findAsync(r => r.Data.Letter == 'x')).IsEquivalentTo(["x"]);
  }

  [Test]
  public async Task Inequality_OnACharMember_ComparesTheStoredCharacterAsync() {
    await Assert.That(await _findAsync(r => r.Data.Letter != 'x')).IsEquivalentTo(["y"]);
  }

  [Test]
  public async Task Equality_OnANullableCharMember_FindsTheStoredCharacterAsync() {
    await Assert.That(await _findAsync(r => r.Data.MaybeLetter == 'x')).IsEquivalentTo(["x"]);
  }

  [Test]
  public async Task Contains_OnACharMember_FindsTheStoredCharactersAsync() {
    var wanted = new List<char> { 'x', 'z' };

    await Assert.That(await _findAsync(r => wanted.Contains(r.Data.Letter))).IsEquivalentTo(["x"]);
  }

  [Test]
  public async Task Correlation_OfTwoCharMembers_ComparesTheStoredCharactersAsync() {
    await Assert.That(await _findAsync(r => r.Data.Letter == r.Data.MaybeLetter)).IsEquivalentTo(["x"]);
  }
}
