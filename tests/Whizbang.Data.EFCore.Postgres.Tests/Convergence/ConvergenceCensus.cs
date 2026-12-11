// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Why an event keeps a pair from sealing (#3010). Each is a shape the census recognizes from the two stores' rows alone,
/// independently of what the engine recorded about it, and each names the issue that describes it. The docs page
/// (resilience/integrity-convergence-harness) lists them with what each means for the seal.
/// </summary>
internal enum BlockerKind {
  /// <summary>The origin wrote the event; the consumer holds nothing for it.</summary>
  NeverReceived,

  /// <summary>The origin wrote the event; the consumer never received it and has archived its stream, so a redelivery is
  /// refused (#2993).</summary>
  MissingFromArchivedStream,

  /// <summary>The consumer holds the event under the origin's id without the origin's position.</summary>
  HeldWithoutPosition,

  /// <summary>The consumer holds the event under the origin's id at a position the origin did not write it at.</summary>
  PositionMismatch,

  /// <summary>The consumer holds the event under the id it derived for a composite's child before #2266, without the
  /// origin's position (#2962).</summary>
  LegacyChildUnplaced,

  /// <summary>As <see cref="LegacyChildUnplaced"/>, where the consumer also holds an event of the same composite that it has
  /// excluded from integrity, which the held set sent to the origin still names (#2991, part a).</summary>
  LegacyChildUnplacedBesideExcludedDuplicate,

  /// <summary>The consumer holds the event under its legacy child id at the origin's position, so every fold that hashes the
  /// id differs from the origin's at that position (#2991, part b).</summary>
  LegacyChildPlacedUnderItsLegacyId,

  /// <summary>The consumer holds an event of a stream the origin purged before it kept per-event positions (before
  /// migration 1175), and it is neither positioned nor placed by verification (#2979).</summary>
  PurgedBeforePositionsKeptUnplaced,

  /// <summary>The consumer holds an event of the origin that the origin never stored under that id or any id the census can
  /// relate it to (#2818).</summary>
  UnknownToOrigin,

  /// <summary>The census finds no difference above the seal, yet the seal stopped short of the origin's sealable head: the
  /// engine holds it for a reason the stores' rows do not show. Always a failure of the harness or of the engine.</summary>
  Unexplained,
}

/// <summary>One event the census found blocking, and what it knows about it.</summary>
/// <param name="Kind">The shape.</param>
/// <param name="EventId">The event as the consumer holds it, or as the origin wrote it when the consumer holds nothing.</param>
/// <param name="StreamId">Its stream.</param>
/// <param name="EventType">Its type.</param>
/// <param name="Position">The origin's position for it, when the census knows one.</param>
/// <param name="Detail">What the engine recorded about it: answers, placements, exclusions.</param>
internal sealed record CensusItem(BlockerKind Kind, Guid EventId, Guid StreamId, string EventType, long? Position, string Detail);

/// <summary>The census of a pair: its seal, how far it can seal, and every blocking event.</summary>
/// <param name="Seal">The consumer's seal for the origin.</param>
/// <param name="SealableHead">How far the origin's history can be sealed: the end of its closed epochs, or its head + 1
/// when it has closed none.</param>
/// <param name="OriginHead">The origin's highest position.</param>
/// <param name="Blockers">Every blocking event, lowest position first, unpositioned last.</param>
/// <param name="BelowSeal">Blocking events below the seal: a seal over a difference, which must never happen.</param>
/// <param name="Notes">What the census also saw: exclusions, placements, the ledger's open rows.</param>
internal sealed record PairCensus(
    long Seal, long SealableHead, long OriginHead, IReadOnlyList<CensusItem> Blockers, IReadOnlyList<CensusItem> BelowSeal,
    IReadOnlyList<string> Notes) {
  /// <summary>Whether the pair sealed to the origin's sealable head.</summary>
  public bool Sealed => Seal >= SealableHead;

  /// <summary>The first blocker: the lowest positioned one, else the commonest unpositioned kind.</summary>
  public BlockerKind? FirstBlocker =>
    Blockers.FirstOrDefault(b => b.Position is not null)?.Kind
    ?? Blockers.GroupBy(b => b.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => (BlockerKind?)g.Key).FirstOrDefault();
}

