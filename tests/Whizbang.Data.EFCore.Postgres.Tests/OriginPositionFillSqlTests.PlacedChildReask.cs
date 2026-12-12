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
  /// #3010: children held already placed under their legacy ids without the origin's id, in a stream recorded as a settled
  /// identity difference, are asked for again with the held set of their own prefix, so the origin can place them by
  /// correspondence and name its ids. Under stream order rule 2 the cycle's stream-version asks leave them out: the re-ask's
  /// answer carries their versions, so no event is asked twice in one cycle.
  /// </summary>
  [Test]
  public async Task Step_AsksThePlacedChildrenOfAnIdentityStream_WithTheHeldSetOfTheirOwnPrefix_AndOnceAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var (first, second) = await _identityStreamAsync(conn, origin);
    var plain = await _seedAsync(conn, origin, 50, minutesAgo: 20);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    var cycle = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    var requests = transport.Published.ConvertAll(p => _request(p));
    await Assert.That(requests.Count).IsEqualTo(2);
    await Assert.That(requests[0].EventIds).IsEquivalentTo([first, second]);
    await Assert.That(requests[0].HeldUnderAskedPrefixes).IsEquivalentTo([new HeldEvent(first, TYPE), new HeldEvent(second, TYPE)])
      .Because("the held set of the asked ids' own prefix: none of them was ever answered unknown");
    await Assert.That(requests[1].EventIds).IsEquivalentTo([plain])
      .Because("the stream-version ask leaves out the children the re-ask just asked");
    await Assert.That(cycle.StreamVersionsRequested).IsEqualTo(1L);
  }

  [Test]
  public async Task Step_AStreamVersionAskOfOnlyReaskedChildren_IsNotSentAsync() {
    await using var conn = await _openAsync();
    await _ruleTwoAsync(conn);
    var origin = TrackedGuid.New().Value;
    var (first, second) = await _identityStreamAsync(conn, origin);
    var transport = new IntegrityWireTransport();
    await using var services = _services(new StreamIntegrityOptions(), transport, _tracker(origin), metrics: null);

    var cycle = await new OriginPositionFillStep(NullLogger.Instance).FillAsync(services, CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(1);
    await Assert.That(_request(transport.Published[0]).EventIds).IsEquivalentTo([first, second]);
    await Assert.That(cycle.StreamVersionsRequested).IsEqualTo(0L);
  }

  private static IntegrityGapTracker _tracker(Guid origin) {
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _t0, "origin.requests");
    return tracker;
  }

  // Two composite children held placed from `origin` in one stream with no origin id or version, recorded as a settled
  // identity difference.
  private static async Task<(Guid First, Guid Second)> _identityStreamAsync(NpgsqlConnection conn, Guid origin) {
    var composite = TrackedGuid.New().Value;
    var first = await _seedAtAsync(conn, CompositeChildIdentity.ForChild(composite, 0, "a"), origin, 41, TYPE);
    var second = await _seedAtAsync(conn, CompositeChildIdentity.ForChild(composite, 1, "b"), origin, 42, TYPE);
    await _execWithAsync(conn, "UPDATE wh_event_store SET stream_id = @s, aggregate_id = @s, version = 2 WHERE event_id = @b", ("s", first), ("b", second));
    await _execWithAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, is_deficit, deficit_events, given_up_rearms,
        window_from, window_until, unhealable_at, lost_at, lost_reason)
      VALUES (@o, '', @t, @s, 1, 2, 3, 4, NOW(), 0, NOW(), NOW(), false, 0, 0, 20, 30, NOW(), NOW(), 'identity')
      """, ("o", origin), ("t", TYPE), ("s", first));
    await _execWithAsync(conn, "SELECT wh_record_origin_answers_ids(@o, NOW(), ARRAY[]::uuid[])", ("o", origin));
    return (first, second);
  }
}
