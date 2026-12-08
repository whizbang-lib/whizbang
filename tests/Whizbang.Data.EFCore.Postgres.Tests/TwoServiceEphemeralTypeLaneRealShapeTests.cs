// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2928 on the REAL shape a read of live rows found, across two services (<see cref="TwoServiceHarness"/>): checkpoint-gap
/// type lanes on EPHEMERAL types (flags 8 on both sides), one lane per real tenant and type, several tenants and types of
/// one origin in one re-check. Neither side holds a digest-eligible event of the types (digests leave ephemeral events
/// out), so no answer can ever name them. The lanes are not all in one state: most were answered, one was never asked, and
/// one waits on an answer still pending. Each is a narrow checkpoint window with the sentinel digests, as the checkpoint
/// path writes them.
/// </summary>
/// <remarks>
/// Passes only when the consumer's re-check closes every ephemeral lane, whatever its state. The control is a lane of a
/// durable type the consumer holds digests of, short by an event the origin has: real missing data, which must stay.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1032_ATypeNeitherSideHoldsHealsItsLanes.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceEphemeralTypeLaneRealShapeTests : EFCoreTestBase {
  private const string SESSION_TYPE = "Contracts.SessionStarted, Contracts";
  private const string TAB_TYPE = "Contracts.TabFocused, Contracts";
  private const string DURABLE_TYPE = "Contracts.SignedIn, Contracts";
  private const int EPHEMERAL = 8;
  private const long SENTINEL = long.MinValue;   // the checkpoint lane's digest sentinel
  private static readonly string[] _tenants = ["tenant-2f1", "tenant-2f2", "tenant-2f3"];

  [Test]
  public async Task Recheck_EphemeralLanesOfSeveralTenantsAndTypes_InEveryState_AreClosed_AndADurableLaneWithAGapStaysAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions,
      new Dictionary<string, EventFlags> {
        ["Contracts.SessionStarted"] = (EventFlags)EPHEMERAL,
        ["Contracts.TabFocused"] = (EventFlags)EPHEMERAL,
        ["Contracts.SignedIn"] = EventFlags.None,
      }, [SESSION_TYPE, TAB_TYPE, DURABLE_TYPE]);
    foreach (var tenant in _tenants) {
      var stream = (Guid)TrackedGuid.New();
      var ids = await h.EmitAsync(
        new TwoServiceEmit(stream, SESSION_TYPE, EPHEMERAL, null, """{"n":1}"""),
        new TwoServiceEmit(stream, TAB_TYPE, EPHEMERAL, null, """{"n":2}"""),
        new TwoServiceEmit(stream, TAB_TYPE, EPHEMERAL, null, """{"n":3}"""));
      await h.DeliverAsync(ids);
      foreach (var store in new[] { h.Origin, h.Consumer }) {
        await TwoServiceHarness.ExecuteAsync(store,
          "UPDATE wh_event_store SET scope = jsonb_build_object('t', @t::text) WHERE event_id = ANY(@ids)", ("t", (object)tenant), ("ids", ids));
      }
    }
    var durableStream = (Guid)TrackedGuid.New();
    var durable = await h.EmitAsync(
      new TwoServiceEmit(durableStream, DURABLE_TYPE, 0, null, """{"n":4}"""),
      new TwoServiceEmit(durableStream, DURABLE_TYPE, 0, null, """{"n":5}"""));
    await h.DeliverAsync([durable[0]]);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_event_store WHERE flags & 8 = 8")).IsEqualTo(9L)
      .Because("precondition: the consumer holds every ephemeral event, flagged ephemeral");
    // The audit teaches the consumer the origin's address.
    await h.AuditAsync(TwoServiceAudit.Streams, SESSION_TYPE, TAB_TYPE);

    var lane = 0;
    foreach (var tenant in _tenants) {
      foreach (var type in new[] { SESSION_TYPE, TAB_TYPE }) {
        // Most answered; the second lane never asked (attempts 0); the fourth with its answer still pending.
        var state = lane switch { 1 => LaneState.NeverAsked, 3 => LaneState.Pending, _ => LaneState.Answered };
        await _laneAsync(h, tenant, type, 6_345_154 + (lane * 100), 71 + lane, state);
        lane++;
      }
    }
    await _laneAsync(h, "", DURABLE_TYPE, 1, 4, LaneState.Answered);
    await Assert.That(await _lanesAsync(h)).IsEqualTo(7L).Because("precondition: six ephemeral lanes and the durable control are open");

    await h.RunConsumerRecheckAsync();
    await h.RunConsumerRecheckAsync();

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_integrity_ledger WHERE event_type <> normalize_event_type(@d)", ("d", (object)DURABLE_TYPE))).IsEqualTo(0L)
      .Because($"neither side holds anything digest-eligible of the ephemeral types, in any tenant, so nothing can be repaired and every lane closes; ledger: {ledger}");
    await Assert.That(await _lanesAsync(h)).IsEqualTo(1L)
      .Because($"control: the durable type's lane is real missing data the consumer holds digests of, and stays; ledger: {ledger}");
  }

  private enum LaneState { Answered, NeverAsked, Pending }

  private static Task<long> _lanesAsync(TwoServiceHarness h) =>
    TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = '00000000-0000-0000-0000-000000000000'");

  // A type lane as the checkpoint path writes it: a narrow window, the sentinel digests, no deficit stated.
  private static Task _laneAsync(TwoServiceHarness h, string tenant, string type, long from, long width, LaneState state) =>
    TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit, deficit_events,
        answered_at, answer_pending_until, rechecked_at)
      VALUES (@o, @t, normalize_event_type(@type), '00000000-0000-0000-0000-000000000000', @sentinel, @sentinel, @sentinel, @sentinel,
        NOW() - INTERVAL '20 days', @attempts, NOW(), NOW() - INTERVAL '25 days', @from, @until, NULL, NULL,
        CASE WHEN @state = 0 THEN NOW() - INTERVAL '2 days' END,
        CASE WHEN @state = 2 THEN TIMESTAMPTZ '2100-01-01 01:00:00+00' END,
        NOW() - INTERVAL '1 hour')
      """, ("o", h.OriginId), ("t", tenant), ("type", type), ("sentinel", SENTINEL),
      ("attempts", state == LaneState.NeverAsked ? 0 : 3), ("from", from), ("until", from + width), ("state", (int)state));
}
