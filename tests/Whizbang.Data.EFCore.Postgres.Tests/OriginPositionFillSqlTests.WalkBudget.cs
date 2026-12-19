// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

public partial class OriginPositionFillSqlTests {
  /// <summary>
  /// #3217: the position walk keeps its own budget. The re-ask sources (pending exclusions, place checks and the
  /// placed-child re-ask) took their batches from the same per-cycle budget first, and the walk had only what they left.
  /// Since 1344 the placed-child re-ask holds every positioned event of an identity-unresolved stream that came without an
  /// origin stream version, so on a consumer with a large unpositioned history it fills all ten batches of a default cycle
  /// and the walk, the only source that fills a missing position, asks nothing. Under default options, with more children
  /// to re-ask than one cycle's budget, the walk still asks its full budget of held rows, and the re-ask sources keep their
  /// own bound of <see cref="OriginPositionFillOptions.MaxBatchesPerCycle"/> requests, so the cycle's work stays bounded.
  /// </summary>
  [Test]
  public async Task Step_UnderDefaults_TheWalkAsksItsOwnBudget_WhileMorePlacedChildrenAreDueThanACycleSendsAsync() {
    var defaults = new OriginPositionFillOptions();
    var reaskable = (defaults.MaxBatchesPerCycle * defaults.BatchSize) + defaults.BatchSize;
    var held = defaults.MaxBatchesPerCycle * defaults.BatchSize;
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _identityStreamOfAsync(conn, origin, reaskable);
    var unpositioned = await _heldRowsAsync(conn, origin, held);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    var cycle = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    var requests = transport.Published.ConvertAll(p => _request(p));
    var walked = requests.SelectMany(r => r.EventIds).Where(unpositioned.Contains).ToList();
    var reasked = requests.SelectMany(r => r.EventIds).Count(id => !unpositioned.Contains(id));
    await Assert.That(walked.Count).IsEqualTo(held)
      .Because("the walk asks its whole budget of held rows, however many placed children wait for a re-ask");
    await Assert.That(reasked).IsEqualTo(defaults.MaxBatchesPerCycle * defaults.BatchSize)
      .Because("the re-ask sources keep their own bound of MaxBatchesPerCycle requests a cycle, never more");
    await Assert.That(requests.Count).IsEqualTo(2 * defaults.MaxBatchesPerCycle);
    await Assert.That(requests.TrueForAll(r => r.EventIds.Count <= defaults.BatchSize)).IsTrue()
      .Because("each request still names at most BatchSize events, so its size is what it was");
    await Assert.That(cycle.Status).IsEqualTo("budget");
    await Assert.That(cycle.Requested).IsEqualTo((long)(held + (defaults.MaxBatchesPerCycle * defaults.BatchSize)));
  }

  // `count` events held positioned from `origin` in one stream with no origin stream version (an earlier release delivered
  // them), recorded as a settled identity difference of an origin that names ids: each is a placed-child re-ask (1344).
  private static async Task _identityStreamOfAsync(NpgsqlConnection conn, Guid origin, int count) {
    var stream = TrackedGuid.New().Value;
    await _execWithAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence)
      SELECT gen_random_uuid(), @s, @s, 'TestAggregate', g, @t, NULL, nextval('wh_commit_seq'), NOW() - INTERVAL '30 minutes', @o, 1000 + g
      FROM generate_series(1, @n) AS g;
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, is_deficit, deficit_events, given_up_rearms,
        window_from, window_until, unhealable_at, lost_at, lost_reason)
      VALUES (@o, '', @t, @s, 1, 2, 3, 4, NOW(), 0, NOW(), NOW(), false, 0, 0, 20, 30, NOW(), NOW(), 'identity_unresolved');
      SELECT wh_record_origin_answers_ids(@o, NOW(), ARRAY[]::uuid[]);
      """, ("s", stream), ("t", TYPE), ("o", origin), ("n", count));
  }

  // `count` events held from `origin` without a position, each in its own stream, oldest first.
  private static async Task<HashSet<Guid>> _heldRowsAsync(NpgsqlConnection conn, Guid origin, int count) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence)
      SELECT x.id, x.id, x.id, 'TestAggregate', 1, @t, NULL, nextval('wh_commit_seq'), NOW() - make_interval(secs => 3600 - x.g), @o, NULL
      FROM (SELECT g, gen_random_uuid() AS id FROM generate_series(1, @n) AS g) x
      RETURNING event_id
      """;
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("n", count);
    var ids = new HashSet<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }
}
