// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>One table's state on one side: its row count, and a hash of its progress and of its churn.</summary>
/// <param name="Side">origin or consumer.</param>
/// <param name="Table">The table.</param>
/// <param name="Rows">Its rows.</param>
/// <param name="Progress">A hash of every row without its churn columns.</param>
/// <param name="Churn">A hash of the churn columns of every row.</param>
internal sealed record TableState(string Side, string Table, long Rows, string Progress, string Churn);

/// <summary>
/// A pair's state between two cycles (#3010), table by table on both sides, over the tables a snapshot holds
/// (<see cref="ConvergenceSnapshotSpec"/>). Progress is every row without its churn columns: an event stored, a position
/// filled, a placement made, a ledger row opened, healed or given up, the seal advanced. Churn is work that moves without
/// that: an ask's timestamp, an attempt counter, a walk's cursor. Heartbeat columns (a checkpoint received, an audit asked)
/// change every cycle by design and count as neither. A pair whose progress and churn both stand still is quiescent; one
/// whose churn keeps moving while its progress stands still is a loop without progress.
/// </summary>
internal sealed record PairState(IReadOnlyList<TableState> Tables) {
  /// <summary>The whole pair's progress, as one key: equal keys are the same state.</summary>
  public string ProgressKey => string.Join("|", Tables.Select(t => $"{t.Side}.{t.Table}:{t.Progress}"));

  /// <summary>The tables whose progress differs between two states.</summary>
  public IReadOnlyList<string> ProgressChangedSince(PairState before) => _changed(before, t => t.Progress);

  /// <summary>The tables whose churn differs between two states.</summary>
  public IReadOnlyList<string> ChurnChangedSince(PairState before) => _changed(before, t => t.Churn);

  private List<string> _changed(PairState before, Func<TableState, string> by) {
    var was = before.Tables.ToDictionary(t => (t.Side, t.Table));
    return [.. Tables
      .Where(t => !was.TryGetValue((t.Side, t.Table), out var w) || by(w) != by(t))
      .Select(t => $"{t.Side}.{t.Table}")];
  }

  /// <summary>Reads a pair's state.</summary>
  public static async Task<PairState> ReadAsync(ConvergencePair pair) {
    var tables = new List<TableState>();
    tables.AddRange(await _readSideAsync("origin", pair.Harness.Origin));
    tables.AddRange(await _readSideAsync("consumer", pair.Harness.Consumer));
    return new PairState(tables);
  }

  private static async Task<List<TableState>> _readSideAsync(string side, TwoServiceStore store) {
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    var present = await PresentTablesAsync(conn);
    var states = new List<TableState>();
    foreach (var table in ConvergenceSnapshotSpec.Current.Tables) {
      if (!table.Fingerprint || !present.Contains(table.Name)) {
        continue;
      }
      await using var cmd = conn.CreateCommand();
      // Rows hashed as documents, so a column added later is progress until the specification names it churn: a new column
      // that moves every cycle shows as a missing fixed point, never as silence.
      cmd.CommandText = table.ChurnTable
        ? $"""
          SELECT count(*), '', md5(COALESCE(string_agg(to_jsonb(t)::text, '|' ORDER BY to_jsonb(t)::text), ''))
          FROM {table.Name} t
          """
        : $"""
          SELECT count(*),
                 md5(COALESCE(string_agg((to_jsonb(t) - @beat)::text, '|' ORDER BY (to_jsonb(t) - @beat)::text), '')),
                 md5(COALESCE(string_agg(
                   (SELECT COALESCE(jsonb_object_agg(k, v), jsonb_build_object()) FROM jsonb_each(to_jsonb(t)) AS e(k, v) WHERE k = ANY(@churn))::text,
                   '|' ORDER BY (to_jsonb(t) - @beat)::text), ''))
          FROM {table.Name} t
          """;
      cmd.Parameters.AddWithValue("churn", table.Churn.ToArray());
      cmd.Parameters.AddWithValue("beat", table.Churn.Concat(table.Heartbeat).ToArray());
      await using var reader = await cmd.ExecuteReaderAsync();
      _ = await reader.ReadAsync();
      states.Add(new TableState(side, table.Name, reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
    }
    return states;
  }

  /// <summary>The <c>wh_</c> tables of the connection's schema.</summary>
  public static async Task<HashSet<string>> PresentTablesAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT tablename FROM pg_tables WHERE schemaname = current_schema() AND tablename LIKE 'wh\\_%'";
    var names = new HashSet<string>(StringComparer.Ordinal);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      names.Add(reader.GetString(0));
    }
    return names;
  }
}
