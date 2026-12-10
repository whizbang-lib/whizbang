// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The guard on the convergence snapshot's table specification (#3010), read against the migrated schema itself, never a
/// list typed from memory: every framework table is either exported or left out with a reason, every name the
/// specification holds exists, and every text or document column of an exported table says how it is scrubbed. A table or
/// column a later migration adds fails here until it is classified, so a snapshot can neither miss integrity state nor leak
/// a name.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#exporting-a-snapshot</docs>
[Category("Integration")]
[Category("Shard5")]
public class ConvergenceSnapshotSpecGuardTests : EFCoreTestBase {
  private static readonly string[] _textTypes = ["text", "varchar", "bpchar", "jsonb", "json", "_text", "_varchar"];

  [Test]
  public async Task EveryFrameworkTable_IsExportedOrLeftOutWithAReason_AndEveryNamedTableExistsAsync() {
    var spec = ConvergenceSnapshotSpec.Current;
    await using var conn = await _openAsync();
    var present = await PairState.PresentTablesAsync(conn);
    var exported = spec.Tables.Select(t => t.Name).ToList();
    var leftOut = spec.NotExported.SelectMany(g => g.Tables).ToList();
    var prefixes = spec.NotExported.SelectMany(g => g.Prefixes).ToList();

    var unclassified = present
      .Where(t => !exported.Contains(t) && !leftOut.Contains(t) && !prefixes.Any(p => t.StartsWith(p, StringComparison.Ordinal)))
      .Order(StringComparer.Ordinal).ToList();
    var missing = exported.Concat(leftOut).Where(t => !present.Contains(t)).Order(StringComparer.Ordinal).ToList();
    var twice = exported.Concat(leftOut).GroupBy(t => t).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

    await Assert.That(unclassified.Count).IsEqualTo(0)
      .Because("every wh_ table is exported or left out with a reason in scripts/integrity/convergence-snapshot-tables.json:\n" + string.Join(", ", unclassified));
    await Assert.That(missing.Count).IsEqualTo(0)
      .Because("the specification names only tables that exist:\n" + string.Join(", ", missing));
    await Assert.That(twice.Count).IsEqualTo(0)
      .Because("a table is classified once:\n" + string.Join(", ", twice));
    await Assert.That(spec.NotExported.All(g => g.Reason.Length > 20)).IsTrue().Because("every group left out says why");
  }

  [Test]
  public async Task EveryTextColumnOfAnExportedTable_SaysHowItIsScrubbed_AndNamesOnlyRealColumnsAsync() {
    var spec = ConvergenceSnapshotSpec.Current;
    await using var conn = await _openAsync();
    var columns = await _columnsAsync(conn);
    var problems = new List<string>();
    foreach (var table in spec.Tables) {
      if (!columns.TryGetValue(table.Name, out var mine)) {
        continue;   // the first test reports a table that does not exist
      }
      foreach (var (column, type) in mine) {
        if (_textTypes.Contains(type) && !table.Scrub.ContainsKey(column)) {
          problems.Add($"{table.Name}.{column} ({type}) has no scrub kind");
        }
      }
      foreach (var (column, kind) in table.Scrub) {
        if (!mine.ContainsKey(column)) {
          problems.Add($"{table.Name}.{column} is scrubbed but does not exist");
        }
        if (!spec.ScrubKinds.ContainsKey(kind)) {
          problems.Add($"{table.Name}.{column} names an unknown scrub kind '{kind}'");
        }
      }
      foreach (var column in table.Churn.Concat(table.Heartbeat)) {
        if (!mine.ContainsKey(column)) {
          problems.Add($"{table.Name}.{column} is churn or heartbeat but does not exist");
        }
      }
    }

    await Assert.That(problems.Count).IsEqualTo(0)
      .Because("a text column nobody classified could carry a name out of a deployed database:\n" + string.Join("\n", problems));
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<Dictionary<string, Dictionary<string, string>>> _columnsAsync(NpgsqlConnection conn) {
    var columns = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT table_name, column_name, udt_name FROM information_schema.columns
      WHERE table_schema = current_schema() AND table_name LIKE 'wh\_%'
      """;
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      var table = reader.GetString(0);
      if (!columns.TryGetValue(table, out var mine)) {
        mine = new Dictionary<string, string>(StringComparer.Ordinal);
        columns[table] = mine;
      }
      mine[reader.GetString(1)] = reader.GetString(2);
    }
    return columns;
  }
}
