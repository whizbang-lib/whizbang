// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2929 on the REAL shape a read of live rows found, across two services (<see cref="TwoServiceHarness"/>): one event is
/// missing from a 33-event bucket, and it is the one with the stream's LOWEST origin position but a high version (history
/// written by an import, so commit order is not version order). The consumer holds the other 32, all but TWO with the
/// origin's position; those two sit far above the missing event. Held without a position, they count in every window, so
/// the window holding the missing event reads 9 placed plus 2 unplaced against the origin's 9 (and every window above it
/// is just as undecided): no window can decide the bucket.
/// </summary>
/// <remarks>
/// Passes only when the audits ask for the stream's whole history, find the one event missing, repair it and seal past it.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceUndecidedBucketRealShapeTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.JobVersionBumped, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int EVENTS = 33;

  [Test]
  public async Task TheLowestPositionedEventMissing_WithOnlyTwoUnplacedEventsFarAbove_IsAskedForRepairedAndSealedPastAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true,
      configure: o => o.MaxAuditWindowSequences = 10);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    var missing = ids[0];
    // The missing event keeps the stream's lowest position but takes the highest version: commit order is not version order.
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      UPDATE wh_event_store SET version = 100000 WHERE event_id = @m;
      UPDATE wh_event_store SET version = 1 WHERE event_id = @last;
      UPDATE wh_event_store SET version = @n WHERE event_id = @m;
      """, ("m", missing), ("last", ids[^1]), ("n", (long)EVENTS));
    await h.DeliverAsync([.. ids.Skip(1)]);
    // Two held events lose the origin's position, both far above the missing one (as stored before positions were sent).
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET origin_commit_sequence = NULL WHERE event_id = ANY(@ids)", ("ids", (Guid[])[ids[^2], ids[^1]]));
    await Assert.That(await h.ConsumerHoldsAsync(missing)).IsFalse().Because("precondition: the lowest-positioned event never arrived");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s AND origin_commit_sequence IS NULL", ("s", stream))).IsEqualTo(2L)
      .Because("precondition: only two held events lack the origin's position");
    await h.CheckpointAsync();
    var missingAt = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT commit_sequence FROM wh_event_store WHERE event_id = @m", ("m", missing));

    for (var cycle = 0; cycle < 8; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await h.ConsumerHoldsAsync(missing)).IsTrue()
      .Because("the origin holds 33 and the consumer 32; the whole stream decides what no window can (repair requests "
        + $"{h.Tally().RepairRequests}, ledger: {ledger})");
    await Assert.That(await h.SealAsync()).IsGreaterThan(missingAt)
      .Because($"once repaired, the window holding the missing event is proven; ledger: {ledger}");
  }
}
