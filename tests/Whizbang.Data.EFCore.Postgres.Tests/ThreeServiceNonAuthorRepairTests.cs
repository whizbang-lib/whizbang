// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2959: a repair asked of a service that only received the events (<see cref="ThreeServiceHarness"/>). A writes a
/// stream; B receives it and forwards it to C, and one forward never reaches C; B also writes events of its own to the
/// same stream. C asks B to redeliver the stream. B answers only with the events it wrote (#2032, the redelivery's
/// <c>AuthoredBy</c>), never with A's events it merely holds, so no event reaches C under the wrong service; and C's
/// audit against A still finds the lost event and A's repair restores it under A. Then the three agree.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/RedeliveryRequestReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ThreeServiceNonAuthorRepairTests : EFCoreTestBase {
  private const string TYPE = "ThreeService.Contracts.OrderPlaced, ThreeService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";

  [Test]
  public async Task ARepairAskedOfTheRelay_IsAnsweredOnlyWithItsOwnEvents_AndTheLostEventConvergesFromItsAuthorAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    var stream = (Guid)TrackedGuid.New();
    var fromA = await h.WriteAndDeliverAsync(h.A, [h.B], _events(stream, 4));
    await h.ForwardAsync(h.B, fromA);
    await h.PublishAsync(h.B, fromA);
    var lost = fromA[2];
    await h.DeliverAsync(h.B, h.C, [.. fromA.Where(id => id != lost)]);
    var ownB = await h.WriteAndDeliverAsync(h.B, [h.C], _events(stream, 2));
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, [lost])).IsEqualTo(ThreeServiceHarness.Expected([lost], "missing"))
      .Because("precondition: one forward never reached C");

    await h.RequestRedeliveryAsync(h.C, h.B, [stream], TYPE);

    var answered = ThreeServiceHarness.BundlesFrom(h.B).SelectMany(b => b.InnerEventIds).ToList();
    await Assert.That(answered).IsNotEmpty().Because("positive control: B did answer the request");
    await Assert.That(answered.Intersect(fromA)).IsEmpty()
      .Because("B never ships an event it only received, A's lost one included: it is not B's to answer for");
    await Assert.That(answered.Distinct()).IsEquivalentTo(ownB).Because("B answers with exactly the events it wrote");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, [lost])).IsEqualTo(ThreeServiceHarness.Expected([lost], "missing"))
      .Because("nothing reached C under the wrong service");

    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesTable, TYPE);

    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.A)).IsNotEmpty().Because("C's audit against A finds the loss");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, [lost])).IsEqualTo(ThreeServiceHarness.Expected([lost], h.A.Id.ToString()))
      .Because($"A's repair restores it under A; C holds {await ThreeServiceHarness.DescribeAsync(h.C, stream)}");
    var settled = (ThreeServiceHarness.RepairsAsked(h.C, h.A).Count, ThreeServiceHarness.RepairsAsked(h.C, h.B).Count);
    foreach (var origin in new[] { h.A, h.B }) {
      await h.AuditAsync(h.C, origin, TwoServiceAudit.TypesTable, TYPE);
      await h.AuditAsync(h.C, origin, TwoServiceAudit.Streams, TYPE);
    }
    await Assert.That((ThreeServiceHarness.RepairsAsked(h.C, h.A).Count, ThreeServiceHarness.RepairsAsked(h.C, h.B).Count))
      .IsEqualTo(settled).Because($"the three now agree, so nothing more is asked; C's ledger: {await ThreeServiceHarness.LedgerAsync(h.C)}");
    await Assert.That(await ThreeServiceHarness.LaneCountAsync(h.C, stream, h.A.Id)).IsEqualTo(4L);
    await Assert.That(await ThreeServiceHarness.LaneCountAsync(h.C, stream, h.B.Id)).IsEqualTo(2L);
  }

  private static ThreeServiceEmit[] _events(Guid stream, int count) =>
    [.. Enumerable.Range(0, count).Select(_ => new ThreeServiceEmit(stream, TYPE, PAYLOAD))];
}