/// <summary>
/// The census (#3010): an oracle over the two stores' rows that does not trust the engine's own bookkeeping. It lists every
/// event the origin wrote (live, archived, or purged with its position kept) and every event the consumer holds from the
/// origin, matches them by id, by legacy composite-child identity and by purge, and classifies what does not match above
/// the seal (<see cref="BlockerKind"/>). Below the seal it must find nothing: anything there is a seal over a difference.
/// </summary>
internal static class ConvergenceCensus {
  private static readonly Guid _ownLane = Guid.Empty;

  private sealed record OriginEvent(Guid Id, Guid Stream, string Type, long Position, string Where);

  private sealed record HeldEvent(Guid Id, Guid Stream, string Type, long? Position, DateTimeOffset CreatedAt);

  /// <summary>Takes the census of a pair.</summary>
  public static async Task<PairCensus> TakeAsync(ConvergencePair pair) {
    var h = pair.Harness;
    var consumed = pair.ConsumedTypes.Select(VersionFree).ToHashSet(StringComparer.Ordinal);
    await using var origin = await IntegrityServiceNode.OpenAsync(h.Origin);
    await using var consumer = await IntegrityServiceNode.OpenAsync(h.Consumer);

    var written = (await _originEventsAsync(origin)).Where(e => consumed.Contains(VersionFree(e.Type))).ToList();
    // A purge is known by its marker or, for a purge before markers were kept, by its audit record.
    var purgedStreams = await _guidsAsync(origin, """
      SELECT stream_id FROM wh_stream_purge_markers
      UNION SELECT s FROM wh_stream_purge_audit a CROSS JOIN LATERAL unnest(a.stream_ids) AS u(s)
      """);
    var (closedThrough, width) = await _frontierAsync(origin, h.OriginId);
    var originHead = written.Count == 0 ? 0 : written.Max(e => e.Position);
    // The end of the origin's closed epochs; with none closed, its head: a pair with no closed epoch has sealed nothing.
    var sealable = closedThrough is long closed && closed >= 0 && width is long epochWidth ? (closed + 1) * epochWidth : originHead + 1;

    var held = await _heldAsync(consumer, h.OriginId);
    var seal = await h.SealAsync();
    var archived = await _guidsAsync(consumer, "SELECT stream_id FROM wh_stream_lifecycle WHERE state = 'Archived'");
    var excluded = await _mapAsync(consumer,
      "SELECT event_id, format('excluded (origin state %s)', origin_state) FROM wh_integrity_exclusions WHERE origin_service_id = @o", h.OriginId);
    var unknown = await _mapAsync(consumer,
      "SELECT event_id, format('answered unknown %s time(s)', answers) FROM wh_origin_position_unknown WHERE origin_service_id = @o", h.OriginId);
    var placed = await _mapAsync(consumer,
      "SELECT event_id, format('placed by verification in epoch %s', epoch_id) FROM wh_verified_placements WHERE origin_service_id = @o",
      h.OriginId, requires: "wh_verified_placements");
    // #2991: the origin's id each placed composite child is folded under; a store before migration 1192 records none.
    var foldedAs = await _mapAsync(consumer,
      "SELECT event_id, origin_event_id::text FROM wh_placed_child_origin_ids WHERE origin_service_id = @o",
      h.OriginId, requires: "wh_placed_child_origin_ids");
    var placementAsks = await _placementAsksAsync(consumer, h.OriginId);

    var writtenById = written.ToDictionary(e => e.Id);
    // #3044: a prefix cut archives a received event without its origin and its origin position (wh_truncate_stream_prefix
    // keeps neither, before 460 and since): the event the origin wrote is held all the same, in this side's archive, at
    // the position its identity has at the origin. The whole-stream archive keeps both, and is matched by origin above.
    var archivedWithoutOrigin = await _guidsAsync(consumer, "SELECT event_id FROM wh_event_archive WHERE origin_service_id IS NULL");
    var heldIds = held.Select(e => e.Id).ToHashSet();
    held.AddRange(written
      .Where(o => archivedWithoutOrigin.Contains(o.Id) && !heldIds.Contains(o.Id))
      .Select(o => new HeldEvent(o.Id, o.Stream, o.Type, o.Position, DateTimeOffset.MinValue)));
    var heldById = held.ToDictionary(e => e.Id);
    var legacyCopyOf = _legacyCopies(written, held, writtenById, excluded);
    var blockers = new List<CensusItem>();

    foreach (var o in written) {
      // #3045: an event this side excluded from integrity is counted by neither rule, so neither whether it is held nor
      // where decides anything (#2588): the fill never asks its position, and no fold compares it.
      if (excluded.ContainsKey(o.Id)) {
        continue;
      }
      if (heldById.TryGetValue(o.Id, out var c)) {
        if (c.Position == o.Position) {
          continue;
        }
        var kind = c.Position is null ? BlockerKind.HeldWithoutPosition : BlockerKind.PositionMismatch;
        blockers.Add(new CensusItem(kind, o.Id, o.Stream, o.Type, o.Position,
          _detail(o.Id, unknown, excluded, placed, $"held at {_pos(c.Position)}, origin wrote it at {o.Position} ({o.Where})")));
        continue;
      }
      if (legacyCopyOf.TryGetValue(o.Id, out var legacy)) {
        blockers.Add(_legacyItem(o, legacy, held, excluded, unknown, foldedAs));
        continue;
      }
      blockers.Add(new CensusItem(
        archived.Contains(o.Stream) ? BlockerKind.MissingFromArchivedStream : BlockerKind.NeverReceived,
        o.Id, o.Stream, o.Type, o.Position, $"origin wrote it at {o.Position} ({o.Where})"));
    }

    var legacyHeld = legacyCopyOf.Values.Select(l => l.Id).ToHashSet();
    foreach (var c in held) {
      if (writtenById.ContainsKey(c.Id) || legacyHeld.Contains(c.Id) || excluded.ContainsKey(c.Id)
          || !consumed.Contains(VersionFree(c.Type))) {
        continue;
      }
      if (purgedStreams.Contains(c.Stream)) {
        // Held at the origin's position, or placed by verification: the origin's sealed epochs still count it, by the
        // digest its purge carried.
        if (c.Position is not null || placed.ContainsKey(c.Id)) {
          continue;
        }
        blockers.Add(new CensusItem(BlockerKind.PurgedBeforePositionsKeptUnplaced, c.Id, c.Stream, c.Type, null,
          _detail(c.Id, unknown, excluded, placed, "the origin purged its stream before it kept positions") + _asked(c.Id, placementAsks)));
        continue;
      }
      blockers.Add(new CensusItem(BlockerKind.UnknownToOrigin, c.Id, c.Stream, c.Type, c.Position,
        _detail(c.Id, unknown, excluded, placed, "the origin holds no copy")));
    }

    var ordered = blockers.OrderBy(b => b.Position is null).ThenBy(b => b.Position).ThenBy(b => b.EventId).ToList();
    var below = ordered.Where(b => b.Position is long p && p < seal).ToList();
    var above = ordered.Except(below).ToList();
    if (above.Count == 0 && seal < sealable) {
      above.Add(new CensusItem(BlockerKind.Unexplained, Guid.Empty, Guid.Empty, "", seal,
        $"the stores show no difference above {seal}, yet the seal stopped short of {sealable}"));
    }
    var notes = new List<string> {
      $"origin events of the consumed types: {written.Count} ({_byWhere(written)}); consumer holds {held.Count} from the origin",
      $"origin frontier: closed through epoch {_pos(closedThrough)}, width {_pos(width)}",
      $"exclusions: {excluded.Count}; verified placements: {placed.Count}; answered unknown: {unknown.Count}; consumer streams archived: {archived.Count}",
    };
    notes.AddRange(await _ledgerAsync(consumer, h.OriginId));
    return new PairCensus(seal, sealable, originHead, above, below, notes);
  }

