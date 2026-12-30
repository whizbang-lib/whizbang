// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3400: making a composite's other children due reads the composites touched, whatever the number of unknown answers and of
/// received events without a position, and makes due exactly the rows it did.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1836_ACompositesOtherChildrenAreFoundByItsPrefix.sql</code-under-test>
public partial class LegacyCompositeChildSqlTests {
  // An event flagged as another copy's duplicate already: 1552's predicate leaves it alone.
  private const int EXCLUDED = 256;

  [Test]
  [Arguments("a placement", "auto")]
  [Arguments("a placement", "force_generic_plan")]
  [Arguments("an exclusion", "auto")]
  [Arguments("an exclusion", "force_generic_plan")]
  public async Task MakingACompositesOtherChildrenDue_ReadsThatComposite_NotEveryUnknownAnswerAsync(string change, string planCacheMode) {
    const int BACKLOG = 20_000;
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var composite = Guid.CreateVersion7(_legacyAt);
    var stream = TrackedGuid.New().Value;
    var placed = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: 4_100, BODY);
    var waiting = await _legacyChildAsync(conn, origin, composite, 1, stream, sequence: null, BODY);
    await _unknownAsync(conn, origin, waiting);
    // Received events the origin answered unknown, each of a composite of its own.
    await _executeAsync(conn, """
      WITH stored AS (
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, commit_sequence, created_at,
                                    origin_service_id, flags)
        SELECT gen_random_uuid(), s, s, 'TestAggregate', 1, $2, nextval('wh_commit_seq'), $3, $1, 0
        FROM (SELECT gen_random_uuid() AS s FROM generate_series(1, $4)) x
        RETURNING event_id)
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers) SELECT event_id, $1, $3, 2 FROM stored
      """, origin, TYPE, _legacyAt, BACKLOG);
    await _executeAsync(conn, "ANALYZE wh_event_store");
    await _executeAsync(conn, "ANALYZE wh_origin_position_unknown");
    await _executeAsync(conn, $"SET plan_cache_mode = {planCacheMode}");

    var plans = await _plansOfAsync(conn, change == "a placement"
      ? $"SELECT wh_record_placed_child_origin_ids('{origin}', ARRAY['{placed}']::uuid[], ARRAY['{CompositeChildIdentity.ForChild(composite, 0, TYPE)}']::uuid[], ARRAY[4100]::bigint[], now())"
      : $"SELECT count(*) FROM wh_integrity_exclude(ARRAY['{placed}']::uuid[], 'an operator excluded it', 'operator', NULL, 'receiver-svc', now())");
    var due = await _dueAsync(conn);

    await Assert.That(due).IsEquivalentTo([waiting]);
    foreach (var table in (string[])["wh_origin_position_unknown", "wh_event_store"]) {
      var read = plans.Where(n => n.Relation == table).ToList();
      await Assert.That(read).IsNotEmpty().Because($"precondition: the plans name {table}");
      await Assert.That(read.Sum(n => n.RowsRead)).IsLessThan(100L)
        .Because($"{change} touches one composite of two children, so {table}'s {BACKLOG} other rows are not read: "
                 + string.Join(", ", read.Select(n => $"{n.Type} {n.RowsRead}")));
    }
  }

  [Test]
  public async Task MakingACompositesOtherChildrenDue_LeavesTheOnesThatDoNotWait_AndNeverWaitsForOneAnAskHoldsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var composite = Guid.CreateVersion7(_legacyAt);
    var stream = TrackedGuid.New().Value;
    var placed = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: 4_100, BODY);
    var waiting = await _legacyChildAsync(conn, origin, composite, 1, stream, sequence: null, BODY);
    var positioned = await _legacyChildAsync(conn, origin, composite, 2, stream, sequence: 4_102, BODY);
    var excluded = await _legacyChildAsync(conn, origin, composite, 3, stream, sequence: null, BODY);
    var held = await _legacyChildAsync(conn, origin, composite, 4, stream, sequence: null, BODY);
    await _executeAsync(conn, "UPDATE wh_event_store SET flags = flags | $2 WHERE event_id = $1", excluded, EXCLUDED);
    await _unknownAsync(conn, origin, placed, waiting, positioned, excluded, held);
    await _executeAsync(conn, "INSERT INTO wh_origin_position_walk (origin_service_id, next_lap_at, updated_at) VALUES ($1, $2 + INTERVAL '30 days', $2)",
      origin, _now);
    await using var ask = await _openAsync();
    await using var asking = await ask.BeginTransactionAsync();
    _ = await _listAsync(ask, "SELECT event_id FROM wh_origin_position_unknown WHERE event_id = $1 FOR UPDATE", held);
    // Any wait for the ask's lock fails the statement instead of blocking the test.
    await _executeAsync(conn, "SET lock_timeout = '1s'");

    await _executeAsync(conn, "SELECT wh_record_placed_child_origin_ids($1, $2, $3, $4, $5)",
      origin, new[] { placed }, new[] { CompositeChildIdentity.ForChild(composite, 0, TYPE) }, _siblingPlacedAt, _now);
    var due = await _dueAsync(conn);
    var woke = await _listAsync(conn, "SELECT origin_service_id FROM wh_origin_position_walk WHERE next_lap_at IS NULL");

    await Assert.That(due).IsEquivalentTo([waiting])
      .Because("the child just placed, one with a position, an excluded one and one an ask is asking now are not made due");
    await Assert.That(woke).IsEquivalentTo([origin]).Because("a child became due, so its origin's walk wakes");
  }

  private static Task _unknownAsync(NpgsqlConnection conn, Guid origin, params Guid[] ids) => _executeAsync(conn, """
    INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers) SELECT id, $2, $3, 2 FROM unnest($1::uuid[]) AS id
    """, ids, origin, _now);
}
