// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2931 on the REAL shape logs of live audits showed, across two services (<see cref="TwoServiceHarness"/>), scaled by ten:
/// one audit's drill-down is SEVERAL comparisons (pages of at most <see cref="StreamIntegrityOptions.MaxDigestsPerManifest"/>
/// digests), each with 40 to 49 divergent buckets, while the repair drain is idle. The admission limit applied per
/// comparison, so each page admitted 25 and deferred the rest, and the backfill entered repair a few dozen buckets per audit.
/// </summary>
/// <remarks>
/// 300 streams of one tenant, 250 of them short one event, pages of 50 (scaled from 500). Passes only when one audit admits
/// every divergent bucket while the drain has room, and when, with the drain's bound (scaled from 10,000) below the set,
/// exactly the bound is admitted and the excess deferred. The drain then repairs everything it admitted.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceRepairAdmissionRealShapeTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.JobArchitectureImported, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int STREAMS = 300;
  private const int SHORT = 250;
  private const int PAGE = 50;

  [Test]
  [Arguments(10_000, SHORT)]   // the drain has room for the whole set: one audit admits all of it
  [Arguments(100, 100)]        // the drain's bound is below the set: exactly the bound is admitted, the excess deferred
  public async Task OneAuditOfManyPages_AdmitsEveryDivergentBucketTheDrainHasRoomForAsync(int backlogBound, int admitted) {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true,
      configure: o => {
        o.MaxDigestsPerManifest = PAGE;
        o.MaxRepairDrainBacklog = backlogBound;
      });
    var emits = new List<TwoServiceEmit>();
    for (var s = 0; s < STREAMS; s++) {
      var stream = (Guid)TrackedGuid.New();
      emits.Add(new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD));
      emits.Add(new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD));
    }
    var ids = await h.EmitAsync([.. emits]);
    var lost = new List<Guid>();
    var delivered = new List<Guid>();
    for (var s = 0; s < STREAMS; s++) {
      delivered.Add(ids[2 * s]);
      if (s % 6 == 5) {
        delivered.Add(ids[(2 * s) + 1]);   // one stream in six is whole, spread over every page
      } else {
        lost.Add(ids[(2 * s) + 1]);
      }
    }
    await h.DeliverAsync(delivered);
    await Assert.That(lost.Count).IsEqualTo(SHORT).Because("precondition: 250 of 300 streams are short one event");
    await h.CheckpointAsync();

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    var recorded = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_integrity_ledger WHERE is_deficit AND stream_id <> '00000000-0000-0000-0000-000000000000'");
    await Assert.That(recorded).IsEqualTo((long)admitted)
      .Because($"the drill-down spans {STREAMS / PAGE} pages of about {SHORT * PAGE / STREAMS} divergent buckets; admission follows "
        + $"the drain's free room ({backlogBound}), not a share per page");

    for (var pass = 0; pass < 10; pass++) {
      await h.RunConsumerDrainAsync();
    }
    var held = 0;
    foreach (var id in lost) {
      held += await h.ConsumerHoldsAsync(id) ? 1 : 0;
    }
    await Assert.That(held).IsEqualTo(admitted).Because("the drain repairs every bucket the audit admitted, and only those");
  }
}
