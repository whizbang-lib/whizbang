// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Collective coverage of absent records in the convergence harness (#3028 addendum E.1: H31, H32, H36 to H38, H44 to H52):
/// a collective reaches its whole dataset, so a record archived, dropped or evicted while it applies takes it when it
/// returns, decided at the point it left, unless the recorded coverage skips that state. One absence record per absence,
/// never one per apply. Written RED in phase 0.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard10")]
public class CollectiveCoverageAbsenceTests {
  // H31, A.7: three applies while the record is archived; caught up at the departure anchor, in apply order; Archive and
  // Drop agree.
  [Test]
  [Arguments(ArchivedStreamRowPolicy.Archive)]
  [Arguments(ArchivedStreamRowPolicy.Drop)]
  public async Task H31_ArchivedRowRestoredAfterThreeApplies_CaughtUpAtTheDepartureAnchorAsync(ArchivedStreamRowPolicy policy) {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(policy);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var applies = new[] {
      await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m }),
      await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 1m }),
      await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 5m }),
    };
    foreach (var apply in applies) {
      await h.ApplyAsync(apply);
    }
    var openWhileAway = await h.AbsencesAsync(a, openOnly: true);

    await h.ReturnAsync(a, policy);

    await Assert.That((await h.FieldAsync(a, "Balance"), await h.FieldAsync(a, "Bonus"))).IsEqualTo(("1", "5"))
      .Because("bonus 10, reset to 1, bonus 5, folded in apply order");
    await Assert.That(openWhileAway).IsEqualTo(1L).Because("one absence record while away, whatever the applies since");
    var stamps = await h.StampsAsync(a);
    await Assert.That(stamps.Select(s => s.CollectiveId).ToList()).IsEquivalentTo(applies, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(CollectiveHarness.Anchors(stamps).Distinct().ToList()).IsEquivalentTo([events[^1]])
      .Because("every catch-up stamp anchors at the event the record left on");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H32: H31 with archived rows skipped by the consumer's default: nothing is caught up, and everything agrees.
  [Test]
  public async Task H32_ArchivedRowsSkipped_NothingIsCaughtUp_AndAllAgreeAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => d.ArchivedRows = AbsentRowTreatment.Skip));
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 1m });
    await h.ApplyAsync(reset);

    await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("100");
    await Assert.That(await h.StampsAsync(a)).IsEmpty();
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(await h.RecordedOptionAsync(reset, "ArchivedRows") is "Skip" or "3").IsTrue()
      .Because("the apply records the coverage it ran with");
  }

  // H36: an append to a stream archived whole starts a new generation; the pending applies fold before the new event.
  [Test]
  public async Task H36_NewGenerationAppend_PendingAppliesFoldBeforeTheNewEventAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.SetAppendPolicyAsync(a, AppendToArchivedPolicy.NewGeneration);
    await h.ArchiveWholeAsync(a);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);

    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.DrainRewindsAsync();
    await h.FoldAsync(a, credit5);
    await h.DrainRewindsAsync();

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("5").Because("the reset folds before the new generation's credit");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, reset))).IsEquivalentTo([events[^1]]);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H37: an append to an archived stream under AutoRestore restores it inline, in the awaited write's own call, and the
  // write lands: never refused. The records the archive moved out return with the restore, and the catch-up runs before
  // the appended credit folds.
  [Test]
  public async Task H37_AutoRestoreInline_CatchesUpBeforeTheAppendedWriteFoldsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.SetAppendPolicyAsync(a, AppendToArchivedPolicy.AutoRestore);
    await h.ArchiveWholeAsync(a);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);

    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.DrainRewindsAsync();
    await h.FoldAsync(a, credit5);
    await h.DrainRewindsAsync();

    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_event_archive WHERE stream_id = @s", ("s", a))).IsEqualTo(0L)
      .Because("the control: the append restored the stream inline, so nothing of it is left in the archive");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("5").Because("the reset is caught up before the credit folds");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H38: a record evicted by row retention and woken by an event; collectives applied meanwhile are caught up before the
  // waking event under Defer, and never under Skip.
  [Test]
  [Arguments(AbsentRowTreatment.Defer)]
  [Arguments(AbsentRowTreatment.Skip)]
  public async Task H38_EvictedRowWokenByAnEvent_CaughtUpBeforeTheWakingEvent_OrNotAsync(AbsentRowTreatment evicted) {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => d.EvictedRows = evicted));
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.EvictAsync(a);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);

    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.FoldAsync(a, credit5);
    await h.DrainRewindsAsync();

    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo(evicted == AbsentRowTreatment.Defer ? "10" : "0");
    await Assert.That((await h.StampsAsync(a, bonus)).Count).IsEqualTo(evicted == AbsentRowTreatment.Defer ? 1 : 0);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H44, bounds row 6: more pending applies than one catch-up rewind folds; several rewinds give the same record.
  [Test]
  public async Task H44_MorePendingAppliesThanTheCap_CatchUpInSeveralRewinds_ToTheSameRowAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => d.MaxCatchUpAppliesPerRewind = 2));
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    for (var i = 0; i < 5; i++) {
      await h.ApplyAsync(await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope(), Value = i + 1, Mark = new string('+', i + 1) }));
    }

    await h.RestoreAsync(a);
    var rewinds = 0;
    while (await h.DrainRewindsAsync() is var ran && ran > 0) {
      rewinds += ran;
    }

    await Assert.That(rewinds).IsEqualTo(3).Because("five pending applies at two a rewind take three catch-up rewinds");
    await Assert.That(await h.FieldAsync(a, "Counter")).IsEqualTo("5");
    await Assert.That(await h.FieldAsync(a, "Marks")).IsEqualTo("+++++");
    await Assert.That((await h.StampsAsync(a)).Count).IsEqualTo(5);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H45, F3: a restore storm beyond one cycle's budget; a caller waiting on the perspective waits for the catch-up.
  [Test]
  public async Task H45_RestoreStorm_SpreadOverCycles_AndAWaiterWaitsForTheCatchUpAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => d.MaxCatchUpAppliesPerRewind = 1));
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    foreach (var row in rows) {
      await h.ArchiveWholeAsync(row);
    }
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var count = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope() });
    await h.ApplyAsync(bonus);
    await h.ApplyAsync(count);

    foreach (var row in rows) {
      await h.RestoreAsync(row);
    }
    var flaggedAfterRestore = await h.ScalarAsync<long>(
      "SELECT count(*) FROM wh_perspective_cursors WHERE stream_id = ANY(@s) AND (status & 32) <> 0", ("s", rows));
    while (await h.DrainRewindsAsync() > 0) {
      // Each pass folds at most one pending apply per row; a row with more re-flags itself from the same point.
    }

    foreach (var row in rows) {
      await Assert.That(await h.FieldAsync(row, "Bonus")).IsEqualTo("10");
      await Assert.That(await h.FieldAsync(row, "Counter")).IsEqualTo("1");
    }
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(flaggedAfterRestore).IsEqualTo(3L)
      .Because("each restore flags its record, and the perspective sync awaiter treats a flagged record as not yet current");
  }

  // H46, A.8: two tenants' records restored; only the restored tenant's applies are caught up.
  [Test]
  public async Task H46_TwoTenants_ARestoreInOne_CatchesUpOnlyThatTenantsAppliesAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (ours, _) = await h.OpenRowsInIdOrderAsync(1);
    var (theirs, _) = await h.OpenRowsInIdOrderAsync(1, "tenant-b");
    await h.ArchiveWholeAsync(ours[0]);
    await h.ArchiveWholeAsync(theirs[0]);
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m }));

    await h.ReturnAsync(ours[0], ArchivedStreamRowPolicy.Archive);
    await h.ReturnAsync(theirs[0], ArchivedStreamRowPolicy.Archive);

    await Assert.That(await h.FieldAsync(ours[0], "Bonus")).IsEqualTo("10");
    await Assert.That(await h.FieldAsync(theirs[0], "Bonus")).IsEqualTo("0");
    var verdict = await h.VerdictAsync(ours[0], theirs[0]);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H47, D8, D12: a pending apply's collective stream is archived whole; the catch-up reads it through the archive, and
  // deleting that archive is refused while the apply is pending.
  [Test]
  public async Task H47_APendingAppliesCollectiveStreamArchivedWhole_ReadThroughTheArchive_DeletionRefusedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    await h.ArchiveWholeAsync(rows[1]);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var bonusId = await h.AppendCollectiveAsync(bonus);
    await h.ApplyAsync(bonusId);
    await h.ArchiveWholeAsync(bonus.StreamId);

    var deletedWhilePending = await h.Archive().DeleteAsync(bonus.StreamId);
    // The premise: the bonus left the hot store with its stream's archive and sits above every hot commit sequence, so only
    // a return marked where commit order stands (never the hot rows' highest) catches it up. The harness stamps each event
    // before the next is appended, so this holds every run; a change that shifts the order fails here, not vacuously below.
    await Assert.That(await h.ScalarAsync<bool>(
        "SELECT (SELECT commit_sequence FROM wh_event_archive WHERE event_id = @b) > (SELECT max(commit_sequence) FROM wh_event_store)",
        ("b", bonusId))).IsTrue().Because("the premise: the archived bonus is above every hot row");
    await h.ReturnAsync(rows[1], ArchivedStreamRowPolicy.Archive);

    await Assert.That(deletedWhilePending).IsEqualTo(0L).Because("an open absence below the apply depends on its payload");
    await Assert.That(await h.FieldAsync(rows[1], "Bonus")).IsEqualTo("10").Because("the catch-up read the bonus through the archive");
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H48, A.1: a purge takes the record out of the dataset for good; the new life a Resurrect starts takes no catch-up.
  [Test]
  public async Task H48_PurgeThenResurrect_NoCatchUp_AndThePurgeRemovesTheStampsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var before = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope() });
    var erased = await h.AppendAsync(a, new StampErased(a));
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var recreated = await h.AppendAsync(a, new StampRecreated(a));
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.FoldAsync(a, events);
    await h.ApplyAsync(before);
    var stampedBeforePurge = await h.StampsAsync(a);
    await h.FoldAsync(a, erased);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, recreated, credit5);

    await Assert.That(stampedBeforePurge.Count).IsEqualTo(1).Because("stamped: the count stamped the first life");
    await Assert.That((await h.FieldAsync(a, "Balance"), await h.FieldAsync(a, "Bonus"))).IsEqualTo(("5", "0"));
    await Assert.That(await h.StampsAsync(a)).IsEmpty().Because("the purge deleted the record's stamps; the bonus never reached it");
    await Assert.That(await h.AbsencesAsync(a)).IsEqualTo(0L);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // A.7, phase 4 part 2: under Drop the archive deletes the record and the cursors it parked, so the restore is where the
  // record returns: its absence returns at the event it left on, and a cursor is made for it, flagged for the rewind that
  // makes the record again and catches it up.
  [Test]
  public async Task ARestoreUnderDrop_ReturnsTheDroppedRecord_WithACursorFlaggedForItsCatchUpAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Drop);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);

    await h.RestoreAsync(a);

    await Assert.That(await h.AbsencesAsync(a, openOnly: true)).IsEqualTo(0L).Because("the restore returned the dropped record");
    await Assert.That(await h.ScalarAsync<string>(
        "SELECT (status & 32 <> 0) || ':' || catch_up_pending || ':' || (rewind_trigger_event_id = @e) FROM wh_perspective_cursors "
        + "WHERE stream_id = @s AND perspective_name = @p",
        ("e", events[^1]), ("s", a), ("p", CollectiveHarness.ACCOUNTS)))
      .IsEqualTo("true:true:true").Because("its cursor is made again, flagged to rewind from the event the record left on");
  }

  // A.7, phase 4 part 2: a record its archive moved out before absence records existed has none; its restore records it as
  // having left at the stamping floor (before every stamped apply) and returns it, so the catch-up takes every stamped apply.
  [Test]
  public async Task ARestoredRecordWithNoAbsence_ReturnsAsHavingLeftAtTheStampingFloorAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    await h.ExecuteAsync("DELETE FROM wh_collective_absences WHERE row_id = @r", ("r", a));

    await h.RestoreAsync(a);

    await Assert.That(await h.ScalarAsync<string>(
        "SELECT string_agg(kind || ':' || left_mark || ':' || (returned_mark IS NOT NULL) || ':' || (return_event_id = @e), ',') "
        + "FROM wh_collective_absences WHERE row_id = @r", ("e", events[^1]), ("r", a)))
      .IsEqualTo("2:0:true:true").Because("left at the stamping floor, returned at the stream's last event");
    await Assert.That(await h.ScalarAsync<bool>(
        "SELECT catch_up_pending FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p",
        ("s", a), ("p", CollectiveHarness.ACCOUNTS))).IsTrue();
  }

  // A.7 under load: the commit-order stamper has not reached the reset when the record comes back (a stamper that lags is
  // normal), so the reset has no commit sequence at the return. It can only be newer than the departure, and it is caught up.
  [Test]
  public async Task ACollectiveTheStamperHasNotReachedAtTheReturn_IsStillCaughtUpAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    // As a stamper behind on its work leaves it: committed, applied, with no commit sequence yet.
    await h.ExecuteAsync("UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = @e", ("e", reset));
    await h.ApplyAsync(reset);

    await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);

    await Assert.That(await h.ScalarAsync<bool>("SELECT commit_sequence IS NULL FROM wh_event_store WHERE event_id = @e", ("e", reset)))
      .IsTrue().Because("the premise: the reset was still unstamped when the record returned");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("0").Because("the reset is caught up at the return all the same");
  }

  // H49, A.7: a record archived before absence records existed is treated, on return, as having left at the stamping floor.
  [Test]
  public async Task H49_RowArchivedBeforeTheUpgrade_RestoredAfterStampedApplies_LeftAtTheStampingFloorAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    if (await h.TableExistsAsync("wh_collective_absences")) {
      await h.ExecuteAsync("DELETE FROM wh_collective_absences WHERE row_id = @r", ("r", a));
    }
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);

    await h.ReturnAsync(a, ArchivedStreamRowPolicy.Archive);

    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("10");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H50, D11: an apply dead-lettered while the record is away, before passing it: recovered after the return it reaches the
  // record live; purged, it never does.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task H50_ApplyDeadLetteredWhileTheRowIsAway_RecoveredOrPurgedAsync(bool recovered) {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Archive);
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    await h.ArchiveWholeAsync(rows[2]);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyPartwayAsync(bonus, batches: 1);

    await h.ReturnAsync(rows[2], ArchivedStreamRowPolicy.Archive);
    if (recovered) {
      await h.ApplyAsync(bonus);
    }

    await Assert.That(await h.FieldAsync(rows[0], "Bonus")).IsEqualTo("10").Because("the control: the first batch reached the first row");
    await Assert.That(await h.FieldAsync(rows[2], "Bonus")).IsEqualTo(recovered ? "10" : "0");
    await Assert.That((await h.StampsAsync(rows[0], bonus)).Count).IsEqualTo(1);
    await Assert.That((await h.StampsAsync(rows[2], bonus)).Count).IsEqualTo(recovered ? 1 : 0);
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H51, F1: a stream archived under the Keep policy leaves its record in the table, a live record reached in place.
  [Test]
  public async Task H51_KeepPolicyArchivedRow_IsReachedInPlaceAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(ArchivedStreamRowPolicy.Keep);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.ArchiveWholeAsync(a);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);

    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("10");
    await Assert.That((await h.StampsAsync(a, bonus)).Count).IsEqualTo(1);
    await Assert.That(await h.AbsencesAsync(a)).IsEqualTo(0L).Because("a Keep-policy record never left");
  }

  // H52, D15 changed: every model stamps, and the public API has no way to turn stamping off.
  [Test]
  public async Task H52_EveryModelStamps_AndThePublicApiHasNoOptOutAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    await h.FoldAsync(a, CollectiveHarness.LEDGERS, events);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);

    var optOuts = new[] { typeof(CollectiveApplyForAttribute), typeof(CollectiveDefaults), typeof(CollectiveApplyOptions), typeof(ResolvedCollectiveOptions) }
      .SelectMany(t => t.GetProperties().Select(p => $"{t.Name}.{p.Name}"))
      // The stamp prune's bounds (#3028 D4) size the work that keeps stamps bounded; neither turns stamping off.
      .Where(n => (n.Contains("Stamp", StringComparison.OrdinalIgnoreCase) || n.Contains("OptOut", StringComparison.OrdinalIgnoreCase))
        && !n.Contains(".StampPrune", StringComparison.Ordinal))
      .ToList();

    await Assert.That(optOuts).IsEmpty().Because("stamping is always on (D15)");
    await Assert.That((await h.StampsAsync(a, bonus)).Count).IsEqualTo(2).Because("the account and the ledger both stamp");
  }

  // A record its table drops or archives leaves with its stream: the archive records the absence (kind 3 or 2) and the
  // collectives in flight at the departure as unfinished; deleting the archive closes it, since the record can never
  // return from it (#3028 addendum A.7).
  [Test]
  [Arguments(ArchivedStreamRowPolicy.Archive, (short)2)]
  [Arguments(ArchivedStreamRowPolicy.Drop, (short)3)]
  public async Task AnArchivedWholeStream_RecordsItsRecordsAbsence_WithTheCollectivesInFlight_AndDeletingTheArchiveClosesItAsync(
      ArchivedStreamRowPolicy policy, short kind) {
    await using var h = await CollectiveHarness.CreateAsync();
    await h.SetRowPolicyAsync(policy);
    var (a, events) = await h.OpenCreditedAsync(100m);
    await h.FoldAsync(a, events);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.QueueAsync(bonus);

    await h.ArchiveWholeAsync(a);
    var recorded = await h.ScalarAsync<string>(
      "SELECT kind || ':' || (unfinished = ARRAY[@b]::uuid[]) || ':' || (left_event_id = @l) || ':' || COALESCE(tenant, '-') "
      + "FROM wh_collective_absences WHERE row_id = @r AND returned_mark IS NULL", ("b", bonus), ("l", events[^1]), ("r", a));
    await h.ExecuteAsync("SELECT wh_delete_stream_archive(@r)", ("r", a));

    await Assert.That(recorded).IsEqualTo($"{kind}:true:true:{CollectiveHarness.TENANT}")
      .Because("the departure names the kind, the queued collective and the stream's last event, in the record's tenant");
    await Assert.That(await h.AbsencesAsync(a)).IsEqualTo(0L).Because("with its archive deleted the record can never return");
  }
}
