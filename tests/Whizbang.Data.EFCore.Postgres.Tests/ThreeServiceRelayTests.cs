// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2959: events relayed through a middle service, across three services over three real stores
/// (<see cref="ThreeServiceHarness"/>). A writes; B receives and forwards 1:1 to C. Every hop runs the real outbox drain
/// and the real inbox, so the identity C records comes from what B's store recorded and B's drain put on the wire, not
/// from the test. C must record A as the origin, with A's position, in A's lane, and its audits against both A and B
/// must agree: the lane split #2943 repaired after the fact can never arise from a relay.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1053_AReceivedEventIsJudgedAgainstAppliedEventsWithNeitherPositionNorVersion.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ThreeServiceRelayTests : EFCoreTestBase {
  private const string TYPE = "ThreeService.Contracts.OrderPlaced, ThreeService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";

  /// <summary>A forwarding chain A to B to C keeps A as the recorded origin at every hop, with A's position.</summary>
  [Test]
  public async Task AForwardingChain_KeepsTheOriginAndItsPositionAtEveryHopAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.WriteAndDeliverAsync(h.A, [h.B], _events(stream, 3));

    await h.ForwardAsync(h.B, ids);
    var forwarded = await h.PublishAsync(h.B, ids);
    await h.DeliverAsync(h.B, h.C, ids);

    await Assert.That(forwarded.Select(w => w.Envelope.SourceServiceId).Distinct()).IsEquivalentTo([h.A.Id])
      .Because("B's drain puts the origin its store recorded on the wire, never itself");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.B, ids)).IsEqualTo(ThreeServiceHarness.Expected(ids, h.A.Id.ToString()))
      .Because("B records A as the origin of what it received from A");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, ids)).IsEqualTo(ThreeServiceHarness.Expected(ids, h.A.Id.ToString()))
      .Because($"C records A, not the relay, as the origin; C holds {await ThreeServiceHarness.DescribeAsync(h.C, stream)}");
    await Assert.That(await _positionsAsync(h.C, ids)).IsEqualTo(await _positionsAsync(h.A, ids, own: true))
      .Because("C holds each event at A's commit sequence and A's stream version, which B's store numbers differently");
  }

  /// <summary>
  /// A relay on a stream the middle service also writes to: A's events forwarded through B land in A's lane at C and
  /// B's own events in B's lane, so C's audits against A and against B both agree and nothing is requested or reported.
  /// The positive control is a real loss of one of B's own events, which the audit against B finds and repairs.
  /// </summary>
  [Test]
  public async Task ARelayOnAStreamTheRelayAlsoWrites_FilesEachEventInItsAuthorsLane_AndBothAuditsAgreeAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    var stream = (Guid)TrackedGuid.New();
    var fromA = await h.WriteAndDeliverAsync(h.A, [h.B], _events(stream, 3));
    await h.ForwardAsync(h.B, fromA);
    await h.PublishAsync(h.B, fromA);
    await h.DeliverAsync(h.B, h.C, fromA);
    var ownB = await h.WriteAndDeliverAsync(h.B, [h.C], _events(stream, 2));

    await Assert.That(await ThreeServiceHarness.LaneCountAsync(h.C, stream, h.A.Id)).IsEqualTo(3L)
      .Because($"A's three events are in A's lane at C; C holds {await ThreeServiceHarness.DescribeAsync(h.C, stream)}");
    await Assert.That(await ThreeServiceHarness.LaneCountAsync(h.C, stream, h.B.Id)).IsEqualTo(2L)
      .Because("B's own two are in B's lane at C, and only they");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, ownB)).IsEqualTo(ThreeServiceHarness.Expected(ownB, h.B.Id.ToString()));

    foreach (var origin in new[] { h.A, h.B }) {
      await h.AuditAsync(h.C, origin, TwoServiceAudit.TypesTable, TYPE);
      await h.AuditAsync(h.C, origin, TwoServiceAudit.Streams, TYPE);
      await h.AuditAsync(h.C, origin, TwoServiceAudit.TypesWindowed, TYPE);
    }

    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.A)).IsEmpty().Because("C holds exactly A's lane as A does");
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.B)).IsEmpty().Because("C holds exactly B's lane as B does");
    await Assert.That(h.C.Dispatcher.Published.OfType<IntegrityDivergenceDetected>()).IsEmpty()
      .Because($"no surplus and no deficit in either lane; C's ledger: {await ThreeServiceHarness.LedgerAsync(h.C)}");

    // Positive control: a real loss of B's own event, in the same stream, is found by the audit against B and repaired.
    var lost = await h.WriteAsync(h.B, _events(stream, 1));
    await h.PublishAsync(h.B, lost);
    await h.AuditAsync(h.C, h.B, TwoServiceAudit.TypesTable, TYPE);
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.B)).IsNotEmpty().Because("the audit against B does find a real loss");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, lost)).IsEqualTo(ThreeServiceHarness.Expected(lost, h.B.Id.ToString()))
      .Because("and its repair restores the event under B");
  }

  /// <summary>
  /// The relay forwards an event it did not receive live but got back through a repair from A: the repaired copy is
  /// recorded under A at B, so the forward still names A, at A's position, at C.
  /// </summary>
  [Test]
  public async Task AForwardOfAnEventTheRelayGotThroughARepair_StillNamesTheOriginAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.WriteAsync(h.A, _events(stream, 3));
    await h.PublishAsync(h.A, ids);
    var lostAtB = ids[1];
    await h.DeliverAsync(h.A, h.B, [.. ids.Where(id => id != lostAtB)]);
    await h.AuditAsync(h.B, h.A, TwoServiceAudit.TypesTable, TYPE);
    await Assert.That(h.B.Restored).Contains(lostAtB).Because("precondition: B got the lost event back through A's repair");

    await h.ForwardAsync(h.B, ids);
    await h.PublishAsync(h.B, ids);
    await h.DeliverAsync(h.B, h.C, ids);

    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, ids)).IsEqualTo(ThreeServiceHarness.Expected(ids, h.A.Id.ToString()))
      .Because($"the repaired copy is A's like the live ones; C holds {await ThreeServiceHarness.DescribeAsync(h.C, stream)}");
    await Assert.That(await _positionsAsync(h.C, ids)).IsEqualTo(await _positionsAsync(h.A, ids, own: true))
      .Because("and C holds it at A's position, as it holds the live ones");
  }

  private static ThreeServiceEmit[] _events(Guid stream, int count) =>
    [.. Enumerable.Range(0, count).Select(_ => new ThreeServiceEmit(stream, TYPE, PAYLOAD))];

  /// <summary>The position each event is held at, as id:sequence:version, ordered by id: the origin's for a received event,
  /// the store's own for an event written there (<paramref name="own"/>).</summary>
  private static async Task<string> _positionsAsync(IntegrityServiceNode node, Guid[] ids, bool own = false) {
    await using var conn = await IntegrityServiceNode.OpenAsync(node.Store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = own
      ? "SELECT string_agg(event_id || ':' || commit_sequence || ':' || version, ',' ORDER BY event_id) FROM wh_event_store WHERE event_id = ANY(@ids)"
      : "SELECT string_agg(event_id || ':' || origin_commit_sequence || ':' || origin_stream_version, ',' ORDER BY event_id) FROM wh_event_store WHERE event_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
