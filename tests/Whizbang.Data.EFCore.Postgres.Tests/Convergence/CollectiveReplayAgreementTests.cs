// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The repros of #3030, #3031 and #3032 as an operator meets them: several records at once, one rebuild of all of them in
/// place, one blue-green, a rewind of each from its start and from its snapshots, and a restore, every one giving the
/// record live left. The records of one rebuild fold the same collectives, so one that took another's value shows here
/// too.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard7")]
public class CollectiveReplayAgreementTests {
  // #3030, both repros, on two records of one tenant under the same two collectives: the first record had folded its later
  // credit when each reset reached it (the sink late), the second had not (the runner late). Fixed by the stamps (#3028,
  // 9b1d9166a): a replay folds each collective at the event the record had folded when the collective reached it.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Issue3030_SinkLateAndRunnerLateRecords_RebuiltTogetherOrRewound_KeepWhatLiveLeftAsync(bool blueGreen) {
    await using var h = await CollectiveHarness.CreateAsync();
    var (sinkLate, first) = await h.OpenCreditedAsync(100m);
    var (runnerLate, second) = await h.OpenCreditedAsync(100m);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    var count = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope(), Value = 7, Mark = "seven" });
    var firstCredit = await h.AppendAsync(sinkLate, new StampCredited(sinkLate, 5m));
    var secondCredit = await h.AppendAsync(runnerLate, new StampCredited(runnerLate, 5m));
    await h.FoldAsync(sinkLate, first);
    await h.FoldAsync(runnerLate, second);
    await h.FoldAsync(sinkLate, firstCredit);
    await h.ApplyAsync(reset);
    await h.ApplyAsync(count);
    await h.FoldAsync(runnerLate, secondCredit);
    await Assert.That((await h.FieldAsync(sinkLate, "Balance"), await h.FieldAsync(runnerLate, "Balance"))).IsEqualTo(("0", "5"))
      .Because("the control: one record was reset after its credit of 5, the other before it");
    var live = (await h.LivesAsync(sinkLate), await h.LivesAsync(runnerLate));

    var rebuilder = h.Services.GetRequiredService<IPerspectiveRebuilder>();
    var rebuilt = blueGreen
      ? await rebuilder.RebuildBlueGreenAsync(CollectiveHarness.ACCOUNTS, CancellationToken.None)
      : await rebuilder.RebuildStreamsAsync(CollectiveHarness.ACCOUNTS, [sinkLate, runnerLate], new RebuildOrigin(), CancellationToken.None);

    await Assert.That(rebuilt.Success).IsTrue().Because(rebuilt.Error ?? "the rebuild succeeds");
    await Assert.That(rebuilt.StreamsProcessed).IsEqualTo(2);
    await Assert.That(await h.LivesAsync(sinkLate)).IsEquivalentTo(live.Item1);
    await Assert.That(await h.LivesAsync(runnerLate)).IsEquivalentTo(live.Item2);
    var verdict = await h.VerdictAsync(sinkLate, runnerLate);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.RewoundSnapshots).IsGreaterThan(0).Because("the control: a rewind started from a snapshot too");
  }

  // #3031: a collective whose stream was archived whole is read by a rebuild that asks for no archived data; its archive is
  // not deleted while the record depends on it; and with the archive gone all the same, neither a rewind nor a rebuild
  // reports success, and the record stays as live left it. Fixed by the retention gate (dcb1ae87d) and the reads and loss
  // reports of 9b1d9166a and 2f773289c.
  [Test]
  public async Task Issue3031_ACollectiveStreamArchivedWhole_IsReadByADefaultRebuild_AndItsLossIsNeverASuccessAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var reset = new StampReset { Scope = CollectiveHarness.Scope(), To = 0m };
    var resetId = await h.AppendCollectiveAsync(reset);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(resetId);
    var live = await h.LivesAsync(a);
    var rebuilder = h.Services.GetRequiredService<IPerspectiveRebuilder>();
    await h.ArchiveWholeAsync(reset.StreamId);

    var read = await rebuilder.RebuildStreamsAsync(CollectiveHarness.ACCOUNTS, [a], new RebuildOrigin(), CancellationToken.None);
    var afterRead = await h.LivesAsync(a);
    var deleted = await h.Archive().DeleteAsync(reset.StreamId);
    await h.DeleteArchiveAroundTheGateAsync(reset.StreamId);
    var lost = await rebuilder.RebuildStreamsAsync(CollectiveHarness.ACCOUNTS, [a], new RebuildOrigin(), CancellationToken.None);

    await Assert.That(read.Success).IsTrue().Because(read.Error ?? "the rebuild succeeds");
    await Assert.That(afterRead).IsEquivalentTo(live).Because("a default rebuild reads archived collective streams (D12)");
    await Assert.That(deleted).IsEqualTo(0L).Because("the archive is kept while the record's stamp needs it");
    await Assert.That(lost.Success).IsFalse().Because("a rebuild that cannot read the reset does not report success");
    await Assert.That(async () => await h.RewindAsync(a, events[0])).Throws<InvalidOperationException>();
    await Assert.That(await h.LivesAsync(a)).IsEquivalentTo(live).Because("and leaves the record as it was");
  }

  // #3032: a record archived with its row takes, on its return, every collective applied while it was away, at the point it
  // left, and then equals its rewinds and its rebuild; Archive and Drop end with the same record. Fixed by the catch-up at a
  // return (#3028 A.7).
  [Test]
  public async Task Issue3032_ARestoredRecord_TakesTheCollectivesItMissed_AndBothRowPoliciesGiveTheSameRecordAsync() {
    var records = new List<string>();
    foreach (var policy in new[] { ArchivedStreamRowPolicy.Archive, ArchivedStreamRowPolicy.Drop }) {
      await using var h = await CollectiveHarness.CreateAsync();
      await h.SetRowPolicyAsync(policy);
      var (a, events) = await h.OpenCreditedAsync(100m);
      await h.FoldAsync(a, events);
      await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 3m }));
      await h.ArchiveWholeAsync(a);
      await h.ApplyAsync(await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m }));
      await h.ApplyAsync(await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope(), Value = 9, Mark = "nine" }));

      await h.ReturnAsync(a, policy);
      await h.FoldAsync(a, await h.AppendAsync(a, new StampCredited(a, 5m)));

      var verdict = await h.VerdictAsync(a);
      await Assert.That(verdict.Converges).IsTrue().Because($"{policy}: {verdict}");
      records.Add($"{await h.FieldAsync(a, "Balance")} {await h.FieldAsync(a, "Bonus")} {await h.FieldAsync(a, "Counter")}");
    }

    await Assert.That(records).IsEquivalentTo(["5 3 9", "5 3 9"])
      .Because("the bonus from before it left, the reset and the count from while it was away, and the credit after its return");
  }
}
