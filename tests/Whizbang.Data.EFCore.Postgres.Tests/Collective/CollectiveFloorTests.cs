// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// Floor advancement (#3028 D4, E10, bounds row 9): a record's stamps are kept while a replay can start below them. A
/// prefix archived but still readable moves no floor, since a rewind reads through it; deleting the archive does. The
/// stamps archived with the deleted history go with it when the floor has passed them; a hot stamp the floor passes later,
/// as snapshot retention drops the snapshots below it, is taken by the bounded prune step.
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
    var count = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope(), Value = 3 });
    var credit7 = await h.AppendAsync(a, new StampCredited(a, 7m));
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, credit5);
    await h.ApplyAsync(count);
    await h.FoldAsync(a, credit7);
    await h.ArchivePrefixAsync(a, 2);

    var whileReadable = await CollectivePhases.PruneStampsAsync(h, budget: 1000);
    await h.Archive().DeleteAsync(a);
    var afterDeletion = await h.StampsAsync(a);
    // Snapshot retention keeps the latest: the snapshot at the credit of 5, taken before the count, goes.
    await h.ExecuteAsync("DELETE FROM wh_perspective_snapshots WHERE stream_id = @s AND snapshot_event_id = @e", ("s", a), ("e", credit5));
    var pruned = await CollectivePhases.PruneStampsAsync(h, budget: 1000);

    await Assert.That(whileReadable).IsEqualTo(0L).Because("a rewind still reads through the archived prefix, below the stamps");
    await Assert.That(afterDeletion.Select(s => s.CollectiveId)).IsEquivalentTo([count])
      .Because("the bonus's stamp was archived with its anchor and the floor has passed it, so it went with the archive");
    await Assert.That(pruned).IsEqualTo(1L).Because("the snapshot at the credit of 7 holds the count: nothing can start below it");
    await Assert.That(await h.StampsAsync(a)).IsEmpty();
    await Assert.That((await h.FieldAsync(a, "Bonus"), await h.FieldAsync(a, "Counter"))).IsEqualTo(("10", "3"))
      .Because("pruning a stamp never changes the record");
  }
}
