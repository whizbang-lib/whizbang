// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>One table a convergence snapshot holds, as <c>scripts/integrity/convergence-snapshot-tables.json</c> names it.</summary>
/// <param name="Name">The table.</param>
/// <param name="Order">The columns the export orders its rows by.</param>
/// <param name="Fingerprint">Whether the table's rows are part of a pair's state (a run's fixed point compares it).</param>
/// <param name="Where">The rows exported, when not all of them.</param>
/// <param name="Scrub">How each text or document column is scrubbed on export, by column.</param>
/// <param name="Churn">The columns that change without progress: timestamps of asks, attempt counters, walk positions.</param>
/// <param name="ChurnTable">Whether every column of the table is churn (a cursor, a tally).</param>
/// <param name="Heartbeat">The columns that change every cycle by design (a checkpoint received, an audit asked): neither
/// progress nor churn.</param>
internal sealed record SnapshotTable(
    string Name, string Order, bool Fingerprint, string? Where, IReadOnlyDictionary<string, string> Scrub,
    IReadOnlyList<string> Churn, bool ChurnTable, IReadOnlyList<string> Heartbeat);

/// <summary>A group of tables a snapshot leaves out, and why.</summary>
internal sealed record SnapshotExclusion(string Reason, IReadOnlyList<string> Tables, IReadOnlyList<string> Prefixes);

/// <summary>
/// The convergence snapshot's table specification (#3010): the one list the export script, the loader and the state
/// fingerprint all read, so a table added to one is in all three. Embedded from
/// <c>scripts/integrity/convergence-snapshot-tables.json</c>.
/// </summary>
internal sealed record ConvergenceSnapshotSpec(
    int FormatVersion, IReadOnlyList<SnapshotTable> Tables, IReadOnlyList<SnapshotExclusion> NotExported,
    IReadOnlyDictionary<string, string> ScrubKinds) {
  /// <summary>The embedded resource's name.</summary>
  public const string RESOURCE = "convergence-snapshot-tables.json";

  private static readonly Lazy<ConvergenceSnapshotSpec> _current = new(() => {
    using var stream = typeof(ConvergenceSnapshotSpec).Assembly.GetManifestResourceStream(RESOURCE)
      ?? throw new InvalidOperationException($"the embedded resource {RESOURCE} is missing");
    using var document = JsonDocument.Parse(stream);
    return Parse(document.RootElement);
  });

  /// <summary>The specification this build carries.</summary>
  public static ConvergenceSnapshotSpec Current => _current.Value;

  /// <summary>Reads a specification.</summary>
  public static ConvergenceSnapshotSpec Parse(JsonElement root) {
    var tables = new List<SnapshotTable>();
    foreach (var t in root.GetProperty("tables").EnumerateArray()) {
      var scrub = new Dictionary<string, string>(StringComparer.Ordinal);
      if (t.TryGetProperty("scrub", out var s)) {
        foreach (var p in s.EnumerateObject()) {
          scrub[p.Name] = p.Value.GetString()!;
        }
      }
      tables.Add(new SnapshotTable(
        t.GetProperty("name").GetString()!,
        t.GetProperty("order").GetString()!,
        !t.TryGetProperty("fingerprint", out var f) || f.GetBoolean(),
        t.TryGetProperty("where", out var w) ? w.GetString() : null,
        scrub,
        t.TryGetProperty("churn", out var c) ? [.. c.EnumerateArray().Select(x => x.GetString()!)] : [],
        t.TryGetProperty("churnTable", out var ct) && ct.GetBoolean(),
        t.TryGetProperty("heartbeat", out var hb) ? [.. hb.EnumerateArray().Select(x => x.GetString()!)] : []));
    }
    var excluded = new List<SnapshotExclusion>();
    foreach (var g in root.GetProperty("notExported").EnumerateArray()) {
      excluded.Add(new SnapshotExclusion(
        g.GetProperty("reason").GetString()!,
        g.TryGetProperty("tables", out var ts) ? [.. ts.EnumerateArray().Select(x => x.GetString()!)] : [],
        g.TryGetProperty("prefixes", out var ps) ? [.. ps.EnumerateArray().Select(x => x.GetString()!)] : []));
    }
    var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var k in root.GetProperty("scrubKinds").EnumerateObject()) {
      kinds[k.Name] = k.Value.GetString()!;
    }
    return new ConvergenceSnapshotSpec(root.GetProperty("formatVersion").GetInt32(), tables, excluded, kinds);
  }
}
