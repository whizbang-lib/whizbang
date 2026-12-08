// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census finding SEAL-U, across two services (<see cref="TwoServiceHarness"/>): the consumer holds a stream's events
/// without the origin's commit sequence (received from an origin before it stamped one, never filled), and one event of
/// the stream is genuinely missing (33 at the origin, 32 here). The origin's windowed answer covers only part of the
/// stream (its window is capped), so the consumer's sequence-less events, which every window counts, fill the window's
/// count: the bucket is left undecided. "None is recorded or repaired; the full-history comparison decides", and that
/// comparison is off by default. Nothing ever asks for the missing event, and the seal is held at the window's start.
/// </summary>
/// <remarks>
/// Passes only when, after audit and drain cycles on the default settings (no full-history compare, no position fill),
/// the missing event has been asked for and stored. The positive control is the same stream delivered with the origin's
/// sequence: the same audits find the same loss and repair it.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityDigestMath.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceUndecidedBucketMissingEventTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.VersionBumped, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int EVENTS = 33;
  private const int LOST = 5;

  [Test]
  [Arguments(true)]    // positive control: held with the origin's sequence, the loss is a deficit and is repaired
  [Arguments(false)]   // the census shape: held without it, the bucket is undecided
  public async Task AnEventMissingFromABucketTheWindowCannotDecide_IsEventuallyAskedForAndStoredAsync(bool withSequence) {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true,
      configure: o => o.MaxAuditWindowSequences = 10);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync([.. ids.Where((_, i) => i != LOST)], withSequence);
    await Assert.That(await h.ConsumerHoldsAsync(ids[LOST])).IsFalse().Because("precondition: one event never arrived");
    await h.CheckpointAsync();

    for (var cycle = 0; cycle < 8; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await h.ConsumerHoldsAsync(ids[LOST])).IsTrue()
      .Because("the event is genuinely missing (origin 33, consumer 32); a bucket the window cannot decide must still get it "
        + $"asked for (seal {await h.SealAsync()}, repair requests {h.Tally().RepairRequests}, ledger: {ledger})");
  }

  /// <summary>
  /// The same shape with the consumer's origin-position fill running every cycle, as it does in a real service: the fill
  /// asks the origin for the positions of the events held without one, which places them, and the window can then
  /// decide. Records whether the fill alone gets the missing event asked for.
  /// </summary>
  [Test]
  public async Task AnEventMissingFromAnUndecidedBucket_IsAskedForOnceThePositionFillPlacesTheOthersAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true,
      configure: o => o.MaxAuditWindowSequences = 10);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync([.. ids.Where((_, i) => i != LOST)], withSequence: false);
    await h.CheckpointAsync();

    for (var cycle = 0; cycle < 8; cycle++) {
      _ = await h.RunConsumerPositionFillAsync();
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    var unpositioned = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s AND origin_commit_sequence IS NULL", ("s", stream));
    await Assert.That(await h.ConsumerHoldsAsync(ids[LOST])).IsTrue()
      .Because($"the fill placed the held events ({unpositioned} still without a position), so the window can decide and the "
        + $"loss is repaired (seal {await h.SealAsync()}, repair requests {h.Tally().RepairRequests})");
  }
}
