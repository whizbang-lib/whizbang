// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A run whose first stored event is an item event is a run (#3359), whatever the lifecycle ledger recorded its stream as:
/// the policy of the item type never ends it, its recorded type is corrected before any policy acts on it, and the run's
/// own policy ends it once it is closed and idle. Driven end to end through <see cref="StreamDispositionStep"/> with the
/// real purger, so a run that is not protected is really deleted here.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1790_ARunIsNeverEndedByAnotherTypesPolicy.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class RunStreamTypedAsItemSqlTests : EFCoreTestBase {
  private const string RUN = "Probe.Typed.ImportSaga+InitiatedEvent";
  private const string COMPLETED = "Probe.Typed.ImportSaga+CompletedEvent";
  private const string ITEM = "Probe.Typed.ImportSaga+ItemStartedEvent";
  private const string ITEM_DONE = "Probe.Typed.ImportSaga+ItemCompletedEvent";
  private const string CLOSED_PREFIX = "saga-closed:ProbeTypedImport:";

  private const string FRAMEWORK_EVENT = "Whizbang.Sagas.SagaClosedEvent";
  // A hand-written event two sagas share, so it says that a stream is a run and not whose.
  private const string SHARED_EVENT = "Probe.Typed.SharedCompletedEvent";

  private static readonly RunStreamDeclaration[] _runs = [new(RUN, CLOSED_PREFIX)];
  private static readonly RunStreamEvent[] _events = [
    new(RUN, COMPLETED), new(RUN, SHARED_EVENT), new("Probe.Typed.OtherSaga+InitiatedEvent", SHARED_EVENT),
    new(null, FRAMEWORK_EVENT), new(null, "+InitiatedEvent", IsSuffix: true),
  ];
  private static readonly StreamEndOfLifePolicy _itemPolicy =
    new(ITEM, TimeSpan.FromDays(30), null, null, null, StreamLifecycleAction.Purge);

  private static readonly DateTimeOffset _t0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _itemIdle = TimeSpan.FromDays(30);
  private static readonly TimeSpan _runIdle = TimeSpan.FromDays(10);

  // What the saga generator's module initializer does for a [Saga].
  static RunStreamTypedAsItemSqlTests() {
    RunStreamDeclarations.Register(_runs[0]);
    RunStreamDeclarations.RegisterEvents(new RunStreamEvent(RUN, COMPLETED), new RunStreamEvent(null, FRAMEWORK_EVENT));
  }

  // ===== The issue's acceptance =====

  // What is picked is judged as a running service picks it: by the framework's index (#3383).
  [Before(Test)]
  public Task BuildTheOpenStreamIndexAsync() => OpenStreamIndex.BuildAsync(ConnectionString);

  [Test]
  public async Task ARunStoredWithAnItemEventFirst_IsNotPurgedByTheItemPolicy_HoweverOldAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN, ITEM_DONE, COMPLETED);

    await _runStepAsync(_t0.AddYears(5));
    await _runStepAsync(_t0.AddYears(6));

    await Assert.That(await _eventsAsync(conn, run)).IsEqualTo(4L)
      .Because("a stream that holds a run's event is a run, so the item type's purge may never delete it");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active")
      .Because("the recorded type is corrected, so the run's own policy applies from then on");
  }

  [Test]
  public async Task TheSameRun_IsArchivedByTheRunsOwnPolicy_OnceItIsClosedAndIdle_AndNotBeforeAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN, ITEM_DONE, COMPLETED);

    await _runStepAsync(_t0.AddDays(60));
    await _runStepAsync(_t0.AddDays(61));
    var whileOpen = await _ledgerRowAsync(conn, run);
    await _closeAsync(conn, run);
    await _runStepAsync(_t0.AddDays(62));

    await Assert.That(whileOpen).IsEqualTo($"{RUN}|Active").Because("an open run is not ended for being quiet (#2765)");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Archived")
      .Because("closed and idle for longer than the run type's IdleTtl, it is the run policy's to archive");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_archive WHERE stream_id = @s", ("s", run))).IsEqualTo(4L)
      .Because("the run's history is archived, not lost");
  }

  [Test]
  public async Task AnOrdinaryItemStream_IsStillPurgedOnTime_AndNotBeforeAsync() {
    await using var conn = await _openAsync();
    var item = await _streamAsync(conn, ITEM, ITEM_DONE);
    var due = _t0.AddHours(1) + _itemIdle;

    await _runStepAsync(due.AddSeconds(-1));
    var justBefore = await _eventsAsync(conn, item);
    await _runStepAsync(due);

    await Assert.That(justBefore).IsEqualTo(2L);
    await Assert.That(await _eventsAsync(conn, item)).IsEqualTo(0L).Because("the item policy still ends the streams that are items");
  }

  [Test]
  public async Task ALedgerRowTypedWronglyBeforeTheChange_IsCorrectedBeforeAnyPolicyCanActOnItAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN, COMPLETED);
    var item = await _streamAsync(conn, ITEM, ITEM_DONE);

    // Policies off: nothing decides about the stream, so only the walk over existing rows can correct it.
    await _runStepAsync(_t0.AddDays(400), enabled: false);

    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active");
    await Assert.That(await _ledgerRowAsync(conn, item)).IsEqualTo($"{ITEM}|Active").Because("a stream with no event of a run keeps its type");
    await Assert.That(await _eventsAsync(conn, run)).IsEqualTo(3L);
  }

  [Test]
  public async Task AnOlderInstanceRunningBesideANewerOne_CannotPurgeARunTheNewerOneCorrectedAsync() {
    await using var conn = await _openAsync();
    var pickedBefore = await _streamAsync(conn, ITEM, RUN, ITEM_DONE);
    // The older instance picked the stream as an item before the newer one ran, and only then goes on to end it.
    await _runStepAsync(_t0.AddDays(400), enabled: false);

    var sealedByOlder = await _scalarAsync<bool>(conn, "SELECT wh_seal_stream_if_unchanged(@s, 3, 'End-of-life policy (IdleTtl)', @now)",
      ("s", pickedBefore), ("now", _t0.AddDays(400)));
    var pickedByOlder = await _olderInstancePicksAsync(conn, _t0.AddDays(400));

    await Assert.That(sealedByOlder).IsFalse()
      .Because("an older instance purges an open stream only once this function has sealed it, so a refusal here is what stops it");
    await Assert.That(pickedByOlder).IsEmpty().Because("it is no longer a stream of the item type, so the older instance does not pick it again");
  }

  [Test]
  public async Task TheHoldOfACorrectedRun_IsSetOnce_AndNeverRenewedAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN);
    const string due = "SELECT COALESCE(EXTRACT(EPOCH FROM disposition_due_at)::bigint, 0) FROM wh_stream_lifecycle WHERE stream_id = @s";
    var corrected = _t0.AddDays(60);

    var held = new List<long>();
    foreach (var hours in (int[])[0, 1, 23, 24, 48]) {
      await _runStepAsync(corrected.AddHours(hours));
      held.Add(await _scalarAsync<long>(conn, due, ("s", run)));
    }

    var end = corrected.AddDays(1).ToUnixTimeSeconds();
    await Assert.That(held).IsEquivalentTo([end, end, end, 0L, 0L], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the hold ends a day after the correction, however many cycles look at the stream meanwhile");
  }

  // ===== What tells that a stream is a run =====

  [Test]
  public async Task AStreamHoldingAnotherEventOfTheRun_IsTheRunAsync() {
    await using var conn = await _openAsync();
    // The run's opening event never reached this service: only its completion did, after an item event.
    var run = await _streamAsync(conn, ITEM, COMPLETED);

    await _runStepAsync(_t0.AddYears(5));

    await Assert.That(await _eventsAsync(conn, run)).IsEqualTo(2L);
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active")
      .Because("a completion is stored only on its run's stream, so the stream is that run");
  }

  [Test]
  public async Task ARunTypedByAnotherOfItsEvents_IsArchivedByTheRunsPolicyOnceClosedAsync() {
    await using var conn = await _openAsync();
    await _runStepAsync(_t0, enabled: false);
    // Stored after the walk over the existing rows ended, so only the policy's own query can correct it.
    var run = await _streamAsync(conn, COMPLETED, RUN);
    await _closeAsync(conn, run);
    var before = await _ledgerRowAsync(conn, run);

    await _runStepAsync(_t0.AddDays(60));
    var corrected = await _ledgerRowAsync(conn, run);
    await _runStepAsync(_t0.AddDays(61));

    await Assert.That(before).IsEqualTo($"{COMPLETED}|Active").Because("the control: its type names no policy, so none ever picked it");
    await Assert.That(corrected).IsEqualTo($"{RUN}|Active").Because("a corrected stream is held for a day");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Archived");
  }

  [Test]
  public async Task TheClosedClaim_TellsWhichRunAStreamIs_WhenItsEventsDoNotAsync() {
    await using var conn = await _openAsync();
    // A reclaimed run keeps only the framework's closing event, which any saga's run has.
    var run = await _streamAsync(conn, ITEM, FRAMEWORK_EVENT);
    await _closeAsync(conn, run);
    // No event of a run at all, only the claim.
    var claimed = await _streamAsync(conn, ITEM);
    await _closeAsync(conn, claimed);

    await _declareAsync(_runs, _events);

    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active");
    await Assert.That(await _ledgerRowAsync(conn, claimed)).IsEqualTo($"{RUN}|Active");
  }

  [Test]
  [Arguments(FRAMEWORK_EVENT)]
  [Arguments("Probe.Retired.OldSaga+InitiatedEvent")]
  [Arguments(SHARED_EVENT)]
  public async Task AStreamWhoseRunTypeCannotBeTold_IsKept_AndLoggedAsync(string evidence) {
    await using var conn = await _openAsync();
    var kept = await _streamAsync(conn, ITEM, evidence);
    var log = new ListLogger();
    var ledger = _ledger(log);
    var now = _t0.AddYears(5);
    await ledger.DeclareRunStreamsAsync(_runs, _events, 500, now);

    var picked = await ledger.GetPolicyCandidatesAsync([_itemPolicy], now, 500);
    var again = await ledger.GetPolicyCandidatesAsync([_itemPolicy], now, 500);

    await Assert.That(picked).IsEmpty().Because("it is a run of some saga, and nobody can say which policy is its own");
    await Assert.That(again).IsEmpty();
    await Assert.That(await _ledgerRowAsync(conn, kept)).IsEqualTo($"{ITEM}|Active");
    await Assert.That(await _scalarAsync<DateTime>(conn, "SELECT disposition_due_at FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", kept)))
      .IsEqualTo(now.AddDays(1).UtcDateTime).Because("it is asked about once a day, so kept streams never fill every batch");
    await Assert.That(log.Messages.Where(m => m.Contains(kept.ToString(), StringComparison.Ordinal))).HasSingleItem();
    await Assert.That(log.Messages.Single()).Contains("kept 1 streams");
  }

  [Test]
  public async Task AStreamRecordedUnderARetiredRunsOwnType_IsStillEndedByThePolicySetForThatTypeAsync() {
    await using var conn = await _openAsync();
    const string retired = "Probe.Retired.OldSaga+InitiatedEvent";
    var run = await _streamAsync(conn, retired);
    await _declareAsync(_runs, _events);

    var picked = await _ledger().GetPolicyCandidatesAsync([_itemPolicy with { StreamType = retired }], _t0.AddYears(1), 500);

    await Assert.That(picked.Select(c => c.StreamId)).IsEquivalentTo([run])
      .Because("the application named exactly this run type, and the stream is what its type says");
  }

  [Test]
  public async Task AnArchivedPrefix_StillTellsThatTheStreamIsARunAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN, ITEM_DONE);
    await _executeAsync(conn, "SELECT * FROM wh_truncate_stream_prefix(@s, 2, TRUE)", ("s", run));
    await Assert.That(await _eventsAsync(conn, run)).IsEqualTo(1L).Because("precondition: the run's opening event left the hot store");

    await _runStepAsync(_t0.AddYears(5));

    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active");
    await Assert.That(await _eventsAsync(conn, run)).IsEqualTo(1L);
  }

  // ===== Every way a policy ends or cuts a stream =====

  [Test]
  public async Task ARunRecordedAsAnItem_IsNotCutByTheItemsVersionCapAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN, ITEM_DONE, COMPLETED);
    var item = await _streamAsync(conn, ITEM, ITEM_DONE, ITEM_DONE);
    var cap = new StreamEndOfLifePolicy(ITEM, null, null, 1, null, StreamLifecycleAction.Purge);
    await _declareAsync([], []);
    var control = await _ledger().GetPolicyCandidatesAsync([cap], _t0, 500);
    // Declared without the walk, so the pick itself has to find out.
    await _executeAsync(conn, "SELECT wh_declare_run_streams(ARRAY[@t]::text[], ARRAY['Event']::text[], ARRAY[@t]::text[])", ("t", RUN));

    var picked = await _ledger().GetPolicyCandidatesAsync([cap], _t0, 500);

    await Assert.That(control.Select(c => c.StreamId)).IsEquivalentTo([run, item]).Because("the control: by recorded type both are over the cap");
    await Assert.That(picked.Select(c => (c.StreamId, c.Trigger, c.LastVersion, c.ThroughVersion)))
      .IsEquivalentTo([(item, StreamEndOfLifeTrigger.VersionCap, 3L, (long?)2L)]).Because("an item policy may not discard a run's prefix either");
  }

  [Test]
  public async Task ARunCountedAgainstTheItemsByteCap_EndsNoItemStreamAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN);
    var item = await _streamAsync(conn, ITEM, ITEM_DONE);
    // The run is the least recently appended and holds the bytes; the item fits the cap once the run is no item.
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET approx_bytes = 1000, last_appended_bucket = @b, first_appended_at = LEAST(first_appended_at, @b) WHERE stream_id = @s",
      ("b", _t0.AddHours(1)), ("s", run));
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET approx_bytes = 10 WHERE stream_id = @s", ("s", item));
    var cap = new StreamEndOfLifePolicy(ITEM, null, null, null, 100, StreamLifecycleAction.Purge);
    await _executeAsync(conn, "SELECT wh_declare_run_streams(ARRAY[@t]::text[], ARRAY['Event']::text[], ARRAY[@t]::text[])", ("t", RUN));

    var first = await _ledger().GetPolicyCandidatesAsync([cap], _t0, 500);
    var second = await _ledger().GetPolicyCandidatesAsync([cap], _t0, 500);

    await Assert.That(first).IsEmpty().Because("the item was over the cap only because the run's bytes were counted with it");
    await Assert.That(second).IsEmpty().Because("without the run the items fit the cap");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active");
  }

  [Test]
  public async Task ASealedRunRecordedAsAnItem_IsArchived_NotPurgedAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN, COMPLETED);
    await _executeAsync(conn, "SELECT * FROM wh_finalize_stream(@s, 'ended', @at)", ("s", run), ("at", _t0));
    await _executeAsync(conn, "SELECT wh_declare_run_streams(ARRAY[@t]::text[], ARRAY['Event']::text[], ARRAY[@t]::text[])", ("t", RUN));
    await _ledger().SetDueAsync(run, _t0);

    var due = await _ledger().GetDueAsync(_t0, 500);
    await _runStepAsync(_t0);

    await Assert.That(due).IsEquivalentTo([new DueStreamDisposition(run, StreamDispositionReadiness.Ready, RUN)]);
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Archived")
      .Because("the disposition of a sealed stream is its type's action, and the item type's would have purged it");
  }

  [Test]
  public async Task ASealedRunWhoseTypeCannotBeTold_IsArchived_NotPurgedAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, FRAMEWORK_EVENT);
    await _executeAsync(conn, "SELECT * FROM wh_finalize_stream(@s, 'ended', @at)", ("s", run), ("at", _t0));
    await _ledger().SetDueAsync(run, _t0);
    await _declareAsync(_runs, _events);

    var due = await _ledger().GetDueAsync(_t0, 500);
    await _runStepAsync(_t0);

    await Assert.That(due.Single().StreamType).IsEqualTo(string.Empty).Because("no configuration can name an empty type, so the default action applies");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{ITEM}|Archived");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_archive WHERE stream_id = @s", ("s", run))).IsEqualTo(2L);
  }

  // ===== Beside an older instance, and before anything is declared =====

  [Test]
  public async Task ARunAnInstancePickedBeforeItWasKnownToBeOne_IsNotSealedAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN);
    var item = await _streamAsync(conn, ITEM, ITEM_DONE);
    await _executeAsync(conn, "SELECT wh_declare_run_streams(ARRAY[@t]::text[], ARRAY['Event']::text[], ARRAY[@t]::text[])", ("t", RUN));

    var sealedRun = await _ledger().SealIfUnchangedAsync(run, 2, "policy", _t0);
    var sealedItem = await _ledger().SealIfUnchangedAsync(item, 2, "policy", _t0);

    await Assert.That(sealedRun).IsFalse().Because("the seal is the last step before a purge, and it asks what the stream is");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active");
    await Assert.That(sealedItem).IsTrue();
  }

  [Test]
  public async Task UntilAnInstanceHasDeclaredItsRuns_NothingIsOffered_Due_OrSealedAsync() {
    await using var conn = await _openAsync();
    var open = await _streamAsync(conn, ITEM, RUN);
    var sealedStream = await _streamAsync(conn, ITEM, ITEM_DONE);
    await _executeAsync(conn, "SELECT * FROM wh_finalize_stream(@s, 'ended', @at)", ("s", sealedStream), ("at", _t0));
    await _ledger().SetDueAsync(sealedStream, _t0);

    var picked = await _olderInstancePicksAsync(conn, _t0.AddYears(1));
    var due = await _ledger().GetDueAsync(_t0, 500);
    var sealedIt = await _ledger().SealIfUnchangedAsync(open, 2, "policy", _t0);
    await _declareAsync(_runs, _events);

    await Assert.That(picked).IsEmpty().Because("an older instance that runs first after the upgrade must wait, not guess");
    await Assert.That(due).IsEmpty();
    await Assert.That(sealedIt).IsFalse();
    await Assert.That((await _ledger().GetDueAsync(_t0, 500)).Select(d => d.StreamId)).IsEquivalentTo([sealedStream])
      .Because("the control: once declared, the disposition runs");
  }

  // ===== Declaring, and the walk over the existing rows =====

  [Test]
  public async Task Declaring_AddsWhatIsNew_NeverRemoves_AndWalksTheRowsAgainOnlyForSomethingNewAsync() {
    await using var conn = await _openAsync();
    _ = await _streamAsync(conn, ITEM);
    var ledger = _ledger();

    var nothing = await ledger.DeclareRunStreamsAsync([], [], 500, _t0);
    var first = await ledger.DeclareRunStreamsAsync(_runs, _events, 500, _t0);
    var same = await ledger.DeclareRunStreamsAsync(_runs, _events, 500, _t0);
    // A later version of the application that retired the run declares nothing.
    var fewer = await ledger.DeclareRunStreamsAsync([], [], 500, _t0);
    var stored = await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_run_stream_declarations WHERE kind <> 'Declared'");
    var another = await ledger.DeclareRunStreamsAsync([new RunStreamDeclaration("Probe.Typed.Other", "other:")], [], 500, _t0);

    int[] visited = [nothing, first, same, fewer, another];
    await Assert.That(visited).IsEquivalentTo([0, 1, 0, 0, 1], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the rows are walked once per set of declarations, and an application with no run never walks them");
    await Assert.That(stored).IsEqualTo((_runs.Length * 2) + _events.Length).Because("a retired run type stays known");
  }

  [Test]
  public async Task TheWalk_IsBounded_Resumes_AndStepsAsideForAnotherCallerAsync() {
    await using var conn = await _openAsync();
    Guid[] runs = [await _streamAsync(conn, ITEM, RUN), await _streamAsync(conn, ITEM, RUN), await _streamAsync(conn, ITEM, RUN)];
    await _executeAsync(conn, "SELECT wh_declare_run_streams(ARRAY[@t]::text[], ARRAY['Event']::text[], ARRAY[@t]::text[])", ("t", RUN));
    const string batch = "SELECT wh_correct_run_stream_types_batch(2, NOW())";
    const string corrected = "SELECT count(*) FROM wh_stream_lifecycle WHERE stream_type = @t";

    await using var other = await _openAsync();
    int busy;
    await using (var tx = await other.BeginTransactionAsync()) {
      await _executeAsync(other, "SELECT 1 FROM wh_settings WHERE setting_key = 'run_stream_type_walk_cursor' FOR UPDATE");
      busy = await _scalarAsync<int>(conn, batch);
      await tx.RollbackAsync();
    }
    var first = await _scalarAsync<int>(conn, batch);
    var afterFirst = await _scalarAsync<long>(conn, corrected, ("t", RUN));
    var second = await _scalarAsync<int>(conn, batch);
    var end = await _scalarAsync<int>(conn, batch);
    var done = await _scalarAsync<int>(conn, batch);

    int[] answers = [busy, first, second, end, done];
    await Assert.That(answers).IsEquivalentTo([-1, 2, 1, 0, 0], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(afterFirst).IsEqualTo(2L);
    await Assert.That(await _scalarAsync<long>(conn, corrected, ("t", RUN))).IsEqualTo((long)runs.Length);
  }

  [Test]
  public async Task TheWalk_StopsAfterItsRoundsForOneCycle_AndGoesOnInTheNextAsync() {
    await using var conn = await _openAsync();
    for (var i = 0; i < 21; i++) {
      _ = await _streamAsync(conn, ITEM);
    }

    var first = await _ledger().DeclareRunStreamsAsync(_runs, _events, 1, _t0);
    var second = await _ledger().DeclareRunStreamsAsync(_runs, _events, 1, _t0);

    await Assert.That(first).IsEqualTo(20).Because("one maintenance cycle walks at most twenty batches");
    await Assert.That(second).IsEqualTo(1);
  }

  [Test]
  public async Task TheWalk_WaitsForTheLedgersOwnBackfillAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN);
    await _executeAsync(conn, "UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'stream_lifecycle_backfill_version'");

    await _declareAsync(_runs, _events);
    var during = await _ledgerRowAsync(conn, run);
    await _executeAsync(conn, "UPDATE wh_settings SET setting_value = '1' WHERE setting_key = 'stream_lifecycle_backfill_version'");
    await _declareAsync(_runs, _events);

    await Assert.That(during).IsEqualTo($"{ITEM}|Active").Because("the backfill writes each row's type from the first event, over any correction");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{RUN}|Active");
  }

  [Test]
  public async Task ARunWhoseLedgerRowAnAppendHolds_IsLeftAlone_WithoutWaitingAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN);
    await _executeAsync(conn, "SELECT wh_declare_run_streams(ARRAY[@t]::text[], ARRAY['Event']::text[], ARRAY[@t]::text[])", ("t", RUN));
    await using var appender = await _openAsync();
    await using var tx = await appender.BeginTransactionAsync();
    await _executeAsync(appender, "SELECT 1 FROM wh_stream_lifecycle WHERE stream_id = @s FOR UPDATE", ("s", run));
    await _executeAsync(conn, "SET lock_timeout = '1ms'");

    var picked = await _olderInstancePicksAsync(conn, _t0.AddYears(1));
    await tx.RollbackAsync();

    await Assert.That(picked).IsEmpty().Because("what the stream is decides, not whether its row could be written");
    await Assert.That(await _ledgerRowAsync(conn, run)).IsEqualTo($"{ITEM}|Active").Because("the row was held, so the next call corrects it");
  }

  [Test]
  public async Task WhatWasCorrected_IsLoggedOnce_AndAnotherWarningOfTheConnectionIsNotAsync() {
    await using var conn = await _openAsync();
    var run = await _streamAsync(conn, ITEM, RUN);
    var log = new ListLogger();
    // A database whose connections raise a warning of their own beside the ledger's.
    var ledger = new PostgresStreamDispositionLedger(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: "public"), log);
    await _executeAsync(conn, """
      CREATE FUNCTION probe_warns() RETURNS TRIGGER AS $$ BEGIN RAISE WARNING 'something else'; RETURN NULL; END; $$ LANGUAGE plpgsql;
      CREATE TRIGGER probe_warns AFTER INSERT ON wh_run_stream_declarations FOR EACH STATEMENT EXECUTE FUNCTION probe_warns();
      """);

    await ledger.DeclareRunStreamsAsync(_runs, _events, 500, _t0);
    await ledger.DeclareRunStreamsAsync(_runs, _events, 500, _t0);

    await Assert.That(log.Messages).HasSingleItem();
    await Assert.That(log.Messages[0]).Contains($"{run} ({ITEM}, is {RUN})");
  }

  [Test]
  public async Task TheLedger_RefusesWhatItCannotDeclareAsync() {
    await Assert.That(() => _ledger().DeclareRunStreamsAsync(null!, [], 1, _t0)).Throws<ArgumentNullException>();
    await Assert.That(() => _ledger().DeclareRunStreamsAsync([], null!, 1, _t0)).Throws<ArgumentNullException>();
    await Assert.That(() => _ledger().DeclareRunStreamsAsync([], [], 0, _t0)).Throws<ArgumentOutOfRangeException>();
  }

  // ===== Helpers =====

  private PostgresArchiveConnection _database() => new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);

  private PostgresStreamDispositionLedger _ledger(ILogger<PostgresStreamDispositionLedger>? logger = null) => new(_database(), logger);

  private Task<int> _declareAsync(IReadOnlyList<RunStreamDeclaration> runs, IReadOnlyList<RunStreamEvent> events) =>
    _ledger().DeclareRunStreamsAsync(runs, events, 500, _t0);

  private static Task _closeAsync(NpgsqlConnection conn, Guid run) =>
    _executeAsync(conn, "INSERT INTO wh_unique_emission_claims (claim_key, claimed_by_event_id) VALUES (@k, @e)",
      ("k", CLOSED_PREFIX + run), ("e", (Guid)TrackedGuid.New()));

  private sealed class ListLogger : ILogger<PostgresStreamDispositionLedger> {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Messages.Add(formatter(state, exception));
  }

  // The lifecycle options a host binds: items purged after 30 idle days, runs archived after 10, as an application sets them.
  private StreamLifecycleOptions _lifecycle(bool enabled) {
    var services = new ServiceCollection();
    services.AddSingleton<IArchiveStore>(new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync));
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamLifecycle:Enabled"] = enabled ? "true" : "false",
      [$"Whizbang:StreamLifecycle:Types:{ITEM}:IdleTtl"] = _itemIdle.ToString("c"),
      [$"Whizbang:StreamLifecycle:Types:{ITEM}:Action"] = "Purge",
      [$"Whizbang:StreamLifecycle:Types:{RUN}:IdleTtl"] = _runIdle.ToString("c"),
      [$"Whizbang:StreamLifecycle:Types:{RUN}:Action"] = "Archive",
    }).Build());
    services.AddWhizbangWorkers();
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;
  }

  // One maintenance cycle of the disposition step at `now`, with the real ledger, archive store and purger.
  private async Task _runStepAsync(DateTimeOffset now, bool enabled = true) {
    await using var provider = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(_ledger())
      .AddSingleton<IArchiveStore>(new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync))
      .AddSingleton<IStreamPurger>(new PostgresStreamPurger(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync))
      .AddSingleton(Options.Create(_lifecycle(enabled)))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions()))
      .BuildServiceProvider();
    await new StreamDispositionStep(new FakeTimeProvider(now), NullLogger<StreamDispositionStep>.Instance).RunAsync(provider, CancellationToken.None);
  }

  // The candidates of an instance of the version before, which passes the item policy and the run types it has a trigger for.
  private static async Task<List<Guid>> _olderInstancePicksAsync(NpgsqlConnection conn, DateTimeOffset now) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT candidate_stream_id FROM wh_stream_policy_candidates(@now, 500, ARRAY[@item]::text[], ARRAY[1]::bigint[], " +
      "ARRAY[NULL]::bigint[], ARRAY[NULL]::bigint[], ARRAY[NULL]::bigint[], ARRAY[]::text[], ARRAY[]::text[])";
    cmd.Parameters.AddWithValue(nameof(now), now);
    cmd.Parameters.AddWithValue("item", ITEM);
    var picked = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      picked.Add(reader.GetGuid(0));
    }
    return picked;
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  // A stream of one event per type, in order, stored by the outbox emit chain, its ledger row last appended to at _t0.
  private static async Task<Guid> _streamAsync(NpgsqlConnection conn, params string[] types) {
    var stream = (Guid)TrackedGuid.New();
    await _appendAsync(conn, stream, types);
    return stream;
  }

  private static async Task _appendAsync(NpgsqlConnection conn, Guid stream, params string[] types) {
    var instance = (Guid)TrackedGuid.New();
    var ids = types.Select(_ => (Guid)TrackedGuid.New()).ToArray();
    for (var i = 0; i < types.Length; i++) {
      await _executeAsync(conn, """
        INSERT INTO wh_outbox
          (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
           status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
        VALUES
          (@id, 'run-topic', @type, 'env', jsonb_build_object('p', jsonb_build_object('n', 1)),
           '{}'::jsonb, NULL, 1, 0, @inst, @lease, 0, @sid, true, 0, @now)
        """,
        ("id", ids[i]), ("type", types[i] + ", Probe.Typed"), ("inst", instance), ("lease", _t0.AddMinutes(5)), ("sid", stream), ("now", _t0));
    }
    await using var emit = conn.CreateCommand();
    emit.CommandText = "SELECT _emit_event_store_chain(@ids, @inst, @lease, @now, 10000)";
    emit.Parameters.AddWithValue(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
    emit.Parameters.AddWithValue("inst", instance);
    emit.Parameters.AddWithValue("lease", _t0.AddMinutes(5));
    emit.Parameters.AddWithValue("now", _t0);
    _ = await emit.ExecuteScalarAsync();
  }

  private static Task<long> _eventsAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", stream));

  // The stream's ledger row as type|state, or "none" once a purge removed it.
  private static Task<string> _ledgerRowAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync<string>(conn,
      "SELECT COALESCE((SELECT stream_type || '|' || state FROM wh_stream_lifecycle WHERE stream_id = @s), 'none')", ("s", stream));

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
