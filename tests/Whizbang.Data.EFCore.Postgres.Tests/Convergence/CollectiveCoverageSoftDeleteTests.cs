// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Collective coverage of soft-deleted records in the convergence harness (#3028 addendum E.1: H39 to H41, H43). A deleted
/// record is the framework's own (#3063): a life keyed by the event that deleted it. Apply (the default) updates it in
/// place; Skip never applies; Defer holds the apply until the record's undelete event and folds it right after (F2). Stamps
/// are keyed by the record's life. Written RED in phase 0.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard11")]
public class CollectiveCoverageSoftDeleteTests {
  // H39: a soft-deleted record under Apply (the default) is reached in place, as today, and its stamp names its life.
  [Test]
  public async Task H39_SoftDeletedRow_Apply_IsReachedInPlace_AndStampedByItsLifeAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.FoldAsync(a, [.. events, closed]);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);

    var deleted = (await h.LivesAsync(a)).Single();
    await Assert.That(deleted.DeletedId).IsEqualTo(closed).Because("the control: the close soft deleted the record");
    await Assert.That(deleted.Data).Contains("\"Bonus\": 10").Because("Apply updates the deleted record in place");
    await Assert.That((await h.StampsAsync(a, bonus)).Select(s => s.LifeId).ToList()).IsEquivalentTo(new[] { events[0] })
      .Because("the stamp is keyed by the record's life: the event that started it, whatever deleted it since");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H40: under Skip a soft-deleted record never takes the apply, and nothing is pending when it is undeleted.
  [Test]
  public async Task H40_SoftDeletedRow_Skip_ThenUndeleted_NothingPendingAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.FoldAsync(a, [.. events, closed]);
    var reset = await h.AppendCollectiveAsync(new StampResetSkipDeleted { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);
    var reopened = await h.AppendAsync(a, new StampReopened(a));
    await h.FoldAsync(a, reopened);
    await h.DrainRewindsAsync();

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("100");
    await Assert.That(await h.StampsAsync(a, reset)).IsEmpty();
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H41, F2: under Defer the apply is held while the record is deleted and folds right after its undelete event; events
  // while deleted are skipped (#3063).
  [Test]
  public async Task H41_SoftDeletedRow_Defer_UndeletedLater_CaughtUpAfterTheUndeleteEventAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.FoldAsync(a, [.. events, closed]);
    var reset = await h.AppendCollectiveAsync(new StampResetDeferDeleted { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);
    var whileDeleted = (await h.LivesAsync(a)).Single().Data;
    var reopened = await h.AppendAsync(a, new StampReopened(a));
    var credit7 = await h.AppendAsync(a, new StampCredited(a, 7m));
    await h.FoldAsync(a, reopened);
    await h.DrainRewindsAsync();
    await h.FoldAsync(a, credit7);

    await Assert.That(whileDeleted).Contains("\"Balance\": 100").Because("Defer leaves the deleted record alone");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("7").Because("the reset folds after the undelete, then the credit");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, reset))).IsEquivalentTo(new[] { reopened })
      .Because("the catch-up anchors at the undelete event");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H43: a late event moves the soft delete before a Defer apply's cut; the re-decision turns reached into deferred.
  [Test]
  public async Task H43_ALateEventMovesTheDeleteAcrossTheCut_ReDecidesReachedIntoDeferredAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetDeferDeleted { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var before = await h.StampsAsync(a, reset);

    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.PlaceBeforeLastAsync(events, closed);
    await CollectivePhases.HistoryChangedAsync(h, a, closed);

    await Assert.That(CollectiveHarness.Anchors(before)).IsEquivalentTo(new[] { events[^1] })
      .Because("stamped: the reset reached the live record at the credit of 5");
    var deleted = (await h.LivesAsync(a)).Single();
    await Assert.That(deleted.DeletedId).IsEqualTo(closed);
    await Assert.That(deleted.Data).Contains("\"Balance\": 100")
      .Because("deleted before the cut, the record defers the reset; the credit after the delete is skipped");
    await Assert.That(await h.StampsAsync(a, reset)).IsEmpty().Because("deferred: pending until an undelete");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H43, then the undelete: the apply the re-decision deferred is pending at the record's return, and folds right after the
  // undelete event (F2), as an apply deferred live does.
  [Test]
  public async Task H43_ADeferredReDecision_IsCaughtUpAfterTheUndeleteEventAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetDeferDeleted { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.PlaceBeforeLastAsync(events, closed);
    await CollectivePhases.HistoryChangedAsync(h, a, closed);
    var unfinished = await h.ScalarAsync<bool>(
      "SELECT @r = ANY(unfinished) FROM wh_collective_absences WHERE row_id = @a AND returned_mark IS NULL", ("r", reset), ("a", a));

    var reopened = await h.AppendAsync(a, new StampReopened(a));
    var credit7 = await h.AppendAsync(a, new StampCredited(a, 7m));
    await h.FoldAsync(a, reopened);
    await h.DrainRewindsAsync();
    await h.FoldAsync(a, credit7);

    await Assert.That(unfinished).IsTrue().Because("the re-decision deferred the reset for the deleted record, on its open absence");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("7").Because("the reset folds after the undelete, then the credit");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, reset))).IsEquivalentTo(new[] { reopened })
      .Because("the catch-up anchors at the undelete event");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H43 under Skip: the re-decision turns reached into not reached, and nothing is pending when the record is undeleted.
  [Test]
  public async Task H43_ALateEventMovesTheDeleteAcrossTheCut_Skip_ReDecidesReachedIntoNotReached_NothingPendingAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetSkipDeleted { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.PlaceBeforeLastAsync(events, closed);
    await CollectivePhases.HistoryChangedAsync(h, a, closed);
    var whileDeleted = (await h.LivesAsync(a)).Single().Data;
    var stampedWhileDeleted = await h.StampsAsync(a, reset);

    var reopened = await h.AppendAsync(a, new StampReopened(a));
    await h.FoldAsync(a, reopened);
    await h.DrainRewindsAsync();

    await Assert.That(whileDeleted).Contains("\"Balance\": 100").Because("Skip leaves the deleted record alone");
    await Assert.That(stampedWhileDeleted).IsEmpty().Because("not reached: the stamp is deleted");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("100").Because("nothing is pending at the undelete");
    await Assert.That(await h.StampsAsync(a, reset)).IsEmpty();
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }
  // H43 under Apply (the default): the re-decision at a cut where the record is deleted reaches it in place, as the live
  // statement reaches a deleted record.
  [Test]
  public async Task H43_ALateEventMovesTheDeleteAcrossTheCut_Apply_ReachesTheDeletedRecordInPlaceAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.PlaceBeforeLastAsync(events, closed);
    await CollectivePhases.HistoryChangedAsync(h, a, closed);

    var deleted = (await h.LivesAsync(a)).Single();
    await Assert.That(deleted.DeletedId).IsEqualTo(closed);
    await Assert.That(deleted.Data).Contains("\"Balance\": 0").Because("Apply reaches the deleted record in place");
    await Assert.That((await h.StampsAsync(a, reset)).Count).IsEqualTo(1);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // A record deleted live, then a late event before the delete: the apply the record deferred is decided again at its cut,
  // still deleted, and stays pending on the absence the delete recorded; the undelete catches it up once.
  [Test]
  public async Task H41_ALateEventBeforeALiveDelete_KeepsTheDeferredApplyPending_AndTheUndeleteCatchesItUpOnceAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.FoldAsync(a, [.. events, closed]);
    var reset = await h.AppendCollectiveAsync(new StampResetDeferDeleted { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ApplyAsync(reset);
    var late = await h.AppendAsync(a, new StampCredited(a, 5m));
    await h.PlaceBeforeLastAsync([.. events, closed], late);
    await CollectivePhases.HistoryChangedAsync(h, a, late);
    var openWhileDeleted = await h.AbsencesAsync(a, openOnly: true);

    var reopened = await h.AppendAsync(a, new StampReopened(a));
    await h.FoldAsync(a, reopened);
    await h.DrainRewindsAsync();

    await Assert.That(openWhileDeleted).IsEqualTo(1L).Because("one absence, the one the live delete recorded");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("0").Because("the reset folds once, after the undelete");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, reset))).IsEquivalentTo(new[] { reopened });
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }
  // H44 on an undelete (bounds row 6): more deferred applies than one catch-up rewind folds. Each rewind continues after
  // the ones an earlier rewind stamped at the undelete, in apply order, so the record reads as one catch-up would leave it.
  [Test]
  public async Task H44_MoreDeferredAppliesThanTheCap_CatchUpAfterTheUndeleteInSeveralRewinds_InApplyOrderAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => d.MaxCatchUpAppliesPerRewind = 2));
    var (a, events) = await h.OpenCreditedAsync(100m);
    var closed = await h.AppendAsync(a, new StampClosed(a));
    await h.FoldAsync(a, [.. events, closed]);
    for (var i = 0; i < 5; i++) {
      await h.ApplyAsync(await h.AppendCollectiveAsync(new StampResetDeferDeleted { Scope = CollectiveHarness.Scope(), To = i + 1 }));
    }

    var reopened = await h.AppendAsync(a, new StampReopened(a));
    await h.FoldAsync(a, reopened);
    var rewinds = 0;
    while (await h.DrainRewindsAsync() is var ran && ran > 0) {
      rewinds += ran;
    }

    await Assert.That(rewinds).IsEqualTo(3).Because("five deferred applies at two a rewind take three catch-up rewinds");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("5").Because("the resets fold in apply order, the last one last");
    await Assert.That((await h.StampsAsync(a)).Count).IsEqualTo(5);
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }
}
