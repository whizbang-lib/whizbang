// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The false-alarm detector (#3045): every CONFIRMED integrity gap the consumer's checkpoint receptor warns about is judged
/// against the two stores at the moment it is logged. A window the consumer holds completely (every event the origin wrote
/// in it, of the warned type and tenant, is held under the origin's id, archived, or excluded) is no gap, so its warning is
/// a false alarm and a liveness finding: the warning is what an operator acts on, and a false one sends repair after
/// events that are present. The judge reads rows only, never the engine's counts, so it cannot share the engine's mistake.
/// </summary>
internal static class ConvergenceGapAlarms {
  /// <summary>The checkpoint receptor's CONFIRMED gap warning (<c>LogGapConfirmed</c>).</summary>
  public const int CONFIRMED_GAP_EVENT_ID = 50;

  /// <summary>Judges every CONFIRMED gap warning the pair's engine logs, as it is logged.</summary>
  public static void Watch(ConvergencePair pair) =>
    pair.Logs.OnLogged = (entry, values) => {
      if (Judge(pair.Harness, entry, values) is { } alarm) {
        pair.FalseGapAlarms.Add(alarm);
      }
    };

  /// <summary>
  /// The false alarm a line is, or null: a CONFIRMED gap warning for a window the consumer holds completely.
  /// </summary>
  public static string? Judge(TwoServiceHarness h, ConvergenceLogEntry entry, IReadOnlyList<KeyValuePair<string, object?>> values) {
    if (entry.EventId != CONFIRMED_GAP_EVENT_ID || !entry.Category.EndsWith(nameof(IntegrityCheckpointReceptor), StringComparison.Ordinal)) {
      return null;
    }
    var named = values.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
    var type = (string)named["EventType"]!;
    var tenant = named["TenantScope"] as string ?? "";
    var from = Convert.ToInt64(named["FromCommitSequence"], CultureInfo.InvariantCulture);
    var to = Convert.ToInt64(named["ToCommitSequence"], CultureInfo.InvariantCulture);
    var written = _originWrote(h.Origin, type, tenant, from, to);
    var missing = written.Where(id => !_consumerHolds(h.Consumer, h.OriginId, id)).ToList();
    return missing.Count > 0
      ? null
      : $"cycle {entry.Cycle}: {entry.Message}, yet the consumer holds all {written.Count} event(s) the origin wrote in the window";
  }

  /// <summary>The events the origin wrote of the type and tenant in (from, to], live or archived, that it delivers at least
  /// once (an at-most-once event a consumer never received is not missing, #1499).</summary>
  private static List<Guid> _originWrote(TwoServiceStore origin, string type, string tenant, long from, long to) {
    using var conn = new NpgsqlConnection(origin.ConnectionString);
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT event_id FROM wh_event_store
      WHERE origin_service_id IS NULL AND event_type = @t AND COALESCE(scope ->> 't', '') = @tenant
        AND commit_sequence > @f AND commit_sequence <= @to AND COALESCE(flags, 0) & 32 = 0
      UNION
      SELECT event_id FROM wh_event_archive
      WHERE origin_service_id IS NULL AND event_type = @t AND COALESCE(scope ->> 't', '') = @tenant
        AND commit_sequence > @f AND commit_sequence <= @to AND COALESCE(flags, 0) & 32 = 0
      """;
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.AddWithValue(nameof(tenant), tenant);
    cmd.Parameters.AddWithValue("f", from);
    cmd.Parameters.AddWithValue(nameof(to), to);
    var ids = new List<Guid>();
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  /// <summary>Whether the consumer holds the origin's event under its id (stored or archived) or excluded it.</summary>
  private static bool _consumerHolds(TwoServiceStore consumer, Guid origin, Guid id) {
    using var conn = new NpgsqlConnection(consumer.ConnectionString);
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT EXISTS (SELECT 1 FROM wh_event_store WHERE event_id = @id AND origin_service_id = @o)
          OR EXISTS (SELECT 1 FROM wh_event_archive WHERE event_id = @id AND origin_service_id = @o)
          OR EXISTS (SELECT 1 FROM wh_integrity_exclusions WHERE event_id = @id AND origin_service_id = @o)
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue("o", origin);
    return (bool)cmd.ExecuteScalar()!;
  }
}
