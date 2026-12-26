// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// The two table functions a converted perspective scope's collections are read through (#3297, dotnet/efcore#40026):
/// one row per element, in the array's order, and none for a key that is absent or not an array.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1660_AConvertedPerspectiveScopeIsQueriedThroughItsTableFunctions.sql</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class ScopeTableFunctionsSqlTests : EFCoreTestBase {
  private async Task<List<string>> _rowsAsync(string sql) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    await using var reader = await command.ExecuteReaderAsync();
    var rows = new List<string>();
    while (await reader.ReadAsync()) {
      var fields = new string[reader.FieldCount];
      for (var i = 0; i < reader.FieldCount; i++) {
        fields[i] = reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
      }
      rows.Add(string.Join("|", fields));
    }
    return rows;
  }

  [Test]
  public async Task TheExtensionsFunction_ReturnsEachElementAsync() {
    var rows = await _rowsAsync("""
      SELECT k, v, ord FROM public.wh_scope_extensions(
        '{"t": "tenant-a", "ex": [{"k": "region", "v": "north"}, {"k": "empty", "v": null}, {"k": "tier", "v": "gold"}]}')
      """);

    await Assert.That(rows).IsEquivalentTo(["region|north|1", "empty|null|2", "tier|gold|3"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  [Arguments("""{"t": "tenant-a"}""")]
  [Arguments("""{"ex": null}""")]
  [Arguments("""{"ex": {"k": "region"}}""")]
  [Arguments("""{"ex": []}""")]
  public async Task TheExtensionsFunction_OfAScopeWithoutAnArray_ReturnsNoRowsAsync(string scope) {
    var rows = await _rowsAsync($"SELECT k FROM public.wh_scope_extensions('{scope}')");

    await Assert.That(rows).IsEmpty();
  }

  [Test]
  public async Task TheAllowedPrincipalsFunction_ReturnsEachElementAsync() {
    var rows = await _rowsAsync("""
      SELECT value, ord FROM public.wh_scope_allowed_principals('{"ap": ["user:alice", "group:sales"]}')
      """);

    await Assert.That(rows).IsEquivalentTo(["user:alice|1", "group:sales|2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  [Arguments("""{"t": "tenant-a"}""")]
  [Arguments("""{"ap": null}""")]
  [Arguments("""{"ap": "user:alice"}""")]
  public async Task TheAllowedPrincipalsFunction_OfAScopeWithoutAnArray_ReturnsNoRowsAsync(string scope) {
    var rows = await _rowsAsync($"SELECT value FROM public.wh_scope_allowed_principals('{scope}')");

    await Assert.That(rows).IsEmpty();
  }
}
