// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2657: a service's own event that came back to it under another service's origin, and that its own store holds no
/// proof it wrote, over two real stores. The consumer holds the event under the origin's lane; the origin holds the same
/// event as received from the consumer. The origin reports only what it wrote, so the consumer's bucket reads as a
/// surplus of exactly that event, which repair (deficits only) never heals. The idle re-check names the consumer's
/// events in its surplus buckets to the origin, the origin answers which of them it holds as received from the consumer,
/// and the consumer returns exactly those to its local lane, after which the answer's comparison heals the bucket.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityLedgerRecheckWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/792_AnOriginsProofReturnsEventsWrittenHere.sql</code-under-test>
/// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceWrittenHereProofTests : EFCoreTestBase {
  private const string TYPE = "Contracts.ProofProbe, Contracts";

  [Test]
  public async Task Recheck_AnEventTheOriginHoldsAsReceivedFromHere_IsReturnedToTheLocalLane_AndTheSurplusClearsAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var stream = TrackedGuid.New().Value;
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":1}"""),
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":2}"""),
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":3}"""));
    await h.DeliverAsync(ids);
    var writtenHere = ids[2];
    // The two-store shape: the consumer wrote the third event and holds it under the origin's lane; the origin holds it
    // as received from the consumer, so its own lane does not count it.
    await h.RecordAsReceivedOnTheOriginAsync(writtenHere, h.ConsumerId);

    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);

    await Assert.That(await _surplusRowsAsync(h, stream)).IsEqualTo(1L)
      .Because("precondition: the consumer counts one event more under the origin than the origin wrote");

    await h.RunConsumerRecheckAsync();

    await Assert.That(await _isUnderAsync(h, writtenHere, null)).IsTrue()
      .Because("the origin named the event as received from the consumer, so the consumer wrote it: it is local");
    await Assert.That(await _isUnderAsync(h, ids[0], h.OriginId)).IsTrue()
      .Because("an event the origin wrote stays under the origin");
    await Assert.That(await _surplusRowsAsync(h, stream)).IsEqualTo(0L)
      .Because("compared again after the move, the bucket matches and its ledger row heals");
  }

  [Test]
  public async Task Recheck_AnOriginThatNamesNothing_MovesNothingAsync() {
    // An event the origin holds as its own (it wrote it) is never named, so the consumer moves nothing on its say-so.
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var stream = TrackedGuid.New().Value;
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":1}"""),
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":2}"""));
    await h.DeliverAsync(ids);
    // The origin no longer counts the second event as its own, but holds it as received from a third service.
    await h.RecordAsReceivedOnTheOriginAsync(ids[1], TrackedGuid.New().Value);
    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);

    await h.RunConsumerRecheckAsync();

    await Assert.That(await _isUnderAsync(h, ids[1], h.OriginId)).IsTrue()
      .Because("nothing moves without the origin naming the event as received from the consumer");
    await Assert.That(await _surplusRowsAsync(h, stream)).IsEqualTo(1L).Because("the surplus stands, reported as before");
  }

  private static Task<long> _surplusRowsAsync(TwoServiceHarness h, Guid stream) =>
    TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s AND NOT is_deficit AND deficit_events < 0", ("s", stream));

  // Whether the consumer stores the event under the lane: null is its own (local) lane.
  private static async Task<bool> _isUnderAsync(TwoServiceHarness h, Guid eventId, Guid? lane) =>
    await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_event_store WHERE event_id = @e AND origin_service_id IS NOT DISTINCT FROM @o::uuid",
      ("e", eventId), ("o", (object?)lane ?? DBNull.Value)) == 1;
}
