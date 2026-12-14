// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Collective stamping in the convergence harness, the design scenarios H1 to H15 (#3028 section 8): the live apply
/// records its decision as a stamp per reached record, anchored to the record's last folded event, and every replay folds
/// stamps instead of re-deciding, so live, a rewind from each snapshot and a rebuild agree at quiescence (the read-model
/// verdict). A history change before a decision's cut re-decides it (I3). Written RED in phase 0; each phase turns its
/// scenarios green.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard7")]
public class CollectiveStampingConvergenceTests {
  // H1, E20: the sink applies the reset after the runner folded an event committed after it. Live order is canonical.
  [Test]
  public async Task H01_SinkLate_LiveRewindAndRebuildAllHoldTheResetAfterTheLaterCreditAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var a = Guid.CreateVersion7();
    var opened = await h.AppendAsync(a, new StampOpened(a));
    var credit100 = await h.AppendAsync(a, new StampCredited(a, 100m));
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));

    await h.FoldAsync(a, opened, credit100);
    await h.FoldAsync(a, credit5);
    await h.ApplyAsync(reset);

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("0").Because("the control: the sink reset the row last");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    var stamp = await h.StampsAsync(a, reset);
    await Assert.That(stamp.Count).IsEqualTo(1).Because("the live apply records one stamp for the row it reached");
    await Assert.That(stamp[0].Anchor).IsEqualTo(credit5).Because("the stamp anchors at the row's last folded event: the credit of 5");
  }

  // H2, E20, I5: the runner folds an earlier-committed credit after the sink reset the row; a snapshot at the credit of 100
  // taken after the reset holds it.
  [Test]
  public async Task H02_RunnerLate_WithASnapshotTakenAfterTheReset_AllHoldFiveAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var a = Guid.CreateVersion7();
    var opened = await h.AppendAsync(a, new StampOpened(a));
    var credit100 = await h.AppendAsync(a, new StampCredited(a, 100m));
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });

    await h.FoldAsync(a, opened, credit100);
    await h.ApplyAsync(reset);
    await h.SnapshotAsync(a, credit100, new StampAccount { AccountId = a, Balance = 0m });
    await h.FoldAsync(a, credit5);

    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("5").Because("the control: live folded the credit of 5 after the reset");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    var stamp = await h.StampsAsync(a, reset);
    await Assert.That(stamp.Count).IsEqualTo(1);
    await Assert.That(stamp[0].Anchor).IsEqualTo(credit100).Because("the row had folded only the credit of 100 when the reset reached it");
  }

  // H3, E1: a late event before a reached marker changes the field its predicate reads; the decision flips to not reached.
  [Test]
  public async Task H03_LateArrivalBeforeAReachedMarker_ChangingThePredicatesField_ReDecidesAndDeletesTheStampAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var before = await h.StampsAsync(a, reset);

    var closed = await h.AppendAsync(a, new StampStatusSet(a, "Closed"));
    await h.PlaceBeforeLastAsync(events, closed);
    await CollectivePhases.HistoryChangedAsync(h, a, closed);

    await Assert.That(CollectiveHarness.Anchors(before)).IsEquivalentTo(new[] { events[^1] })
      .Because("stamped: before the late event the reset reached the row at the credit of 5");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("105")
      .Because("re-decided on the new history the row was Closed at the anchor, so the reset never applied");
    await Assert.That(await h.StampsAsync(a, reset)).IsEmpty().Because("the re-decision deleted the stamp");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H4, E1: a late event before a reached marker that does not change its predicate keeps the stamp at the same anchor.
  [Test]
  public async Task H04_LateArrivalBeforeAMarker_PredicateUnaffected_KeepsTheStampAtItsAnchorAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);

    var credit1 = await h.AppendAsync(a, new StampCredited(a, 1m));
    await h.PlaceBeforeLastAsync(events, credit1);
    await CollectivePhases.HistoryChangedAsync(h, a, credit1);

    var stamp = await h.StampsAsync(a, reset);
    await Assert.That(CollectiveHarness.Anchors(stamp)).IsEquivalentTo(new[] { events[^1] }).Because("still reached, at the same anchor");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("0");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H5, E1b, E27: a late event before the commit-order cut of a row the apply did not reach makes it match.
  [Test]
  public async Task H05_LateArrivalBeforeTheCutOfARowNotReached_ReDecidesItReachedAndStampsItAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var s = Guid.CreateVersion7();
    var created = await h.AppendAsync(s, new StampOpened(s));
    var credited = await h.AppendAsync(s, new StampCredited(s, 10m));
    var flag = await h.AppendCollectiveAsync(new StampFlagHigh { Scope = CollectiveHarness.Scope() });
    await h.FoldAsync(s, created, credited);
    await h.ApplyAsync(flag);
    var before = await h.StampsAsync(s, flag);

    var high = await h.AppendAsync(s, new StampPrioritySet(s, "High"));
    await h.PlaceBeforeLastAsync(new[] { created, credited }, high);
    await CollectivePhases.HistoryChangedAsync(h, s, high);

    await Assert.That(before).IsEmpty().Because("the control: the apply did not reach a Low row");
    await Assert.That(await h.FieldAsync(s, "Flagged")).IsEqualTo("true");
    var stamp = await h.StampsAsync(s, flag);
    await Assert.That(CollectiveHarness.Anchors(stamp)).IsEquivalentTo(new[] { credited })
      .Because("re-decided at the commit-order cut, after the last event committed before the collective, and recorded");
    var verdict = await h.VerdictAsync(s);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H6, E1: a late event placed after a marker's cut re-decides nothing.
  [Test]
  public async Task H06_LateArrivalAfterAMarker_LeavesTheStampsUnchangedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var before = await h.StampsAsync(a);

    var later = await h.AppendAsync(a, new StampStatusSet(a, "Closed"));
    await CollectivePhases.HistoryChangedAsync(h, a, later);
    await h.FoldAsync(a, later);

    await Assert.That(before.Count).IsEqualTo(1).Because("stamped: the reset reached the row");
    await Assert.That(await h.StampsAsync(a)).IsEquivalentTo(before).Because("a change after the cut re-decides nothing");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H7, E2, E10: an origin rewrite removes the anchor; the decision is re-placed by the anchor's commit sequence.
  [Test]
  public async Task H07_RewriteRemovesTheAnchor_ReDecidesAtTheCommitOrderCutOfTheAnchorAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var before = await h.StampsAsync(a, reset);

    // The rewritten range drops the anchor (the credit of 5).
    await h.RemoveEventAsync(a, events[^1]);
    await CollectivePhases.HistoryChangedAsync(h, a, events[^2]);

    await Assert.That(CollectiveHarness.Anchors(before)).IsEquivalentTo(new[] { events[^1] }).Because("stamped: anchored at the credit of 5");
    var stamp = await h.StampsAsync(a, reset);
    await Assert.That(CollectiveHarness.Anchors(stamp)).IsEquivalentTo(new[] { events[^2] })
      .Because("the anchor no longer folds; the decision moves to the last event committed before it, and still matches");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("0");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H8, E3: a re-sequence moves an update after the anchor; the collective keeps its anchor and the update folds after it.
  [Test]
  public async Task H08_ReSequenceOfAReceivedStream_ReDecidesTheCollectiveInTheNewOrderAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var a = Guid.CreateVersion7();
    // Stored out of origin order: the update first, then the creation.
    var update = await h.AppendAsync(a, new StampRegionSet(a, "US"));
    var created = await h.AppendAsync(a, new StampOpened(a));
    var region = await h.AppendCollectiveAsync(new StampRegionDefault { Scope = CollectiveHarness.Scope() });
    await h.FoldAsync(a, created);
    await h.ApplyAsync(region);
    var before = await h.StampsAsync(a, region);

    // The re-sequence puts the creation first and declares a rewind from the lowest moved position.
    await h.PlaceAtVersionAsync(update, 100);
    await h.PlaceAtVersionAsync(created, 1);
    await h.PlaceAtVersionAsync(update, 2);
    await CollectivePhases.HistoryChangedAsync(h, a, update);

    await Assert.That(CollectiveHarness.Anchors(before)).IsEquivalentTo(new[] { created }).Because("stamped: the row held only the creation");
    await Assert.That(await h.FieldAsync(a, "Region")).IsEqualTo("US")
      .Because("the default region folds after the creation, then the update sets US");
    await Assert.That(CollectiveHarness.Anchors(await h.StampsAsync(a, region))).IsEquivalentTo(new[] { created });
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H9, E4: a stream first stored after a completed collective never folds it.
  [Test]
  public async Task H09_NewStreamAfterACompletedCollective_FoldsItNowhereAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);
    var t = Guid.CreateVersion7();
    var credited = await h.AppendAsync(t, new StampCredited(t, 100m));
    await h.FoldAsync(t, credited);

    await Assert.That(await h.FieldAsync(t, "Bonus")).IsEqualTo("0");
    var verdict = await h.VerdictAsync(t);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(await h.StampsAsync(t)).IsEmpty();
    await Assert.That(await h.ApplyRecordAsync(bonus, "stamps")).IsEqualTo("0")
      .Because("the apply record counts the stamps it holds, here none (#3028 section 7)");
  }

  // H10, E4: the stream's first event committed before the collective, but its row did not exist when the sink ran.
  [Test]
  public async Task H10_RunnerLagNewRow_FoldsTheCollectiveNowhereAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var t = Guid.CreateVersion7();
    var credited = await h.AppendAsync(t, new StampCredited(t, 100m));
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.ApplyAsync(bonus);
    await h.FoldAsync(t, credited);

    await Assert.That(await h.FieldAsync(t, "Bonus")).IsEqualTo("0").Because("the control: the sink found no row");
    var verdict = await h.VerdictAsync(t);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(await h.StampsAsync(t)).IsEmpty();
  }

  // H11, E5: collectives in two lives of one stream; each stamp belongs to the life it reached.
  [Test]
  public async Task H11_RowDeletedAndRecreated_CollectivesInBothLives_ConvergeAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var first = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    var closed = await h.AppendAsync(a, new StampClosed(a));
    var recreated = await h.AppendAsync(a, new StampRecreated(a));
    var credit5 = await h.AppendAsync(a, new StampCredited(a, 5m));
    var second = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope() });

    await h.FoldAsync(a, events);
    await h.ApplyAsync(first);
    await h.FoldAsync(a, closed);
    await h.FoldAsync(a, recreated, credit5);
    await h.ApplyAsync(second);

    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    var stamps = await h.StampsAsync(a);
    await Assert.That(stamps.Where(s => s.CollectiveId == first).Select(s => s.LifeId).ToList()).IsEquivalentTo(new[] { events[0] })
      .Because("the bonus reached the first life, named by the event that started it, and the close never re-keys it");
    await Assert.That(CollectiveHarness.Anchors(stamps.Where(s => s.CollectiveId == second && s.LifeId == recreated)))
      .IsEquivalentTo(new[] { credit5 }).Because("the count reached the new life, started by the recreation, at its credit");
  }

  // H12, E6, E12: an apply reaches each row exactly once through a retry, a lost compare-and-set, an abandoned apply
  // resumed by recovery, and a snapshot taken while the apply was in flight. The EF Core live apply takes no arithmetic
  // setter, so "once" is read from the record's version, which the apply's timestamps hook bumps once per apply.
  [Test]
  public async Task H12_ApplyRetriedAbandonedAndRecovered_ReachesEachRowExactlyOnceAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var count = await h.AppendCollectiveAsync(new StampCount { Scope = CollectiveHarness.Scope() });
    var versions = new[] { await h.VersionAsync(rows[0]), await h.VersionAsync(rows[1]) };

    await h.ApplyPartwayAsync(count, batches: 1);
    var midApply = await h.AppendAsync(rows[1], new StampCredited(rows[1], 1m));
    await h.FoldAsync(rows[1], midApply);
    await h.ApplyAsync(count);
    await h.ApplyAsync(count);

    await Assert.That(await h.VersionAsync(rows[0])).IsEqualTo(versions[0] + 1).Because("the apply reached the first row once");
    await Assert.That(await h.VersionAsync(rows[1])).IsEqualTo(versions[1] + 2)
      .Because("the second row took its own credit and the apply, once");
    foreach (var row in rows) {
      await Assert.That(await h.FieldAsync(row, "Counter")).IsEqualTo("1");
      await Assert.That((await h.StampsAsync(row, count)).Count).IsEqualTo(1).Because("one stamp per (apply, row)");
    }
    var verdict = await h.VerdictAsync(rows);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H13, E7: two handlers of one collective; the second's predicate reads the first's setter.
  [Test]
  public async Task H13_TwoHandlersOfOneCollective_TheSecondReadingTheFirstsSetter_ConvergeAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var archive = await h.AppendCollectiveAsync(new StampArchiveOpen { Scope = CollectiveHarness.Scope() });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(archive);
    var flagged = await h.FieldAsync(a, "Flagged") == "true";

    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That((await h.StampsAsync(a, archive)).Count).IsEqualTo(flagged ? 2 : 1)
      .Because("each handler that reached the row live stamped it, and only those");
  }

  // H14, E8, E22: two collectives on one ordering key with inverted ids, the second held for its predecessor.
  [Test]
  public async Task H14_TwoCollectivesOnOneOrderingKey_WithInvertedIds_ConvergeInApplyOrderAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m);
    var lowerId = Guid.CreateVersion7();
    var higherId = Guid.CreateVersion7();
    var firstCommitted = await h.AppendCollectiveAsync(
      new StampSetRegion { Scope = CollectiveHarness.Scope(), OrderingKey = "regions", Region = "b" }, higherId);
    var secondCommitted = await h.AppendCollectiveAsync(
      new StampSetRegion { Scope = CollectiveHarness.Scope(), OrderingKey = "regions", Region = "a", PredecessorId = higherId }, lowerId);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(firstCommitted);
    await h.ApplyAsync(secondCommitted);

    await Assert.That(await h.FieldAsync(a, "Region")).IsEqualTo("a").Because("the control: the key's queue applied in commit order");
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    var stamps = await h.StampsAsync(a);
    await Assert.That(stamps.Select(s => s.CollectiveId).ToList()).IsEquivalentTo(new[] { firstCommitted, secondCommitted },
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("stamps record the real order on the row by seq");
  }

  // H15, E9: one collective over two models of one stream at different positions; a history change between the anchors
  // re-decides only the model whose cut is after it.
  [Test]
  public async Task H15_OneCollectiveOverTwoModelsAtDifferentPositions_OnlyTheLaterModelReDecidesAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var bonus = await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m });
    await h.FoldAsync(a, events);
    await h.FoldAsync(a, CollectiveHarness.LEDGERS, events[0]);
    await h.ApplyAsync(bonus);
    await h.FoldAsync(a, CollectiveHarness.LEDGERS, events[1..]);
    var before = await h.StampsAsync(a, bonus);

    var credit1 = await h.AppendAsync(a, new StampCredited(a, 1m));
    await h.PlaceBeforeLastAsync(events, credit1);
    await CollectivePhases.HistoryChangedAsync(h, a, credit1);
    await h.RewindAsync(a, credit1, CollectiveHarness.LEDGERS);
    var after = await h.StampsAsync(a, bonus);

    await Assert.That(before.Count).IsEqualTo(2).Because("the bonus stamped the account at the credit of 5 and the ledger at the opening");
    var ledgerBefore = before.Single(s => s.EntryKey.Contains("LedgerBonus", StringComparison.Ordinal));
    var ledgerAfter = after.Single(s => s.EntryKey.Contains("LedgerBonus", StringComparison.Ordinal));
    await Assert.That(ledgerAfter).IsEqualTo(ledgerBefore).Because("the ledger's cut is before the change: not re-decided");
    await Assert.That(after.Single(s => !s.EntryKey.Contains("LedgerBonus", StringComparison.Ordinal)).Seq)
      .IsNotEqualTo(before.Single(s => !s.EntryKey.Contains("LedgerBonus", StringComparison.Ordinal)).Seq)
      .Because("the account's cut is after the change: re-decided, and the stamp rewritten");
    var accounts = await h.VerdictAsync(a);
    await Assert.That(accounts.Converges).IsTrue().Because(accounts.ToString());
    var ledgers = await h.VerdictAsync(CollectiveHarness.LEDGERS, a);
    await Assert.That(ledgers.Converges).IsTrue().Because(ledgers.ToString());
  }

  // #3028 I3: a rebuild folds the recorded decisions and decides none again, so a history change asked for before it is
  // decided by the rewind that still runs after it.
  [Test]
  public async Task ARebuild_BeforeTheRewindAHistoryChangeAsksFor_LeavesThatRewindToDecideAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (a, reset, closed) = await _closedBeforeTheResetsAnchorAsync(h);
    await _flagHistoryChangedAsync(h, a, closed);

    await h.RebuildAsync(a);
    var flagAfterTheRebuild = await h.ScalarAsync<int>(
      "SELECT status & 32 FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p", ("s", a), ("p", CollectiveHarness.ACCOUNTS));
    _ = await h.DrainRewindsAsync();

    await Assert.That(flagAfterTheRebuild).IsEqualTo(32).Because("the rebuild left the rewind asked for");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("105").Because("the rewind decided the reset again: Closed, not reached");
    await Assert.That(await h.StampsAsync(a, reset)).IsEmpty();
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // #3028 I3: a history change flagged while a rebuild runs (here, just before it writes its cursors) is not cleared by it.
  [Test]
  public async Task AHistoryChangeFlaggedWhileARebuildRuns_IsDecidedByTheRewindAfterItAsync() {
    var flagging = new FlagBeforeTheRebuildsCursorWrite();
    await using var h = await CollectiveHarness.CreateAsync(s => flagging.Wrap(s));
    var (a, reset, closed) = await _closedBeforeTheResetsAnchorAsync(h);
    flagging.Arm(h, a, closed);

    await h.RebuildAsync(a);
    _ = await h.DrainRewindsAsync();

    await Assert.That(flagging.Flagged).IsTrue().Because("the control: the flag landed inside the rebuild");
    await Assert.That(await h.FieldAsync(a, "Balance")).IsEqualTo("105");
    await Assert.That(await h.StampsAsync(a, reset)).IsEmpty();
    var verdict = await h.VerdictAsync(a);
    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
  }

  // H03's history: the reset reached the account at the credit of 5, then a Closed status arrives late, placed before it.
  private static async Task<(Guid Account, Guid Reset, Guid Closed)> _closedBeforeTheResetsAnchorAsync(CollectiveHarness h) {
    var (a, events) = await h.OpenCreditedAsync(100m, 5m);
    var reset = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.FoldAsync(a, events);
    await h.ApplyAsync(reset);
    var closed = await h.AppendAsync(a, new StampStatusSet(a, "Closed"));
    await h.PlaceBeforeLastAsync(events, closed);
    return (a, reset, closed);
  }

  private static Task _flagHistoryChangedAsync(CollectiveHarness h, Guid stream, Guid atEvent) => h.ExecuteAsync(
    "UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = @e, history_changed_at = @e WHERE stream_id = @s",
    ("s", stream), ("e", atEvent));

  /// <summary>The rebuild's cursor writer, flagging a history change once just before the rebuild writes its cursors.</summary>
  private sealed class FlagBeforeTheRebuildsCursorWrite {
    private (CollectiveHarness Harness, Guid Stream, Guid AtEvent)? _armed;

    public bool Flagged { get; private set; }

    public void Wrap(IServiceCollection services) =>
      services.AddScoped<IPerspectiveCheckpointCompleter>(sp => new Completer(
        new EFCorePostgresPerspectiveCheckpointCompleter(sp.GetRequiredService<WorkCoordinationDbContext>()), this));

    public void Arm(CollectiveHarness harness, Guid stream, Guid atEvent) => _armed = (harness, stream, atEvent);

    private async Task _flagOnceAsync() {
      if (_armed is { } armed) {
        _armed = null;
        await _flagHistoryChangedAsync(armed.Harness, armed.Stream, armed.AtEvent);
        Flagged = true;
      }
    }

    private sealed class Completer(IPerspectiveCheckpointCompleter inner, FlagBeforeTheRebuildsCursorWrite owner) : IPerspectiveCheckpointCompleter {
      public async Task CompleteAsync(IReadOnlyList<PerspectiveCursorCompletion> completions, CancellationToken cancellationToken = default) {
        await owner._flagOnceAsync();
        await inner.CompleteAsync(completions, cancellationToken);
      }
    }
  }
}
