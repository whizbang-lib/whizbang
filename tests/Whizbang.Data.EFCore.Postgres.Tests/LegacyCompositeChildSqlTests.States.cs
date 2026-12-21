// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3244: the identification says which legacy children await an operator (escalated, so no answer from the origin will
/// change them), says when a waiting group is asked again, and counts only the composite children the epoch fold counts,
/// so neither an audit event nor any other event integrity never compares is reported, or fills the read's bound.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1551_TheLegacyChildrenReportSaysWhatAwaitsAnOperator.sql</code-under-test>
public partial class LegacyCompositeChildSqlTests {
  private const string AUDIT_TYPE = "Whizbang.Core.SystemEvents.EventAudited, Whizbang.Core";

  [Test]
  public async Task Identify_AnEscalatedChild_AwaitsAnOperator_AndAWaitingGroupSaysWhenItIsAskedAgainAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var escalated = await _legacyAsync(conn, origin, TENANT, ordinal: 0);
    var asked = await _legacyAsync(conn, origin, TENANT, ordinal: 1, type: OTHER_TYPE);
    var askedLater = await _legacyAsync(conn, origin, TENANT, ordinal: 2, type: OTHER_TYPE);
    var neverAsked = await _legacyAsync(conn, origin, null, ordinal: 3);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES ($1, $4, $5, 3, $5), ($2, $4, $5 - INTERVAL '2 hours', 1, NULL), ($3, $4, $5, 2, NULL)
      """, escalated.Id, asked.Id, askedLater.Id, origin, _now);

    var rows = await _identifyWithAsksAsync(conn, origin, TimeSpan.FromDays(1));
    var withoutAnInterval = await _identifyWithAsksAsync(conn, origin, null);

    await Assert.That(rows.ConvertAll(r => r.Key)).IsEquivalentTo([
      $"{origin}|{TENANT}|{TYPE}|awaiting_operator|1|{escalated.Id}|",
      $"{origin}|{TENANT}|{OTHER_TYPE}|waiting|2|{string.Join(",", new[] { asked.Id, askedLater.Id }.OrderBy(g => g.ToString(), StringComparer.Ordinal))}|{_now.AddHours(22):O}",
      $"{origin}||{TYPE}|waiting|1|{neverAsked.Id}|",
    ]).Because("an escalated child awaits an operator; a waiting group says the earliest next ask of a child the origin "
               + "answered unknown, by the ask's backoff (a day after the first ask, 22 hours from now); a child never asked "
               + "is asked on the walk's next lap, so it names no time");
    await Assert.That(withoutAnInterval.All(r => r.NextAskAt is null)).IsTrue()
      .Because("an earlier release passes no recheck interval, so no group names a time");
  }

  [Test]
  public async Task Identify_CountsOnlyCompositeChildrenTheEpochFoldCounts_AndItsBoundCountsOnlyThemAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _boundaryAsync(conn);
    // Each held from the origin without a position under an id embedded before the boundary, and received before the child.
    var earlier = _legacyAt.AddHours(-1);
    _ = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt), origin, TrackedGuid.New().Value, 1, null, TENANT, AUDIT_TYPE,
      flags: COMPOSITE_CHILD, createdAt: earlier);
    _ = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt.AddSeconds(1)), origin, TrackedGuid.New().Value, 1, null, TENANT,
      flags: COMPOSITE_CHILD | 32, createdAt: earlier);
    _ = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt.AddSeconds(2)), origin, TrackedGuid.New().Value, 1, null, TENANT,
      flags: COMPOSITE_CHILD | 8, createdAt: earlier);
    _ = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt.AddSeconds(3)), origin, TrackedGuid.New().Value, 1, null, TENANT,
      flags: 0, createdAt: earlier);
    var child = await _legacyAsync(conn, origin, TENANT, ordinal: 0);

    var rows = await _identifyAsync(conn, origin, 1, 5);

    await Assert.That(rows.ConvertAll(r => r.Key)).IsEquivalentTo([$"{origin}|{TENANT}|{TYPE}|waiting|1|{child.Id}|False"])
      .Because("an audit event, an event delivered at most once, an ephemeral event and an event that is no composite child "
               + "are none the epoch fold compares as a composite child, so none is reported, and a bound of one reads the "
               + "one child past them, complete");
  }

  // ── fixture ──

  private sealed record AskRow(Guid? Origin, string? Tenant, string? Type, string? State, long Count, List<Guid> Sample,
      DateTimeOffset? NextAskAt) {
    public string Key => $"{Origin}|{Tenant}|{Type}|{State}|{Count}|{string.Join(",", Sample)}|{NextAskAt?.ToUniversalTime().ToString("O")}";
  }

  // The identification as this release calls it: with the ask's recheck interval, bound (3) and backoff factor (2).
  private static async Task<List<AskRow>> _identifyWithAsksAsync(NpgsqlConnection conn, Guid origin, TimeSpan? recheck) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT origin_service_id, tenant_scope, event_type, state, event_count, sample_event_ids, next_ask_at
      FROM wh_legacy_composite_children($1, 100, 5, $2, 3, 2.0)
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = (object?)recheck ?? DBNull.Value });
    List<AskRow> rows = [];
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(new AskRow(
        reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4),
        reader.IsDBNull(5) ? [] : [.. reader.GetFieldValue<Guid[]>(5)],
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6)));
    }
    return rows;
  }
}
