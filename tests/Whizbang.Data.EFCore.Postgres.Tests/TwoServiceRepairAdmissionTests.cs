// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census finding SEAL-J (repair admission pacing), across two services (<see cref="TwoServiceHarness"/>): an audit
/// admits at most <see cref="StreamIntegrityOptions.MaxAutoRepairRequestsPerAudit"/> (25) new deficit buckets to the repair
/// drain and defers the rest to a later audit, even when the drain is empty. Nothing records the deferred buckets
/// between audits, so B divergent buckets take B / 25 audits (hourly by default) to enter repair, and the seal waits the
/// whole time: about 92 hours for the 2,300-bucket backfill on the census, with the drain backlog at 0 to 150 of 10,000.
/// </summary>
/// <remarks>
/// Sixty streams each lost one event; the drain is idle. Passes only when, after two audits each followed by a drain
/// pass, every lost event is stored (admission follows the drain's free room, not a fixed 25). The first audit's repairs
/// are the positive control: the loss is found and repaired, only paced.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityCheckpoint.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceRepairAdmissionTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.JobArchitectureChanged, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int STREAMS = 60;

  [Test]
  public async Task WithAnIdleDrain_SixtyDivergentBuckets_AreAllRepairedWithinTwoAuditsAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true);
    var lost = new List<Guid>();
    for (var s = 0; s < STREAMS; s++) {
      var stream = (Guid)TrackedGuid.New();
      var ids = await h.EmitAsync(new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD), new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD));
      await h.DeliverAsync([ids[0]]);
      lost.Add(ids[1]);
    }
    await h.CheckpointAsync();

    var repairedPerAudit = new List<int>();
    for (var audit = 0; audit < 2; audit++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
      var held = 0;
      foreach (var id in lost) {
        held += await h.ConsumerHoldsAsync(id) ? 1 : 0;
      }
      repairedPerAudit.Add(held);
    }

    await Assert.That(repairedPerAudit[0]).IsGreaterThan(0).Because("positive control: the first audit found and repaired losses");
    await Assert.That(repairedPerAudit[^1]).IsEqualTo(STREAMS)
      .Because($"the drain is idle, so admission is bounded by its free room, not a fixed {new StreamIntegrityOptions().MaxAutoRepairRequestsPerAudit} "
        + $"per audit; repaired after each audit: {string.Join(", ", repairedPerAudit)} of {STREAMS}");
  }
}
