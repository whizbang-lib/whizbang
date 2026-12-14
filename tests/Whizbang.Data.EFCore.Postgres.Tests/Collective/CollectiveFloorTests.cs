// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// Floor advancement (#3028 D4, E10, bounds row 9): a record's stamps are kept while a replay can start below them. A
/// prefix archived but still readable moves no floor, since a rewind reads through it; deleting the archive does, and the
/// stamps below the new floor become prunable. The deletion itself prunes nothing: the bounded prune step takes them.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1360_ACollectiveStreamKeepsItsHistoryWhileStampsNeedIt.sql</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard8")]
public class CollectiveFloorTests {
  [Test]
  public async Task AnArchiveDeletion_MakesTheRowsStampsPrunableAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, credit5);
    await h.ArchivePrefixAsync(a, 2);

    var whileReadable = await CollectivePhases.PruneStampsAsync(h, budget: 1000);
    await h.Archive().DeleteAsync(a);
    var afterDeletion = (await h.StampsAsync(a)).Count;
    var pruned = await CollectivePhases.PruneStampsAsync(h, budget: 1000);

    await Assert.That(whileReadable).IsEqualTo(0L).Because("a rewind still reads through the archived prefix, below the stamp");
    await Assert.That(afterDeletion).IsEqualTo(1).Because("the deletion moves the floor; the prune step takes what is below it");
    await Assert.That(pruned).IsEqualTo(1L).Because("the snapshot at the credit of 5 holds the bonus: nothing can start below it");
    await Assert.That(await h.StampsAsync(a)).IsEmpty();
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("10").Because("pruning a stamp never changes the record");
  }
}
