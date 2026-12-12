// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Convergence snapshots (#3010): one database's integrity state as JSON lines, scrubbed of payloads and names. The export
/// runs the generator an operator runs (<c>scripts/integrity/convergence-snapshot-export.sql</c>, through
/// <c>Export-ConvergenceSnapshot.ps1</c>), so the harness proves the export it ships; the load fills a migrated store with
/// it, so a pair a deployed system holds can be run to its fixed point here.
/// </summary>
internal static class ConvergenceSnapshot {
  /// <summary>Whether a snapshot's manifest says it was anonymized.</summary>
  public static bool IsAnonymized(string snapshot) {
    using var manifest = JsonDocument.Parse(snapshot.AsSpan(0, snapshot.IndexOf('\n', StringComparison.Ordinal)).ToString());
    return manifest.RootElement.GetProperty("manifest").GetProperty("anonymized").GetBoolean();
  }

  /// <summary>The embedded generator's resource name.</summary>
  public const string GENERATOR_RESOURCE = "convergence-snapshot-export.sql";

  private static readonly Lazy<string> _generator = new(() => {
    using var stream = typeof(ConvergenceSnapshot).Assembly.GetManifestResourceStream(GENERATOR_RESOURCE)
      ?? throw new InvalidOperationException($"the embedded resource {GENERATOR_RESOURCE} is missing");
    using var reader = new StreamReader(stream);
    var script = reader.ReadToEnd();
    // The generator query alone, without psql's settings and \gexec, with psql's variables as parameters.
    var start = script.IndexOf("WITH spec AS (", StringComparison.Ordinal);
    var end = script.LastIndexOf("\\gexec", StringComparison.Ordinal);
    return script[start..end].Replace(":'spec'", "@spec", StringComparison.Ordinal).Replace(":'salt'", "@salt", StringComparison.Ordinal)
      .Replace(":'mode'", "@mode", StringComparison.Ordinal);
  });

  private static readonly Lazy<string> _spec = new(() => {
    using var stream = typeof(ConvergenceSnapshot).Assembly.GetManifestResourceStream(ConvergenceSnapshotSpec.RESOURCE)!;
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
  });

  /// <summary>
  /// Exports a store as the operator's script does: read-only, one JSON line per row, the manifest first. An anonymized
  /// export that meets values it cannot recompute under a remap throws, naming them (<see cref="PostgresException"/>).
  /// </summary>
  public static async Task<string> ExportAsync(TwoServiceStore store, string salt, SnapshotMode mode) {
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    await using var tx = await conn.BeginTransactionAsync();
    await using (var readOnly = conn.CreateCommand()) {
      readOnly.CommandText = "SET TRANSACTION READ ONLY";
      _ = await readOnly.ExecuteNonQueryAsync();
    }
    var statements = new List<string>();
    await using (var generate = conn.CreateCommand()) {
      generate.CommandText = _generator.Value;
      generate.Parameters.AddWithValue("spec", _spec.Value);
      generate.Parameters.AddWithValue(nameof(salt), salt);
      generate.Parameters.AddWithValue(nameof(mode), mode == SnapshotMode.Anonymized ? "anonymized" : "raw");
      await using var reader = await generate.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        statements.Add(reader.GetString(0));
      }
    }
    var lines = new StringBuilder();
    foreach (var statement in statements) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = statement;
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        lines.Append(reader.GetString(0)).Append('\n');
      }
    }
    await tx.RollbackAsync();
    return lines.ToString();
  }

  /// <summary>The service id a snapshot's manifest names.</summary>
  public static Guid ServiceIdOf(string snapshot) {
    using var manifest = JsonDocument.Parse(snapshot.AsSpan(0, snapshot.IndexOf('\n', StringComparison.Ordinal)).ToString());
    return manifest.RootElement.GetProperty("manifest").GetProperty("serviceId").GetGuid();
  }

  /// <summary>
  /// Loads a snapshot into a migrated store: every table the snapshot holds is emptied and refilled with its rows (only the
  /// exported settings are replaced), with triggers off, so the rows are exactly what the snapshot holds and nothing is
  /// folded twice; then every sequence is moved past the rows that use it.
  /// </summary>
  public static async Task LoadAsync(TwoServiceStore store, string snapshot) {
    var rows = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    foreach (var line in snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
      using var document = JsonDocument.Parse(line);
      if (!document.RootElement.TryGetProperty("table", out var table)) {
        continue;   // the manifest
      }
      var name = table.GetString()!;
      if (!rows.TryGetValue(name, out var list)) {
        list = [];
        rows[name] = list;
      }
      list.Add(document.RootElement.GetProperty("row").GetRawText());
    }
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    await using var tx = await conn.BeginTransactionAsync();
    await IntegrityServiceNode.ExecuteAsync(conn, "SET LOCAL session_replication_role = replica");
    foreach (var table in ConvergenceSnapshotSpec.Current.Tables) {
      var loaded = rows.TryGetValue(table.Name, out var list) ? list : [];
      if (table.Where is null) {
        await IntegrityServiceNode.ExecuteAsync(conn, $"DELETE FROM {table.Name}");
      } else {
        await IntegrityServiceNode.ExecuteAsync(conn, $"DELETE FROM {table.Name} WHERE {table.Where}");
      }
      if (loaded.Count > 0) {
        await IntegrityServiceNode.ExecuteAsync(conn,
          $"INSERT INTO {table.Name} SELECT * FROM jsonb_populate_recordset(NULL::{table.Name}, @rows::jsonb)",
          ("rows", "[" + string.Join(",", loaded) + "]"));
      }
    }
    await IntegrityServiceNode.ExecuteAsync(conn, """
      SELECT setval('wh_commit_seq', GREATEST(
        (SELECT COALESCE(max(commit_sequence), 0) FROM wh_event_store),
        (SELECT COALESCE(max(commit_sequence), 0) FROM wh_event_archive), 1))
      """);
    await IntegrityServiceNode.ExecuteAsync(conn, """
      DO $$
      DECLARE r RECORD;
      BEGIN
        FOR r IN
          SELECT c.table_name, c.column_name, pg_get_serial_sequence(quote_ident(c.table_name), c.column_name) AS seq
          FROM information_schema.columns c
          WHERE c.table_schema = current_schema() AND c.table_name LIKE 'wh\_%'
            AND pg_get_serial_sequence(quote_ident(c.table_name), c.column_name) IS NOT NULL
        LOOP
          EXECUTE format('SELECT setval(%L, GREATEST((SELECT COALESCE(max(%I), 0) FROM %I), 1))', r.seq, r.column_name, r.table_name);
        END LOOP;
      END $$
      """);
    await tx.CommitAsync();
    NpgsqlConnection.ClearPool(conn);
  }
}

/// <summary>What an export holds.</summary>
internal enum SnapshotMode {
  /// <summary>Ids, names and times remapped, payloads dropped, digests recomputed: a file that may be committed.</summary>
  Anonymized,

  /// <summary>The source's ids and times, names aliased, payloads dropped: local diagnosis only, never committed.</summary>
  Raw,
}