  /// <summary>
  /// #3044: the events the origin wrote, of the types the consumer consumes, that the consumer's deduplication remembers
  /// while the consumer holds nothing of them: not stored, not archived, not in its inbox, not dead-lettered, not excluded.
  /// Every redelivery and repair of such an event is a duplicate to a store that trusts deduplication, so the engine must
  /// never leave one; the events a scenario damaged from outside the engine (<see cref="ConvergencePair.ExternalDamage"/>)
  /// are left out.
  /// </summary>
  public static async Task<IReadOnlyList<Guid>> RememberedButNotHeldAsync(ConvergencePair pair) {
    var h = pair.Harness;
    var consumed = pair.ConsumedTypes.Select(VersionFree).ToHashSet(StringComparer.Ordinal);
    await using var origin = await IntegrityServiceNode.OpenAsync(h.Origin);
    await using var consumer = await IntegrityServiceNode.OpenAsync(h.Consumer);
    var written = (await _originEventsAsync(origin)).Where(e => consumed.Contains(VersionFree(e.Type))).Select(e => e.Id).ToArray();
    var found = new List<Guid>();
    await using var cmd = consumer.CreateCommand();
    cmd.CommandText = """
      SELECT d.message_id FROM wh_message_deduplication d
      WHERE d.message_id = ANY(@ids)
        AND NOT EXISTS (SELECT 1 FROM wh_event_store e WHERE e.event_id = d.message_id)
        AND NOT EXISTS (SELECT 1 FROM wh_event_archive a WHERE a.event_id = d.message_id)
        AND NOT EXISTS (SELECT 1 FROM wh_inbox i WHERE i.message_id = d.message_id)
        AND NOT EXISTS (SELECT 1 FROM wh_dead_letters dl WHERE dl.source_id = d.message_id)
        AND NOT EXISTS (SELECT 1 FROM wh_integrity_exclusions x WHERE x.event_id = d.message_id)
      ORDER BY d.message_id
      """;
    cmd.Parameters.AddWithValue("ids", written);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      if (!pair.ExternalDamage.Contains(reader.GetGuid(0))) {
        found.Add(reader.GetGuid(0));
      }
    }
    return found;
  }

  /// <summary>A type name without its version, culture and key: the type and its assembly, as both sides compare it.</summary>
  public static string VersionFree(string type) {
    var parts = type.Split(',');
    return parts.Length >= 2 ? parts[0].Trim() + ", " + parts[1].Trim() : type.Trim();
  }

  /// <summary>The first 80 bits of an id, which a composite's children share with the composite (#2266, #2962).</summary>
  public static string Prefix80(Guid id) => id.ToString("N")[..20];

  /// <summary>
  /// Pairs each origin event the consumer does not hold by id with the consumer's event that holds it under a legacy
  /// composite-child id: the same 80-bit prefix, the same version-free type, and the same ordinal rank within the prefix
  /// among the events not already matched by id. An event the consumer excluded is a duplicate it settled, not a copy.
  /// </summary>
  private static Dictionary<Guid, HeldEvent> _legacyCopies(
      List<OriginEvent> written, List<HeldEvent> held, Dictionary<Guid, OriginEvent> writtenById, Dictionary<Guid, string> excluded) {
    var copies = new Dictionary<Guid, HeldEvent>();
    var heldIds = held.Select(e => e.Id).ToHashSet();
    var unmatchedOrigin = written.Where(o => !heldIds.Contains(o.Id))
      .GroupBy(o => (Prefix80(o.Id), VersionFree(o.Type))).ToDictionary(g => g.Key, g => g.OrderBy(o => o.Id).ToList());
    foreach (var group in held.Where(c => !writtenById.ContainsKey(c.Id) && !excluded.ContainsKey(c.Id)).GroupBy(c => (Prefix80(c.Id), VersionFree(c.Type)))) {
      if (!unmatchedOrigin.TryGetValue(group.Key, out var origins)) {
        continue;
      }
      var mine = group.OrderBy(c => c.Id).ToList();
      for (var k = 0; k < Math.Min(mine.Count, origins.Count); k++) {
        copies[origins[k].Id] = mine[k];
      }
    }
    return copies;
  }

  private static CensusItem _legacyItem(
      OriginEvent o, HeldEvent legacy, List<HeldEvent> held, Dictionary<Guid, string> excluded, Dictionary<Guid, string> unknown,
      Dictionary<Guid, string> foldedAs) {
    if (legacy.Position == o.Position) {
      // #2991 folds a placed child's windows under the origin's id; the stored stream digest still folds the id it is held
      // under (#3035), so the difference remains, and the report names which part of it is left.
      return new CensusItem(BlockerKind.LegacyChildPlacedUnderItsLegacyId, legacy.Id, o.Stream, o.Type, o.Position,
        foldedAs.TryGetValue(legacy.Id, out var origin) && origin == o.Id.ToString()
          ? $"held as {legacy.Id} at the origin's position {o.Position}, its windows folded under the origin's {o.Id} (#2991); "
            + $"the stored stream digest still folds {legacy.Id} (#3035)"
          : $"held as {legacy.Id} at the origin's position {o.Position}; the origin folds {o.Id} there");
    }
    var prefix = Prefix80(legacy.Id);
    var excludedSiblings = held.Count(c => c.Id != legacy.Id && Prefix80(c.Id) == prefix && excluded.ContainsKey(c.Id));
    var answers = unknown.TryGetValue(legacy.Id, out var u) ? u : "never answered";
    return excludedSiblings > 0
      ? new CensusItem(BlockerKind.LegacyChildUnplacedBesideExcludedDuplicate, legacy.Id, o.Stream, o.Type, o.Position,
        $"held as {legacy.Id} without a position ({answers}); {excludedSiblings} excluded event(s) share its composite's prefix")
      : new CensusItem(BlockerKind.LegacyChildUnplaced, legacy.Id, o.Stream, o.Type, o.Position,
        $"held as {legacy.Id} at {_pos(legacy.Position)} ({answers}); the origin wrote it as {o.Id} at {o.Position}");
  }

  private static string _detail(Guid id, Dictionary<Guid, string> unknown, Dictionary<Guid, string> excluded,
      Dictionary<Guid, string> placed, string what) {
    var parts = new List<string> { what };
    foreach (var map in new[] { unknown, excluded, placed }) {
      if (map.TryGetValue(id, out var note)) {
        parts.Add(note);
      }
    }
    return string.Join("; ", parts);
  }

  private static string _asked(Guid id, List<(Guid[] Events, string Outcome)> asks) {
    var mine = asks.Where(a => a.Events.Contains(id)).Select(a => a.Outcome).ToList();
    return mine.Count == 0 ? "; no verification asked" : "; verification: " + string.Join(", ", mine);
  }

  private static string _pos(long? position) => position?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none";

  private static string _byWhere(List<OriginEvent> written) =>
    string.Join(", ", written.GroupBy(e => e.Where).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));

  private static async Task<List<OriginEvent>> _originEventsAsync(NpgsqlConnection conn) {
    var present = await PairState.PresentTablesAsync(conn);
    var parts = new List<string> {
      "SELECT event_id, stream_id, event_type::text, commit_sequence, 'live' AS w, 1 AS rank FROM wh_event_store WHERE origin_service_id IS NULL AND commit_sequence IS NOT NULL",
      "SELECT event_id, stream_id, event_type::text, commit_sequence, 'archived', 2 FROM wh_event_archive WHERE origin_service_id IS NULL AND commit_sequence IS NOT NULL",
      "SELECT event_id, stream_id, event_type, commit_sequence, 'archived (object)', 3 FROM wh_archived_event_positions",
    };
    if (present.Contains("wh_purged_event_positions")) {
      parts.Add("SELECT event_id, stream_id, event_type, commit_sequence, 'purged, position kept', 4 FROM wh_purged_event_positions");
    }
    var sql = $"""
      SELECT DISTINCT ON (event_id) event_id, stream_id, event_type, commit_sequence, w
      FROM ({string.Join(" UNION ALL ", parts)}) x
      ORDER BY event_id, rank
      """;
    var rows = new List<OriginEvent>();
    await using var cmd = conn.CreateCommand();
#pragma warning disable S2077 // the statement joins constant fragments only; nothing in it comes from input
    cmd.CommandText = sql;
#pragma warning restore S2077
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(new OriginEvent(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4)));
    }
    return [.. rows.OrderBy(r => r.Position)];
  }

  private static async Task<List<HeldEvent>> _heldAsync(NpgsqlConnection conn, Guid origin) {
    var rows = new List<HeldEvent>();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT DISTINCT ON (event_id) event_id, stream_id, event_type, origin_commit_sequence, created_at
      FROM (
        SELECT event_id, stream_id, event_type::text, origin_commit_sequence, created_at, 1 AS rank
        FROM wh_event_store WHERE origin_service_id = @o
        UNION ALL
        SELECT event_id, stream_id, event_type::text, origin_commit_sequence, created_at, 2
        FROM wh_event_archive WHERE origin_service_id = @o
      ) x
      ORDER BY event_id, rank
      """;
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(new HeldEvent(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetFieldValue<DateTimeOffset>(4)));
    }
    return rows;
  }

  private static async Task<(long? ClosedThrough, long? Width)> _frontierAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT max(closed_through_epoch), max(epoch_width) FROM wh_digest_epoch_frontiers WHERE origin_service_id IN (@own, @o)
      """;
    cmd.Parameters.AddWithValue("own", _ownLane);
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
  }

  private static async Task<HashSet<Guid>> _guidsAsync(NpgsqlConnection conn, string sql) {
    var set = new HashSet<Guid>();
    await using var cmd = conn.CreateCommand();
#pragma warning disable S2077 // the statement joins constant fragments only; nothing in it comes from input
    cmd.CommandText = sql;
#pragma warning restore S2077
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      set.Add(reader.GetGuid(0));
    }
    return set;
  }

  private static async Task<Dictionary<Guid, string>> _mapAsync(NpgsqlConnection conn, string sql, Guid origin, string? requires = null) {
    var map = new Dictionary<Guid, string>();
    if (requires is not null && !(await PairState.PresentTablesAsync(conn)).Contains(requires)) {
      return map;
    }
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      map[reader.GetGuid(0)] = reader.GetString(1);
    }
    return map;
  }

  private static async Task<List<(Guid[] Events, string Outcome)>> _placementAsksAsync(NpgsqlConnection conn, Guid origin) {
    var asks = new List<(Guid[], string)>();
    if (!(await PairState.PresentTablesAsync(conn)).Contains("wh_verified_placement_asks")) {
      return asks;
    }
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT event_ids, format('epoch %s %s%s', epoch_id, outcome, COALESCE(' (' || outcome_reason || ')', ''))
      FROM wh_verified_placement_asks WHERE origin_service_id = @o
      """;
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      asks.Add((reader.GetFieldValue<Guid[]>(0), reader.GetString(1)));
    }
    return asks;
  }

  private static async Task<List<string>> _ledgerAsync(NpgsqlConnection conn, Guid origin) {
    var lines = new List<string>();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT format('ledger: %s %s window [%s, %s) %s%s%s attempts %s re-arms %s',
               CASE WHEN stream_id = '00000000-0000-0000-0000-000000000000' THEN 'type lane' ELSE 'stream ' || stream_id END,
               event_type, COALESCE(window_from::text, '-'), COALESCE(window_until::text, '-'),
               CASE WHEN is_deficit THEN 'deficit ' || COALESCE(deficit_events::text, '?') ELSE 'mismatch' END,
               CASE WHEN unhealable_at IS NOT NULL THEN ', unhealable' ELSE '' END,
               CASE WHEN exhausted_at IS NOT NULL THEN ', exhausted' ELSE '' END,
               repair_attempts, given_up_rearms)
      FROM wh_integrity_ledger WHERE origin_service_id = @o
      ORDER BY window_from NULLS FIRST, event_type, stream_id
      LIMIT 20
      """;
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      lines.Add(reader.GetString(0));
    }
    return lines;
  }
}
