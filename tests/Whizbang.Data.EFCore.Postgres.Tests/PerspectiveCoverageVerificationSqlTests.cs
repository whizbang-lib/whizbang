// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3496: what the coverage audit keeps in the database. The mark never passes an event that was not judged or a pair that
/// is not on the open list, whatever order stamps commit in; the list loses no pair to a judgement made before it was
/// listed; and the full pass reads every stream, whoever runs it and wherever it stopped.
/// </summary>
/// <docs>resilience/stream-integrity#the-coverage-mark</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePerspectiveCoverageVerification.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PerspectiveCoverageGapSql.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class PerspectiveCoverageVerificationSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = AuditedStoreHost.PERSPECTIVE;
  private static readonly TimeSpan _settle = TimeSpan.FromMinutes(60);
  private static readonly DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _period = TimeSpan.FromHours(24);

  // ---- the sequence and the mark ----------------------------------------------------------------------------------

  [Test]
  public async Task ASequenceDrawnLater_IsHigher_WhicheverSessionDrawsItAsync() {
    await using var first = await _connectAsync();
    await using var second = await _connectAsync();

    var drawn = new List<long> {
      await _drawAsync(first), await _drawAsync(second), await _drawAsync(first), await _drawAsync(second),
    };

    await Assert.That(drawn).IsEquivalentTo(drawn.Order().ToList(), CollectionOrdering.Matching)
      .Because("a session that goes on from a block of its own stamps an event below events stamped before it, under the mark");
  }

  [Test]
  public async Task TheUpgrade_DropsTheBlocksSessionsStillHoldAsync() {
    await using var first = await _connectAsync();
    await using var second = await _connectAsync();
    await _runAsync(first, "ALTER SEQUENCE wh_commit_seq CACHE 100");
    var (a, b) = (await _drawAsync(first), await _drawAsync(second));

    await _runAsync(second, await _migrationAsync("1980_CommitSequencesAreHandedOutInOrder.sql"));
    var afterwards = await _drawAsync(first);

    await Assert.That(b).IsGreaterThan(a).Because("precondition: the first session holds the rest of a block below the second's");
    await Assert.That(afterwards).IsGreaterThan(b).Because("no value of a block handed out before the upgrade is stamped after it");
  }

  [Test]
  public async Task AStampThatCommitsAfterAHigherOne_IsNeverPassedByTheMarkAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    var opened = await _openAsync(kept);
    var late = await _unstampedAsync(host);
    var early = await _unstampedAsync(host);
    await using var stamper = await _connectAsync();
    await using var inFlight = await stamper.BeginTransactionAsync();
    await _stampAsync(stamper, late);   // draws the lower sequence, and commits last
    await _stampAsync(host.Connection, early);

    await _openAsync(kept);
    var whileInFlight = await kept.TakeNewEventsAsync(_settle, 100);
    await inFlight.CommitAsync();
    var afterwards = await kept.TakeNewEventsAsync(_settle, 100);

    await Assert.That(whileInFlight.JudgedThrough).IsEqualTo(opened!.JudgedThrough)
      .Because("a stamp in flight may hold a sequence below the one already visible, so the mark waits for it");
    await Assert.That(afterwards.EventsRead).IsEqualTo(2);
    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(late, PERSPECTIVE), (early, PERSPECTIVE)]);
  }

  [Test]
  public async Task AStoreThatIsAlwaysBeingStamped_StillMovesTheMarkAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    var stream = await _unstampedAsync(host);
    await using var firstStamper = await _connectAsync();
    await using var secondStamper = await _connectAsync();
    var first = await firstStamper.BeginTransactionAsync();
    await _stampAsync(firstStamper, stream);
    await _openAsync(kept);   // notes the position, with the first stamper still at work

    await using var second = await secondStamper.BeginTransactionAsync();
    await _drawAsync(secondStamper);
    await first.CommitAsync();
    var taken = await kept.TakeNewEventsAsync(_settle, 100);

    await Assert.That(taken.EventsRead).IsEqualTo(1)
      .Because("the stamps up to the noted position have ended, and the one at work now drew its sequence after it");
    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(stream, PERSPECTIVE)]);
  }

  [Test]
  public async Task AnEventInsideTheSettleWindow_StopsTheMark_AndIsJudgedOnceItSettlesAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    var settled = (await host.AppendAsync(1, folded: false))[0];
    var fresh = (await host.AppendAsync(1, folded: false))[0];
    var behind = (await host.AppendAsync(1, folded: false))[0];
    await host.ExecuteAsync("UPDATE wh_event_store SET created_at = NOW() WHERE stream_id = @id", ("id", fresh));

    var before = await kept.TakeNewEventsAsync(_settle, 100);
    var listedBefore = await _listedAsync(host);
    await host.ExecuteAsync("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '2 hours' WHERE stream_id = @id", ("id", fresh));
    await kept.TakeNewEventsAsync(_settle, 100);

    await Assert.That(before.JudgedThrough).IsEqualTo(await _sequenceOfAsync(host, fresh) - 1);
    await Assert.That(before.More).IsFalse();
    await Assert.That(listedBefore).IsEquivalentTo([(settled, PERSPECTIVE)]).Because("nothing at or above the unsettled event is judged");
    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(settled, PERSPECTIVE), (fresh, PERSPECTIVE), (behind, PERSPECTIVE)]);
  }

  [Test]
  public async Task AnEventStampedLate_IsJudgedByTheNextAuditAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    var late = await _unstampedAsync(host);
    await host.AppendAsync(3);
    await kept.TakeNewEventsAsync(_settle, 100);
    var before = await _listedAsync(host);

    await _stampAsync(host.Connection, late);
    await kept.TakeNewEventsAsync(_settle, 100);

    await Assert.That(before).IsEmpty().Because("no perspective is offered an event before its stamp, so it owes no row yet");
    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(late, PERSPECTIVE)]);
  }

  [Test]
  public async Task TheMark_NeverPassesAPairThatIsNotListedAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    await host.AppendAsync(10, eventsEach: 3);
    await host.AppendAsync(40, eventsEach: 3, folded: false);

    var pages = 0;
    CoverageIntake taken;
    do {
      taken = await kept.TakeNewEventsAsync(_settle, 7);
      pages++;
      var unrecorded = await host.ScalarAsync<long>("""
        SELECT COUNT(*) FROM wh_event_store es
        WHERE es.commit_sequence <= @mark
          AND NOT EXISTS (SELECT 1 FROM wh_perspective_cursors c WHERE c.stream_id = es.stream_id)
          AND NOT EXISTS (SELECT 1 FROM wh_perspective_coverage_listed l WHERE l.stream_id = es.stream_id)
        """, ("mark", taken.JudgedThrough));
      await Assert.That(unrecorded).IsEqualTo(0).Because($"page {pages} moved the mark to {taken.JudgedThrough}");
    } while (taken.More);

    await Assert.That(pages).IsEqualTo(22).Because("150 events are read seven at a time");
    await Assert.That((await _listedAsync(host)).Count).IsEqualTo(40);
  }

  [Test]
  public async Task AnEventThatOwesNoRow_ListsNothingAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    await host.ExecuteAsync("""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      VALUES (@type, @type, 'perspective', '__collective__', 'svc'), (@type, @type, 'receptor', 'SomeReceptor', 'svc')
      """, ("type", AuditedStoreHost.EVENT_TYPE));
    await host.AppendAsync(1);
    await host.AppendAsync(1, folded: false, eventType: "Contracts.NothingFoldsThis");
    var ephemeral = (await host.AppendAsync(1, folded: false))[0];
    await host.ExecuteAsync("UPDATE wh_event_store SET flags = 8 WHERE stream_id = @id", ("id", ephemeral));

    var taken = await kept.TakeNewEventsAsync(_settle, 100);

    await Assert.That((taken.EventsRead, taken.PairsListed)).IsEqualTo((3, 0));
  }

  [Test]
  public async Task BeforeTheFirstAudit_ThereIsNothingToReadAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;

    await Assert.That(await kept.ReadStatusAsync()).IsNull();
    await Assert.That(await kept.TakeNewEventsAsync(_settle, 100)).IsEqualTo(new CoverageIntake(0, 0, 0, false));
  }

  [Test]
  public async Task TheFirstAudit_WaitsForARemovalInProgressAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await host.AppendAsync(1);
    await using var other = await _connectAsync();
    await using var removal = await other.BeginTransactionAsync();
    await _runAsync(other, "DELETE FROM wh_perspective_cursors");

    var during = await _openAsync(kept);
    await removal.CommitAsync();
    var afterwards = await _openAsync(kept);

    await Assert.That(during).IsNull()
      .Because("the removal found no audit to list itself for, and a pass that started now would still see its cursor");
    await Assert.That(afterwards!.Pass).IsNotNull();
  }

  [Test]
  public async Task TheFirstAudit_WaitsForAStampInProgressAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await using var stamper = await _connectAsync();
    await using var stamp = await stamper.BeginTransactionAsync();
    await _drawAsync(stamper);

    var during = await _openAsync(kept);
    var status = await kept.ReadStatusAsync();
    await stamp.RollbackAsync();

    await Assert.That(during).IsNull().Because("the first mark may not pass a stamp nobody can see yet");
    await Assert.That((status!.JudgedThrough, status.WholeStoreRead)).IsEqualTo(((long?)null, false));
    await Assert.That(await _openAsync(kept)).IsNotNull();
  }

  // ---- the open list ----------------------------------------------------------------------------------------------

  [Test]
  public async Task TheList_IsReadAPageAtATime_WithoutThePairsCoveredSinceAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    var streams = (await host.AppendAsync(5, folded: false)).Order().ToList();
    await kept.TakeNewEventsAsync(_settle, 100);
    await host.FoldAsync([streams[0], streams[1], streams[3]]);

    var first = await kept.ReadListedAsync(Guid.Empty, 2);
    var second = await kept.ReadListedAsync(first.NextStream!.Value, 2);
    var third = await kept.ReadListedAsync(second.NextStream!.Value, 2);

    await Assert.That(first.Pairs).IsEmpty().Because("both pairs of the page have a cursor now, and left the list");
    await Assert.That(first.NextStream).IsEqualTo(streams[2]).Because("a page that kept nothing still says where the next starts");
    await Assert.That(second.Pairs.Select(p => (p.StreamId, p.PerspectiveName))).IsEquivalentTo([(streams[2], PERSPECTIVE)]);
    await Assert.That(third.Pairs.Select(p => p.StreamId)).IsEquivalentTo([streams[4]]);
    await Assert.That(third.NextStream).IsNull();
    await Assert.That((await _listedAsync(host)).Count).IsEqualTo(2);
  }

  [Test]
  public async Task APairListedAgainWhileItIsJudged_StaysOnTheListAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    var streams = await host.AppendAsync(2);
    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors");
    var listing = await kept.ReadListedAsync(Guid.Empty, 10);
    await host.FoldAsync([streams[0]]);
    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE stream_id = @id", ("id", streams[0]));

    await kept.SettleAsync(new CoverageFindings([], []), listing.Pairs, _now);

    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(streams[0], PERSPECTIVE)])
      .Because("the judgement was of the first listing; the second came after it and has not been judged");
  }

  [Test]
  public async Task ASettledPage_KeepsItsGapsAndWaitingPairs_AndRemovesTheRestAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await _openAsync(kept);
    var streams = await host.AppendAsync(3);
    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors");
    var listing = await kept.ReadListedAsync(Guid.Empty, 10);

    await kept.SettleAsync(new CoverageFindings([_gap(streams[0], 4)], [new(streams[0], PERSPECTIVE), new(streams[1], PERSPECTIVE)]), listing.Pairs, _now);
    await kept.SettleAsync(new CoverageFindings([_gap(streams[0], 5)], []), [], _now.AddHours(1));

    await Assert.That(await _rowsAsync(host)).IsEquivalentTo([(streams[0], (long?)5, (DateTimeOffset?)_now), (streams[1], null, null)])
      .Because("a pair found both ways is a gap, a gap keeps when it was first found, and a pair that is neither leaves");
  }

  [Test]
  public async Task AWaitingPair_IsNamedForAnEventAtOrBelowTheMark_ThatIsPendingOrUnsettledAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var pending = (await host.AppendAsync(1, folded: false))[0];
    var unsettled = (await host.AppendAsync(1, folded: false))[0];
    var purged = (await host.AppendAsync(1, folded: false))[0];
    var gap = (await host.AppendAsync(1, folded: false))[0];
    var mark = await _sequenceOfAsync(host, gap);
    var above = (await host.AppendAsync(1, folded: false))[0];
    await host.ExecuteAsync("UPDATE wh_event_store SET created_at = NOW() WHERE stream_id = ANY(@ids)", ("ids", new[] { unsettled, purged, above }));
    await host.ExecuteAsync("INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at) VALUES (@id, '*', NOW())", ("id", purged));
    await host.ExecuteAsync("""
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      SELECT gen_random_uuid(), es.stream_id, 'Other', es.event_id, 0, 1, 0, NOW() FROM wh_event_store es WHERE es.stream_id = @id
      """, ("id", pending));

    var page = await coordinator.ReadCoverageWalkPageAsync(
      new CoverageWalkQuery(_settle, 100, null, null, new CoverageWalkLimits()) { JudgedThrough = mark });
    var some = await coordinator.ReadCoverageWalkPageAsync(
      new CoverageWalkQuery(_settle, 100, null, null, new CoverageWalkLimits()) { JudgedThrough = mark, Streams = [pending, Guid.CreateVersion7()] });
    var plain = await coordinator.ReadCoverageWalkPageAsync(new CoverageWalkQuery(_settle, 100, null, null, new CoverageWalkLimits()));

    await Assert.That(page.Gaps.Select(g => g.StreamId)).IsEquivalentTo([gap]);
    await Assert.That(page.Waiting).IsEquivalentTo([new CoverageWaitingPair(pending, PERSPECTIVE), new CoverageWaitingPair(unsettled, PERSPECTIVE)]);
    await Assert.That(page.EventsRead).IsEqualTo(5);
    await Assert.That(some.Waiting.Select(w => w.StreamId)).IsEquivalentTo([pending]).Because("a walk of given streams reads no other");
    await Assert.That((some.EventsRead, some.Gaps.Count, some.Next)).IsEqualTo((1, 0, (CoverageWalkPosition?)null));
    await Assert.That((plain.Waiting.Count, plain.EventsRead, plain.Gaps.Count)).IsEqualTo((0, 0, 1));
  }

  // ---- the full pass ----------------------------------------------------------------------------------------------

  [Test]
  public async Task AGapFoundByAPage_IsOnTheListBeforeThePassMovesPastItAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    var streams = (await host.AppendAsync(5, folded: false)).Order().ToList();
    var (state, limits) = ((await _openAsync(kept))!, new CoverageWalkLimits { StreamsPerQuery = 2 });

    var page = await _pageAsync(coordinator, state, state.Pass!.Position, limits);
    var step = await kept.RecordPassPageAsync(state.Pass.Step, page, _now);
    // Whoever opens the audit next, in this process or another, goes on from the page recorded.
    await using var other = host.Instance(out var otherCoordinator);
    var resumed = (await _openAsync(otherCoordinator.CoverageVerification!))!;
    var rest = new List<Guid>();
    while (!step.Completed) {
      page = await _pageAsync(otherCoordinator, resumed, step.Position, limits);
      rest.AddRange(page.Gaps.Select(g => g.StreamId));
      step = await otherCoordinator.CoverageVerification!.RecordPassPageAsync(step.Step, page, _now);
    }

    await Assert.That(resumed.Pass!.Position.StreamId).IsEqualTo(streams[2]).Because("the position is in the database, not in a process");
    await Assert.That(rest).IsEquivalentTo(streams.Skip(2).ToList());
    await Assert.That((await _listedAsync(host)).Select(l => l.Stream)).IsEquivalentTo(streams);
    await Assert.That(step.PairsFound).IsEqualTo(5);
  }

  [Test]
  public async Task AStreamReadOverSeveralPages_KeepsWhatWasFoundInIt_AcrossARestartAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    var stream = (await host.AppendAsync(1, eventsEach: 5, folded: false))[0];
    var limits = new CoverageWalkLimits { EventsPerQuery = 2 };
    var state = (await _openAsync(kept))!;
    await kept.RecordPassPageAsync(state.Pass!.Step, await _pageAsync(coordinator, state, state.Pass.Position, limits), _now);

    var resumed = (await _openAsync(kept))!;
    var step = new CoveragePassStep(true, false, resumed.Pass!.Step, resumed.Pass.Position, 0);
    while (!step.Completed) {
      step = await kept.RecordPassPageAsync(step.Step, await _pageAsync(coordinator, resumed, step.Position, limits), _now);
    }

    await Assert.That(resumed.Pass.Position.AfterVersion).IsEqualTo(2);
    await Assert.That(resumed.Pass.Position.Held.Single().EventCount).IsEqualTo(2);
    await Assert.That((await _rowsAsync(host)).Single()).IsEqualTo((stream, (long?)5, (DateTimeOffset?)_now))
      .Because("the gap counts every event of the stream, whoever read them");
  }

  [Test]
  public async Task OfTwoInstancesOnOnePage_OneMovesThePassAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var one = host.Instance(out var first);
    await using var two = host.Instance(out var second);
    await host.AppendAsync(5, folded: false);
    var state = (await _openAsync(first.CoverageVerification!))!;
    var same = (await _openAsync(second.CoverageVerification!))!;
    var limits = new CoverageWalkLimits { StreamsPerQuery = 2 };
    var page = await _pageAsync(first, state, state.Pass!.Position, limits);

    var moved = await first.CoverageVerification!.RecordPassPageAsync(state.Pass.Step, page, _now);
    var late = await second.CoverageVerification!.RecordPassPageAsync(same.Pass!.Step, page, _now);

    await Assert.That(same.Pass.Step).IsEqualTo(state.Pass.Step).Because("both opened the one pass");
    await Assert.That((moved.Recorded, late.Recorded)).IsEqualTo((true, false));
    await Assert.That((late.Step, late.Position.StreamId)).IsEqualTo((moved.Step, moved.Position.StreamId)).Because("it says where the pass is now");
    await Assert.That((await _listedAsync(host)).Count).IsEqualTo(2);
  }

  [Test]
  public async Task AFullPass_IsDueAPeriodAfterTheLastBeganAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    await host.AppendAsync(1);
    await _completePassAsync(coordinator, (await _openAsync(kept))!);

    var tooSoon = (await _openAsync(kept, _now.AddHours(23)))!;
    var due = (await _openAsync(kept, _now.AddHours(23.5)))!;
    await _completePassAsync(coordinator, due);
    var asked = (await _openAsync(kept, _now.AddHours(24), fullPassNow: true))!;

    await Assert.That(tooSoon.Pass).IsNull();
    await Assert.That(due.Pass!.Urgent).IsFalse().Because("a pass that is only due is spread over the period");
    await Assert.That(due.Pass.StartedAt).IsEqualTo(_now.AddHours(23.5)).Because("an audit half an interval early begins it");
    await Assert.That(asked.Pass!.Urgent).IsTrue().Because("a pass asked for runs at once, whenever the last one was");
  }

  [Test]
  public async Task APassAskedForMidPass_ReadsEveryStreamAfterTheAskAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    var streams = (await host.AppendAsync(5)).Order().ToList();
    var limits = new CoverageWalkLimits { StreamsPerQuery = 2 };
    var state = (await _openAsync(kept))!;
    var step = await kept.RecordPassPageAsync(state.Pass!.Step, await _pageAsync(coordinator, state, state.Pass.Position, limits), _now);

    await host.AssociateAsync("AddedMidPass");
    var visited = new List<string>();
    while (!step.Completed) {
      var page = await _pageAsync(coordinator, state, step.Position, limits);
      visited.Add($"{page.Gaps.Count}");
      step = await kept.RecordPassPageAsync(step.Step, page, _now);
    }

    await Assert.That((await _listedAsync(host)).Where(l => l.Perspective == "AddedMidPass").Select(l => l.Stream)).IsEquivalentTo(streams)
      .Because("the streams read before the perspective was added owe it a row too, so the pass goes round to them again");
    await Assert.That(visited.Count).IsEqualTo(4)
      .Because("it goes on from where it was and ends where it was asked, and never starts over: " + string.Join(",", visited));
    await Assert.That((await kept.ReadStatusAsync())!.RequestsPending).IsEqualTo(0);
  }

  [Test]
  public async Task APassAskedForInsideAStream_ReadsThatStreamAgainFromItsStartAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    var stream = (await host.AppendAsync(1, eventsEach: 5))[0];
    var limits = new CoverageWalkLimits { EventsPerQuery = 2 };
    var state = (await _openAsync(kept))!;
    await kept.RecordPassPageAsync(state.Pass!.Step, await _pageAsync(coordinator, state, state.Pass.Position, limits), _now);

    await host.AssociateAsync("AddedInsideTheStream");
    var reopened = (await _openAsync(kept))!;
    await _completePassAsync(coordinator, reopened, limits);

    await Assert.That(reopened.Pass!.Position).IsEquivalentTo(new CoverageWalkPosition(stream, null, string.Empty, []));
    await Assert.That((await _rowsAsync(host)).Single()).IsEqualTo((stream, (long?)5, (DateTimeOffset?)_now))
      .Because("what the pass had read of the stream was read before the perspective folded it");
  }

  [Test]
  public async Task TheStatus_SaysWhatIsVerified_WhatIsOpen_AndHowFarThePassIsAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await using var scope = host.Instance(out var coordinator);
    var kept = coordinator.CoverageVerification!;
    var streams = await host.AppendAsync(4, eventsEach: 5);
    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE stream_id = @id", ("id", streams[0]));
    var state = (await _openAsync(kept))!;
    await kept.RecordPassPageAsync(state.Pass!.Step,
      await _pageAsync(coordinator, state, state.Pass.Position, new CoverageWalkLimits { StreamsPerQuery = 2 }), _now);

    var during = (await kept.ReadStatusAsync())!;
    await _completePassAsync(coordinator, (await _openAsync(kept))!);
    var afterwards = (await kept.ReadStatusAsync())!;
    var health = await coordinator.GetIntegrityHealthAsync(8);
    await host.FoldAsync([streams[0]]);
    await _completePassAsync(coordinator, (await _openAsync(kept, _now.AddDays(1)))!, now: _now.AddDays(1));
    var clean = (await kept.ReadStatusAsync())!;

    await Assert.That((during.WholeStoreRead, during.PassUrgent, during.PassEvents, during.EstimatedEvents)).IsEqualTo((false, true, 10L, 20L));
    await Assert.That(during.PassPercent).IsEqualTo(50);
    await Assert.That((afterwards.WholeStoreRead, afterwards.GapStreams, afterwards.GapPairs, afterwards.PassStartedAt))
      .IsEqualTo((true, 1L, 1L, (DateTimeOffset?)null));
    await Assert.That((afterwards.LastPassPairsFound, afterwards.LastCleanPassAt)).IsEqualTo(((long?)1, (DateTimeOffset?)null));
    await Assert.That(health.Coverage).IsEqualTo(afterwards).Because("the health report states what the audit states");
    await Assert.That((clean.LastPassPairsFound, clean.LastCleanPassAt)).IsEqualTo(((long?)0, (DateTimeOffset?)_now.AddDays(1)));
  }

  // ---------------------------------------------------------------------------------------------

  private static Task<CoverageVerificationState?> _openAsync(
      IPerspectiveCoverageVerification kept, DateTimeOffset? now = null, bool fullPassNow = false) =>
    kept.OpenAsync(new CoverageVerificationRequest(now ?? _now, _period, TimeSpan.FromMinutes(30), fullPassNow));

  private static Task<CoverageWalkPage> _pageAsync(
      IWorkCoordinator coordinator, CoverageVerificationState state, CoverageWalkPosition from, CoverageWalkLimits limits) =>
    coordinator.ReadCoverageWalkPageAsync(new CoverageWalkQuery(_settle, int.MaxValue, null, from, limits) { JudgedThrough = state.JudgedThrough });

  private static async Task _completePassAsync(
      IWorkCoordinator coordinator, CoverageVerificationState state, CoverageWalkLimits? limits = null, DateTimeOffset? now = null) {
    var step = new CoveragePassStep(true, false, state.Pass!.Step, state.Pass.Position, 0);
    while (!step.Completed) {
      step = await coordinator.CoverageVerification!.RecordPassPageAsync(
        step.Step, await _pageAsync(coordinator, state, step.Position, limits ?? new CoverageWalkLimits()), now ?? _now);
    }
  }

  private static PerspectiveCoverageGap _gap(Guid stream, int events) =>
    new() { StreamId = stream, PerspectiveName = PERSPECTIVE, EventCount = events };

  private static async Task<Guid> _unstampedAsync(AuditedStoreHost host) {
    var stream = (await host.AppendAsync(1, folded: false))[0];
    await host.ExecuteAsync("UPDATE wh_event_store SET commit_sequence = NULL WHERE stream_id = @id", ("id", stream));
    return stream;
  }

  private static async Task _stampAsync(NpgsqlConnection connection, Guid stream) {
    await using var cmd = new NpgsqlCommand("UPDATE wh_event_store SET commit_sequence = nextval('wh_commit_seq') WHERE stream_id = @id", connection);
    cmd.Parameters.AddWithValue("id", stream);
    await cmd.ExecuteNonQueryAsync();
  }

  private static Task<long> _sequenceOfAsync(AuditedStoreHost host, Guid stream) =>
    host.ScalarAsync<long>("SELECT MAX(commit_sequence) FROM wh_event_store WHERE stream_id = @id", ("id", stream));

  private static async Task<long> _drawAsync(NpgsqlConnection connection) {
    await using var cmd = new NpgsqlCommand("SELECT nextval('wh_commit_seq')", connection);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _runAsync(NpgsqlConnection connection, string sql) {
    await using var cmd = new NpgsqlCommand(sql, connection);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<NpgsqlConnection> _connectAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task<string> _migrationAsync(string name) {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (!Directory.Exists(Path.Combine(directory!.FullName, "src", "Whizbang.Data.Postgres", "Migrations"))) {
      directory = directory.Parent;
    }
    var sql = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "src", "Whizbang.Data.Postgres", "Migrations", name));
    return sql.Replace("__SCHEMA__", "public", StringComparison.Ordinal);
  }

  private static async Task<List<(Guid Stream, string Perspective)>> _listedAsync(AuditedStoreHost host) {
    var listed = new List<(Guid, string)>();
    await using var cmd = new NpgsqlCommand("SELECT stream_id, perspective_name FROM wh_perspective_coverage_listed", host.Connection);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      listed.Add((reader.GetGuid(0), reader.GetString(1)));
    }
    return listed;
  }

  private static async Task<List<(Guid Stream, long? Events, DateTimeOffset? FoundAt)>> _rowsAsync(AuditedStoreHost host) {
    var rows = new List<(Guid, long?, DateTimeOffset?)>();
    await using var cmd = new NpgsqlCommand("SELECT stream_id, event_count, found_at FROM wh_perspective_coverage_listed", host.Connection);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), await reader.IsDBNullAsync(1) ? null : reader.GetInt64(1),
        await reader.IsDBNullAsync(2) ? null : reader.GetFieldValue<DateTimeOffset>(2)));
    }
    return rows;
  }
}
