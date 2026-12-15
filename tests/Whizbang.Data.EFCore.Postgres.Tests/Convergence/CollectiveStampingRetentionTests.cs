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
/// Collective stamping in the convergence harness, the design scenarios H16 to H30 (#3028 section 8): stamps across
/// archives, floors and purges, the sink and the runner meeting on one record, retention gates, mixed fleets, tenants,
/// reaps, blue-green rebuilds and legacy collectives. Each asserts the read-model verdict at quiescence and the stamps or
/// gates its mechanism leaves. Written RED in phase 0.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard8")]
public class CollectiveStampingRetentionTests {
  // H16, E10: the anchor is archived with a prefix; a rewind reads through the archive and folds the stamp.
  [Test]
  public async Task H16_AnchorArchivedByPrefix_ARewindThroughTheArchiveFoldsTheStampAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, credit5);

    await h.ArchivePrefixAsync(a, 2);
    await h.RewindAsync(a, credit5);

    await Assert.That((await h.FieldAsync(a, "Balance"), await h.FieldAsync(a, "Bonus"))).IsEqualTo(("105", "10"));
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, bonus))).IsEquivalentTo(new[] { events[^1] })
      .Because("the stamp stays while a replay can still start below the archive point");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H17, E10, E11: the anchor's history is purged below a floor snapshot; the prune refuses stamps above the floor.
  [Test]
  public async Task H17_AnchorPurgedBelowAFloorSnapshot_ThePruneRefusesAboveTheFloorAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    var later = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope() });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, credit5);
    await h.ApplyAsync(later);

    // The history through the bonus's anchor is archived and the archive deleted: the floor is the snapshot at the credit of 5.
    // Stamps are archived with their data (the owner's decision of 2026-12-14, D4 option a): the bonus's stamp left with its
    // anchor's history, and the deletion takes it, being below the floor.
    var stampsBefore = await h.StampsAsync(a);
    await h.ArchivePrefixAsync(a, 2);
    await h.Archive().DeleteAsync(a);
    var afterDeletion = await h.StampsAsync(a);
    var pruned = await CollectivePhases.PruneStampsAsync(h, budget: 1000);

    await Assert.That(stampsBefore.Count).IsEqualTo(2).Because("stamped: both collectives stamped the row");
    await Assert.That(afterDeletion.Select(s => s.CollectiveId).ToList()).IsEquivalentTo([later])
      .Because("only the bonus's stamp is anchored below the floor, and it went with the archive");
    await Assert.That(pruned).IsEqualTo(0L);
    await Assert.That((await h.StampsAsync(a)).Select(s => s.CollectiveId).ToList()).IsEquivalentTo([later])
      .Because("the count's stamp is above the floor and the prune refuses it");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H18, E12: a queued collective is not folded by a rewind that runs meanwhile; the sink then applies it once.
  [Test]
  public async Task H18_QueuedCollectiveWhileARewindRuns_ThenTheSinkApplies_AppliedOnceAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.FoldAsync(a, events);
    await h.QueueAsync(bonus);
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.RewindAsync(a, credit5);
    var rewound = await h.FieldAsync(a, "Bonus");
    await h.ApplyAsync(bonus);

    await Assert.That(rewound).IsEqualTo("0").Because("the queued bonus is undecided for the row: no replay folds it");
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("10").Because("the sink applied it");
    await Assert.That((await h.StampsAsync(a, bonus)).Count).IsEqualTo(1);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H19, E13: an earlier release applied one batch unstamped; the apply is marked partial and falls back to the legacy rule.
  [Test]
  public async Task H19_MixedFleet_OneBatchAppliedByTheEarlierRelease_MarksTheApplyPartialAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });

    // The earlier release's batch: the first row updated and the record moved past it, with no stamp and no stamping mark.
    await h.ExecuteAsync(
      $"UPDATE {h.AccountTable} SET data = jsonb_set(data, '{{Bonus}}', to_jsonb(10)), version = version + 1 WHERE id = @r",
      ("r", rows[0]));
    await h.ExecuteAsync(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at) " +
      "SELECT @e, entry_key, @r, false, now() FROM (VALUES (@k)) v(entry_key)",
      ("e", bonus), ("r", rows[0]), ("k", StampEntryKeys.BONUS));
    await h.ApplyAsync(bonus);

    await Assert.That(await h.ApplyRecordAsync(bonus, "stamped", StampEntryKeys.BONUS)).IsEqualTo("false")
      .Because("a gap between the record's position and its stamped position marks the apply partial: legacy as a whole");
    foreach (var row in rows) {
      await Assert.That(await h.FieldAsync(row, "Bonus")).IsEqualTo("10");
    }
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H20, E20: the runner and the sink meet on one record, in both orders, fixed by a held row lock. The stamp's anchor is
  // the live order.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task H20_RunnerAndCollectiveOnOneRow_BothInterleavings_TheStampAnchorIsTheLiveOrderAsync(bool collectiveFirst) {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);

    Task first;
    Task second;
    await using (await h.HoldRowAsync(a)) {
      first = collectiveFirst ? h.ApplyAsync(reset) : h.FoldAsync(a, credit5);
      await h.WaitForLockWaitersAsync(1, first);
      second = collectiveFirst ? h.FoldAsync(a, credit5) : h.ApplyAsync(reset);
      await h.WaitForLockWaitersAsync(2, first, second);
    }
    await first;
    await second;

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo(collectiveFirst ? "5" : "0")
      .Because("the control: live order is the order the held lock released the two writers in");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, reset)))
      .IsEquivalentTo(new[] { collectiveFirst ? events[^1] : credit5 });
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H21, E14, D8: a collective's stream cannot lose its history while a stamp depends on it; a replay that cannot read a
  // payload it needs fails and names it.
  [Test]
  public async Task H21_CollectiveStreamPurgeWithLiveStamps_IsRefused_AndADeletedArchiveIsReportedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var bonusId = await h.AppendCollectiveAsync(bonus);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonusId);

    await h.ArchiveWholeAsync(bonus.StreamId);
    var deleted = await h.Archive().DeleteAsync(bonus.StreamId);

    await Assert.That(deleted).IsEqualTo(0L).Because("the archive of a collective stream whose apply holds stamps is never deleted");
    await Assert.That(async () => await CollectivePhases.PurgeCollectiveStreamAsync(h, bonus.StreamId))
      .Throws<InvalidOperationException>().Because("an operator purge is refused, naming the apply");
  }

  // H22, E15: a blue-green rebuild folds the same stamps as live, so the new table equals the old.
  [Test]
  public async Task H22_BlueGreenRebuild_TheNewTableEqualsTheOldAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.FoldAsync(a, events);
    await h.FoldAsync(a, credit5);
    await h.ApplyAsync(reset);
    var live = await h.LivesAsync(a);

    var result = await h.Services.GetRequiredService<IPerspectiveRebuilder>()
      .RebuildBlueGreenAsync(CollectiveHarness.ACCOUNTS, CancellationToken.None);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "the rebuild succeeds");
    await Assert.That(await h.LivesAsync(a)).IsEquivalentTo(live).Because("the rebuilt table folds the stamps live recorded");
  }

  // H23, E16: a record written without a commit sequence in its metadata (the Dapper store's shape) has its anchor removed;
  // the fallback places the decision by the collective's own commit sequence.
  [Test]
  public async Task H23_RowWithoutACommitSequence_AnchorRemoved_FallsBackToTheCollectivesPositionAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ExecuteAsync($"UPDATE {h.AccountTable} SET metadata = metadata - 'CommitSequence' WHERE id = @s", ("s", a));
    await h.ApplyAsync(reset);
    var before = await h.StampsAsync(a, reset);

    await h.RemoveEventAsync(a, events[^1]);
    await CollectivePhases.HistoryChangedAsync(h, a, events[^2]);

    await Assert.That(CollectiveHarness.Anchors(before)).IsEquivalentTo(new[] { events[^1] })
      .Because("stamped: at the credit of 5, with no commit sequence to record");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, reset))).IsEquivalentTo(new[] { events[^2] })
      .Because("placed by the reset's own commit sequence: after the credit of 100");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H24, E17: erasing a stamped stream removes its stamps, and no replay errs.
  [Test]
  public async Task H24_ErasureOfAStampedStream_RemovesItsStampsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    var before = await h.StampsAsync(a);

    var erased = await h.AppendAsync(a, new StampErased(a));
    await h.FoldAsync(a, erased);
    await h.ArchiveWholeAsync(a);
    await h.Archive().DeleteAsync(a);

    await Assert.That(before.Count).IsEqualTo(1).Because("stamped: the bonus stamped the row");
    await Assert.That(await h.StampsAsync(a)).IsEmpty().Because("the stamps go with the erased stream");
  }

  // H25, E18: two tenants; a collective of one reaches only that tenant's records.
  [Test]
  public async Task H25_TwoTenants_ACollectiveOfOne_ReachesOnlyItsRecordsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (ours, _) = await h.OpenRowsInIdOrderAsync(1);
    var (theirs, _) = await h.OpenRowsInIdOrderAsync(1, "tenant-b");
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);

    await Assert.That(await h.FieldAsync(ours[0], "Bonus")).IsEqualTo("10");
    await Assert.That(await h.FieldAsync(theirs[0], "Bonus")).IsEqualTo("0");
    await Assert.That((await h.StampsAsync(ours[0])).Count).IsEqualTo(1);
    await Assert.That(await h.StampsAsync(theirs[0])).IsEmpty();
    var verdict = await h.VerdictAsync(ours[0], theirs[0]);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H26, E19, D15: a short-retention record stamps (no opt-out). The owner's decision (2026-12-14): an eviction keeps the
  // record's stamps. Its events are still stored, so the wake rebuilding it from the kept snapshot, and a rebuild from the
  // start, fold them; stamps go only once the history below them is gone (the archive deleted, or an ephemeral reap).
  [Test]
  public async Task H26_EvictedRow_KeepsItsStamps_ForTheReplaysItsHistoryStillAllowsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonus);
    var before = await h.StampsAsync(a);

    await h.EvictAsync(a);

    await Assert.That(before.Count).IsEqualTo(1).Because("every model stamps");
    await Assert.That(await h.StampsAsync(a)).IsEquivalentTo(before)
      .Because("the eviction leaves the history, so the replays it allows still need the stamps");
  }

  // H27, E21, D7 changed: a record archived and restored under Archive, or dropped and rebuilt under Drop, takes the
  // collectives applied while it was away, and both policies give the same record.
  [Test]
  [Arguments(ArchivedStreamRowPolicy.Archive)]
  [Arguments(ArchivedStreamRowPolicy.Drop)]
  public async Task H27_RowArchivedAndRestored_UnderArchiveOrDrop_BothCatchUpAsync(ArchivedStreamRowPolicy policy) {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(policy);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);

    await h.ReturnAsync(a, policy);

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("0")
      .Because("the reset applied while the record was away is caught up at the point it left");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H28, E26, D14: two backends stamp one record; the stamp order follows the order the record versions were written,
  // which holds only with a sequence that hands numbers out one at a time.
  [Test]
  public async Task H28_TwoBackendsStampingOneRow_TheOrderHoldsWithCacheOneAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var first = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var second = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 1m });
    await h.FoldAsync(a, events);

    Task one;
    Task two;
    await using (await h.HoldRowAsync(a)) {
      one = h.ApplyAsync(first);
      await h.WaitForLockWaitersAsync(1, one);
      two = h.ApplyAsync(second);
      await h.WaitForLockWaitersAsync(2, one, two);
    }
    await one;
    await two;

    await Assert.That(await h.ScalarAsync<long>(
        "SELECT COALESCE(max(cache_size), 0) FROM pg_sequences WHERE sequencename LIKE 'wh_collective_stamp%'"))
      .IsEqualTo(1L).Because("the stamp sequence is CACHE 1");
    await Assert.That((await h.StampsAsync(a)).Select(s => s.CollectiveId).ToList())
      .IsEquivalentTo(new[] { first, second }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the first writer's stamp has the lower seq");
  }

  // H29, I6, D5: a collective applied before stamping is settled once, after a dry run counts what would change.
  [Test]
  public async Task H29_LegacyCollectiveAppliedBeforeTheFloor_SettledAfterADryRunCount_RowsAgreeAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.FoldAsync(a, events);
    await h.FoldAsync(a, credit5);
    await h.ApplyAsync(reset);
    // Applied as an earlier release applied it: no stamps, no stamping state.
    if (await h.TableExistsAsync("wh_collective_stamps")) {
      await h.ExecuteAsync("DELETE FROM wh_collective_stamps");
    }

    var counted = await CollectivePhases.SettleLegacyAsync(h, dryRun: true);
    var settled = await CollectivePhases.SettleLegacyAsync(h, dryRun: false);

    await Assert.That(counted).IsEqualTo(1L).Because("the dry run counts the one row whose live value differs from the settled result");
    await Assert.That(settled).IsEqualTo(1L);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H30, E29: a re-decision below a snapshot invalidates it; the rewind deletes the snapshots above its start.
  [Test]
  public async Task H30_SnapshotAboveAReDecisionPoint_IsDeletedByTheRewindAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    var credit7 = await h.AppendAsync(a, new StampCredited(a, 7m));
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    await h.FoldAsync(a, credit7);
    var stale = await h.ScalarAsync<string>(
      "SELECT snapshot_data::text FROM wh_perspective_snapshots WHERE stream_id = @s AND snapshot_event_id = @e",
      ("s", a), ("e", credit7));
    var before = await h.StampsAsync(a, reset);

    var closed = await h.AppendAsync(a, new StampStatusSet(a, "Closed"));
    await h.PlaceAtVersionAsync(closed, 1000);
    await h.PlaceAtVersionAsync(credit7, 5);
    await h.PlaceAtVersionAsync(events[^1], 4);
    await h.PlaceAtVersionAsync(closed, 3);
    await CollectivePhases.HistoryChangedAsync(h, a, closed);

    await Assert.That(before.Count).IsEqualTo(1).Because("stamped: the reset reached the row");
    await Assert.That(await h.ScalarAsync<long>(
        "SELECT count(*) FROM wh_perspective_snapshots WHERE stream_id = @s AND snapshot_data::text = @d", ("s", a), ("d", stale!)))
      .IsEqualTo(0L).Because("the snapshot that held the reset is above the re-decision and is gone");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("112");
  }
}

/// <summary>The apply records' entry keys of the stamping handlers.</summary>
internal static class StampEntryKeys {
  /// <summary>The account bonus handler's entry key.</summary>
  public const string BONUS =
    "Whizbang.Data.EFCore.Postgres.Tests.Convergence.StampCollectiveHandlers.Bonus:"
    + "Whizbang.Data.EFCore.Postgres.Tests.Convergence.StampAccount";
}
