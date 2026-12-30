// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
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
/// A run that finished before the framework took closed claims (#3355, migration 1791), against a database the EF Core driver
/// migrated: its stream shows it ended, so its end-of-life policy ends it once past its trigger. A run nothing ended stays,
/// however old, as does one opened again since; one with a message still waiting is not ended early; and no claim is written.
/// </summary>
/// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1791_ARunThatEndedBeforeClosedClaimsIsFound.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1821_ARunsEventsAreReadByItsStream.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class EndedRunWithoutClaimSqlTests : EFCoreTestBase {
  private const string RUN_TYPE = "Probe.Runs.RunSaga+InitiatedEvent";
  private const string INITIATED = RUN_TYPE + ", Probe.Runs";
  private const string ITEM = "Probe.Runs.RunSaga+ItemCompletedEvent, Probe.Runs";
  private const string ITEM_TYPE = "Probe.Runs.RunSaga+ItemCompletedEvent";
  private const string COMPLETED = "Probe.Runs.RunSaga+CompletedEvent, Probe.Runs";
  private const string RESET = "Probe.Runs.RunSaga+ResetEvent, Probe.Runs";
  private const string CLOSED_PREFIX = "saga-closed:Run:";
  private static readonly DateTimeOffset _t0 = new(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _idle = TimeSpan.FromDays(90);
  private static readonly TimeSpan _grace = TimeSpan.FromDays(7);
  // The newest append was in the 09:00 hour, so the stream is certainly idle from 10:00 on.
  private static readonly DateTimeOffset _pastIdle = _t0.AddHours(1) + _idle;

  private PostgresStreamDispositionLedger _ledger(string? schema = null) =>
    new(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, schema));

  // What an instance that runs the saga declares before anything is offered to a policy (#3359).
  private Task<int> _declareAsync() =>
    _ledger().DeclareRunStreamsAsync([new RunStreamDeclaration(RUN_TYPE, CLOSED_PREFIX)], [
      new RunStreamEvent(RUN_TYPE, COMPLETED.Split(',')[0]), new RunStreamEvent(RUN_TYPE, RESET.Split(',')[0]),
    ], 500, _t0);

  private static StreamEndOfLifePolicy _policy(TimeSpan? idle = null, TimeSpan? age = null, long? cap = null) =>
    new(RUN_TYPE, idle, age, null, cap, StreamLifecycleAction.Archive) {
      ClosedClaimKeyPrefixes = [CLOSED_PREFIX],
      RunEndings = _endings(),
    };

  private static RunEndingEvent[] _endings() =>
    [new(RUN_TYPE, COMPLETED), new(RUN_TYPE, INITIATED, Reopens: true), new(RUN_TYPE, RESET, Reopens: true)];

  // ===== End to end =====

  // What is picked is judged as a running service picks it: by the framework's index (#3383).
  [Before(Test)]
  public Task BuildTheOpenStreamIndexAsync() => OpenStreamIndex.BuildAsync(ConnectionString);

  [Test]
  public async Task ARunWhoseStreamShowsItEnded_WithNoClosedClaim_IsArchivedOncePastItsIdleTime_AndNotBeforeAsync() {
    var ended = await _runAsync(INITIATED, ITEM, COMPLETED);
    var open = await _runAsync(INITIATED, ITEM);
    var clock = new FakeTimeProvider(_pastIdle - TimeSpan.FromSeconds(1));

    await _stepAsync(clock);
    var before = await _stateAsync(ended);
    clock.Advance(TimeSpan.FromSeconds(1));
    await _stepAsync(clock);
    var after = (Ended: await _stateAsync(ended), Open: await _stateAsync(open));
    clock.Advance(TimeSpan.FromDays(3650));
    await _stepAsync(clock);
    await _stepAsync(clock);

    await Assert.That(before).IsEqualTo("Active");
    await Assert.That(after).IsEqualTo(("Archived", "Active"));
    await Assert.That(await _stateAsync(open)).IsEqualTo("Active").Because("a run nothing ended stays, however old");
    await Assert.That(await _countAsync("SELECT count(*) FROM wh_unique_emission_claims")).IsEqualTo(0L)
      .Because("a closed claim written late would arm a reclaim on the run's stream and refuse work on it");
  }

  [Test]
  public async Task ARunThatEnded_WithAMessageStillWaiting_IsNotEndedEarly_AndIsOnceItLandedAsync() {
    var run = await _runAsync(INITIATED, COMPLETED);
    var message = await _waitingAsync(run, outbox: true);
    var clock = new FakeTimeProvider(_pastIdle);

    await _stepAsync(clock);
    var whileWaiting = await _stateAsync(run);
    await _executeAsync("UPDATE wh_outbox SET processed_at = now() WHERE message_id = @m", ("m", message));
    clock.Advance(TimeSpan.FromDays(1));
    await _stepAsync(clock);
    await _stepAsync(clock);

    await Assert.That(whileWaiting).IsEqualTo("Active");
    await Assert.That(await _stateAsync(run)).IsEqualTo("Archived");
  }

  /// <summary>
  /// A service that only receives a run's stream registers no closed claim prefix for it. Its policy ends the stream once
  /// idle, with no claim, whether or not the events that end a run are known there and whether or not one is on the stream.
  /// </summary>
  [Test]
  public async Task AServiceThatOnlyReceivesTheRuns_StillArchivesThemWithNoClaim_AndAsksNothingOfThemAsync() {
    var ended = await _runAsync(INITIATED, COMPLETED);
    var notEnded = await _runAsync(INITIATED, ITEM);
    var received = _policy(idle: _idle) with { ClosedClaimKeyPrefixes = [] };

    var unclosed = await _ledger().GetUnclosedRunsAsync([received], _pastIdle, _grace, 10);
    var picked = await _ledger().GetPolicyCandidatesAsync([received], _pastIdle, 10);
    await _stepAsync(new FakeTimeProvider(_pastIdle), runsTheSaga: false);

    await Assert.That(unclosed).IsEmpty();
    await Assert.That(picked.Select(c => c.StreamId)).IsEquivalentTo([ended, notEnded]);
    await Assert.That((await _stateAsync(ended), await _stateAsync(notEnded))).IsEqualTo(("Archived", "Archived"));
  }

  // ===== The lookup =====

  [Test]
  [Arguments(StreamEndOfLifeTrigger.IdleTtl, null)]
  [Arguments(StreamEndOfLifeTrigger.MaxAge, null)]
  [Arguments(StreamEndOfLifeTrigger.TenantByteCap, "public")]
  public async Task ARunWhoseStreamShowsItEnded_IsFoundOncePastItsTrigger_AndNotBeforeAsync(StreamEndOfLifeTrigger trigger, string? schema) {
    var run = await _runAsync(INITIATED, ITEM, COMPLETED);
    var policy = trigger switch {
      StreamEndOfLifeTrigger.IdleTtl => _policy(idle: _idle),
      StreamEndOfLifeTrigger.MaxAge => _policy(age: _idle),
      _ => _policy(cap: 1),
    };
    var past = trigger == StreamEndOfLifeTrigger.TenantByteCap ? _t0.AddHours(1) + _grace : _pastIdle;
    var not = trigger == StreamEndOfLifeTrigger.MaxAge ? _t0 + _idle - TimeSpan.FromMilliseconds(1) : past - TimeSpan.FromMilliseconds(1);

    var before = await _ledger(schema).GetUnclosedRunsAsync([policy], not, _grace, 10);
    var after = await _ledger(schema).GetUnclosedRunsAsync([policy], past, _grace, 10);

    await Assert.That(before).IsEmpty();
    await Assert.That(after).IsEquivalentTo([new UnclosedRun(new StreamPolicyCandidate(run, RUN_TYPE, trigger, 3, null), UnclosedRunState.Ended)]);
  }

  [Test]
  public async Task ARunWithNoEnding_OrOpenedAgainSince_IsOpenAsync() {
    var never = await _runAsync(INITIATED, ITEM);
    var unknown = await _runAsync("Probe.Runs.Unknown, Probe.Runs");
    await _executeAsync("UPDATE wh_stream_lifecycle SET stream_type = @t WHERE stream_id = @s", ("t", RUN_TYPE), ("s", unknown));
    var reset = await _runAsync(INITIATED, COMPLETED, RESET, ITEM);
    var endedAgain = await _runAsync(INITIATED, COMPLETED, RESET, ITEM, COMPLETED, ITEM);

    var runs = await _statesAsync();

    await Assert.That(runs[never]).IsEqualTo(UnclosedRunState.Open);
    await Assert.That(runs[unknown]).IsEqualTo(UnclosedRunState.Open);
    await Assert.That(runs[reset]).IsEqualTo(UnclosedRunState.Open).Because("an item was put back after the run completed, and it has not completed since");
    await Assert.That(runs[endedAgain]).IsEqualTo(UnclosedRunState.Ended).Because("the newest event that decides says it ended; an item landing late does not reopen it");
  }

  [Test]
  public async Task ARunThatEnded_WithAMessageStillWaiting_HasWorkPendingAsync() {
    var outbox = await _runAsync(INITIATED, COMPLETED);
    var inbox = await _runAsync(INITIATED, COMPLETED);
    _ = await _waitingAsync(outbox, outbox: true);
    _ = await _waitingAsync(inbox, outbox: false);

    var runs = await _statesAsync();

    await Assert.That(runs[outbox]).IsEqualTo(UnclosedRunState.WorkPending);
    await Assert.That(runs[inbox]).IsEqualTo(UnclosedRunState.WorkPending);
  }

  [Test]
  public async Task AClosedRun_AndARunQuietForLessThanTheGrace_AreNotAsked_AndNoMoreThanTheLimitAreAsync() {
    var closed = await _runAsync(INITIATED, COMPLETED);
    await _executeAsync("INSERT INTO wh_unique_emission_claims (claim_key, claimed_by_event_id) VALUES (@k, @e)", ("k", CLOSED_PREFIX + closed), ("e", Guid.CreateVersion7()));
    var recent = await _runAsync(INITIATED, COMPLETED);
    await _executeAsync("UPDATE wh_stream_lifecycle SET last_appended_bucket = @b, first_appended_at = LEAST(first_appended_at, @b) WHERE stream_id = @s", ("b", _pastIdle.AddDays(-6)), ("s", recent));
    var oldest = await _runAsync(INITIATED, COMPLETED);
    await _executeAsync("UPDATE wh_stream_lifecycle SET last_appended_bucket = @b, first_appended_at = LEAST(first_appended_at, @b) WHERE stream_id = @s", ("b", _t0.AddDays(-1)), ("s", oldest));
    var next = await _runAsync(INITIATED, COMPLETED);

    var byAge = await _ledger().GetUnclosedRunsAsync([_policy(age: TimeSpan.FromDays(1))], _pastIdle, _grace, 10);
    var limited = await _ledger().GetUnclosedRunsAsync([_policy(age: TimeSpan.FromDays(1))], _pastIdle, _grace, 1);

    await Assert.That(byAge.Select(r => r.Stream.StreamId)).IsEquivalentTo([oldest, next], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a closed run is the policy's already, and one appended to six days ago may still be closing");
    await Assert.That(limited.Select(r => r.Stream.StreamId)).IsEquivalentTo([oldest]);
  }

  [Test]
  public async Task APolicyWithNoRunEndings_AsksNothingAsync() {
    _ = await _runAsync(INITIATED, COMPLETED);

    await Assert.That(await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle) with { RunEndings = [] }], _pastIdle, _grace, 10)).IsEmpty();
    await Assert.That(async () => await _ledger().GetUnclosedRunsAsync(null!, _pastIdle, _grace, 10)).Throws<ArgumentNullException>();
  }

  // ===== Beside the check of what a stream is (#3359, migration 1790) =====

  /// <summary>
  /// The real case: a run stored with an item event first, so recorded as an item, that ended before closed claims were
  /// taken, in the service that runs the saga, which purges its item streams. It is corrected and held for a day, then its
  /// own policy ends it, archived with every event; the item policy never touches it.
  /// </summary>
  [Test]
  public async Task AnOldMisfiledRun_ThatEndedWithNoClaim_IsCorrected_HeldADay_ThenArchivedByItsOwnPolicy_NeverPurgedAsync() {
    var run = await _runAsync(ITEM, INITIATED, COMPLETED);
    var item = await _runAsync(ITEM, ITEM);
    var clock = new FakeTimeProvider(_pastIdle);
    await Assert.That(await _rowAsync(run)).IsEqualTo($"{ITEM_TYPE}|Active").Because("the control: the ledger recorded the run as an item");

    await _stepAsync(clock);
    var corrected = await _rowAsync(run);
    clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
    await _stepAsync(clock);
    var held = await _rowAsync(run);
    var hotWhileHeld = await _countAsync("SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", run));
    clock.Advance(TimeSpan.FromSeconds(1));
    await _stepAsync(clock);

    await Assert.That(corrected).IsEqualTo($"{RUN_TYPE}|Active");
    await Assert.That(held).IsEqualTo($"{RUN_TYPE}|Active").Because("an instance that picked it as an item before the correction must have given up on it first");
    await Assert.That(hotWhileHeld).IsEqualTo(3L);
    await Assert.That(await _rowAsync(run)).IsEqualTo($"{RUN_TYPE}|Archived");
    await Assert.That(await _countAsync("SELECT count(*) FROM wh_event_archive WHERE stream_id = @s", ("s", run))).IsEqualTo(3L).Because("its history is kept");
    await Assert.That(await _countAsync("SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", item))).IsEqualTo(0L)
      .Because("the control: the item policy did purge, so a run left under it would be gone");
    await Assert.That(await _countAsync("SELECT count(*) FROM wh_unique_emission_claims WHERE claim_key LIKE 'saga-%'")).IsEqualTo(0L);
  }

  [Test]
  public async Task ARunJustCorrected_IsNotFoundBeforeItsHoldIsOverAsync() {
    var run = await _runAsync(ITEM, INITIATED, COMPLETED);
    _ = await _ledger().GetPolicyCandidatesAsync([new StreamEndOfLifePolicy(ITEM_TYPE, TimeSpan.FromDays(1), null, null, null, StreamLifecycleAction.Purge)], _pastIdle, 10);
    var corrected = await _rowAsync(run);

    var held = await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle)], _pastIdle, _grace, 10);
    await _ledger().SetDueAsync(run, null);
    var released = await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle)], _pastIdle, _grace, 10);

    await Assert.That(corrected).IsEqualTo($"{RUN_TYPE}|Active").Because("the control: the pick for the item policy corrected it");
    await Assert.That(held).IsEmpty();
    await Assert.That(released.Select(r => (r.Stream.StreamId, r.State))).IsEquivalentTo([(run, UnclosedRunState.Ended)]).Because("the control: only the hold kept it back");
  }

  [Test]
  public async Task UntilAnInstanceHasDeclaredItsRuns_NothingIsFoundAsync() {
    var run = await _storeAsync(INITIATED, COMPLETED);

    var before = await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle)], _pastIdle, _grace, 10);
    _ = await _declareAsync();
    var after = await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle)], _pastIdle, _grace, 10);

    await Assert.That(before).IsEmpty();
    await Assert.That(after.Select(r => r.Stream.StreamId)).IsEquivalentTo([run]);
  }

  /// <summary>
  /// The work is bounded by the limit: with sixteen times the runs, one call reads no event of a run it did not pick, the
  /// same rows of the archive, and probes the claims as often. Counted by the database in the call's own transaction, never
  /// timed. It holds whatever the statistics say (#3405): the plan may read a picked run's newest event alone or all three,
  /// but told that hardly any event ends a run, it once read every ending event in the store for each run.
  /// </summary>
  [Test]
  [Arguments(EventStatistics.None)]
  [Arguments(EventStatistics.Fresh)]
  [Arguments(EventStatistics.Stale)]
  public async Task HoweverManyRunsAreUnclosed_OneCallReadsNoMoreStreamsThanItsLimitAsync(EventStatistics statistics) {
    const int LIMIT = 3;
    // One index scan and at most its three events for each run picked.
    const long MOST_READS = LIMIT * (1 + 3);
    // Autovacuum would write statistics of its own at a moment nothing here chooses.
    await _executeAsync("ALTER TABLE wh_event_store SET (autovacuum_enabled = false)");
    if (statistics == EventStatistics.Stale) {
      // A store that held items alone when it was last analyzed: to the planner, no event ends a run.
      for (var i = 0; i < 20; i++) {
        _ = await _storeAsync(ITEM, ITEM, ITEM);
      }
      await _executeAsync("ANALYZE wh_event_store");
    }

    var few = await _afterRunsAsync(6);
    var many = await _afterRunsAsync(90);

    await Assert.That(few.Found).IsEqualTo(3L);
    await Assert.That(few.Events).IsGreaterThan(0L).Because("the control: the events decide, so some are read");
    await Assert.That(few.Events).IsLessThanOrEqualTo(MOST_READS);
    await Assert.That(many.Events).IsLessThanOrEqualTo(MOST_READS);
    await Assert.That(many with { Events = few.Events }).IsEqualTo(few);

    async Task<CallReads> _afterRunsAsync(int runs) {
      for (var i = 0; i < runs; i++) {
        _ = await _runAsync(INITIATED, ITEM, COMPLETED);
      }
      if (statistics == EventStatistics.Fresh) {
        await _executeAsync("ANALYZE wh_event_store");
      }
      return await _readsOfOneCallAsync(LIMIT);
    }
  }

  /// <summary>What the planner knows of the event store when the call is planned.</summary>
  public enum EventStatistics {
    /// <summary>The table was never analyzed.</summary>
    None,
    /// <summary>It was analyzed just before the call.</summary>
    Fresh,
    /// <summary>It was analyzed before it held an event that ends a run.</summary>
    Stale,
  }

  private sealed record CallReads(long Found, long Events, long Archived, long ClaimProbes);

  /// <summary>
  /// Runs recorded under another event of their own are wh_stream_policy_candidates' to correct, a batch a cycle. This call
  /// neither reads nor locks them, however many there are.
  /// </summary>
  [Test]
  public async Task RunsRecordedUnderAnotherOfTheirEvents_AreLeftToTheOtherCallAsync() {
    _ = await _declareAsync();
    for (var i = 0; i < 5; i++) {
      _ = await _storeAsync(COMPLETED, INITIATED);
    }
    var run = await _storeAsync(INITIATED, COMPLETED);
    var before = await _everyLedgerRowAsync();

    var found = await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle)], _pastIdle, _grace, 3);

    await Assert.That(found.Select(r => r.Stream.StreamId)).IsEquivalentTo([run]);
    await Assert.That(await _everyLedgerRowAsync()).IsEquivalentTo(before);
  }

  /// <summary>
  /// The function checks what it picked as every path that ends a stream does, so it can write: a stream recorded as the
  /// policy's type that is another type's run is corrected and held, and not returned. Nothing else in the ledger changes.
  /// </summary>
  [Test]
  public async Task OneCall_ChangesNoLedgerRow_ButThatOfARunRecordedAsAnotherTypeAsync() {
    const string OTHER = "Probe.Runs.Ledger";
    var run = await _runAsync(INITIATED, COMPLETED);
    var ordinary = await _everyLedgerRowAsync();
    _ = await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle)], _pastIdle, _grace, 10);
    var afterAnOrdinaryCall = await _everyLedgerRowAsync();
    var misfiled = await _runAsync(OTHER + ", Probe.Runs", INITIATED, COMPLETED);
    var before = await _everyLedgerRowAsync();

    var found = await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle), _policy(idle: _idle) with {
      StreamType = OTHER, RunEndings = [new RunEndingEvent(OTHER, COMPLETED)],
    }], _pastIdle, _grace, 10);
    var after = await _everyLedgerRowAsync();

    await Assert.That(afterAnOrdinaryCall).IsEquivalentTo(ordinary);
    await Assert.That(found.Select(r => r.Stream.StreamId)).IsEquivalentTo([run]);
    await Assert.That(after.Except(before)).IsEquivalentTo([$"{misfiled}|{RUN_TYPE}|Active|{_pastIdle.AddDays(1).UtcDateTime:yyyy-MM-dd HH:mm}"]);
    await Assert.That(await _countAsync("SELECT count(*) FROM pg_proc WHERE proname = 'wh_unclosed_run_candidates' AND provolatile = 'v'")).IsEqualTo(1L)
      .Because("a function that may write says so");
  }

  // What one call of the function read, as the database counted it in the call's own transaction.
  private async Task<CallReads> _readsOfOneCallAsync(int limit) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    // Tables this small would be read whole whatever is asked of them; by index, what is read is what is asked.
    const string READS = """
      SELECT (SELECT COALESCE(seq_tup_read, 0) + COALESCE(idx_tup_fetch, 0) + COALESCE(idx_scan, 0) FROM pg_stat_xact_user_tables WHERE relid = 'wh_event_store'::regclass),
             (SELECT COALESCE(seq_tup_read, 0) + COALESCE(idx_scan, 0) FROM pg_stat_xact_user_tables WHERE relid = 'wh_event_archive'::regclass),
             (SELECT COALESCE(seq_scan, 0) + COALESCE(idx_scan, 0) FROM pg_stat_xact_user_tables WHERE relid = 'wh_unique_emission_claims'::regclass);
      """;
    // The counters of a pooled session may still hold its earlier work, so the call is what they grew by.
    await using var cmd = new NpgsqlCommand($"""
      BEGIN;
      SET LOCAL enable_seqscan = off;
      {READS}
      SELECT count(*), 0::bigint, 0::bigint FROM wh_unclosed_run_candidates('{_pastIdle:O}', {limit}, '7 days', ARRAY['{RUN_TYPE}'], ARRAY[1]::bigint[],
        ARRAY[NULL]::bigint[], ARRAY[NULL]::bigint[], ARRAY['{RUN_TYPE}'], ARRAY['{CLOSED_PREFIX}'],
        ARRAY['{RUN_TYPE}'], ARRAY['{COMPLETED}'], ARRAY[false]);
      {READS}
      ROLLBACK;
      """, conn);
    var rows = new List<(long First, long Second, long Third)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    do {
      while (await reader.ReadAsync()) {
        rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
      }
    } while (await reader.NextResultAsync());
    var (before, call, after) = (rows[0], rows[1], rows[2]);
    return new(call.First, after.First - before.First, after.Second - before.Second, after.Third - before.Third);
  }

  // Every ledger row as stream|type|state|due.
  private async Task<List<string>> _everyLedgerRowAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT stream_id || '|' || stream_type || '|' || state || '|' || COALESCE(to_char(disposition_due_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI'), '') FROM wh_stream_lifecycle", conn);
    var rows = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetString(0));
    }
    return rows;
  }

  private async Task<string> _rowAsync(Guid stream) => (await _everyLedgerRowAsync()).Single(r => r.StartsWith(stream.ToString(), StringComparison.Ordinal))
    .Split('|') is [_, var type, var state, ..] ? $"{type}|{state}" : "";

  // =================================================================================================

  private async Task<Dictionary<Guid, UnclosedRunState>> _statesAsync() =>
    (await _ledger().GetUnclosedRunsAsync([_policy(idle: _idle)], _pastIdle, _grace, 10)).ToDictionary(r => r.Stream.StreamId, r => r.State);

  // As a host gets them: the run and its endings from the registrations a saga makes, the policy from configuration. A host
  // that only receives the runs has the policy alone.
  private async Task _stepAsync(FakeTimeProvider clock, bool runsTheSaga = true) {
    if (!runsTheSaga) {
      var received = new StreamLifecycleOptions { Enabled = true };
      received.Types[RUN_TYPE] = new StreamTypeLifecycleOptions { IdleTtl = _idle };
      await _stepAsync(clock, received);
      return;
    }
    RunStreamDeclarations.Register(new RunStreamDeclaration(RUN_TYPE, CLOSED_PREFIX));
    foreach (var ending in _endings()) {
      RunStreamDeclarations.RegisterEnding(ending);
    }
    RunStreamDeclarations.RegisterEvents(new RunStreamEvent(RUN_TYPE, COMPLETED.Split(',')[0]), new RunStreamEvent(RUN_TYPE, RESET.Split(',')[0]));
    var host = new ServiceCollection();
    host.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamLifecycle:Enabled"] = "true",
      [$"Whizbang:StreamLifecycle:Types:{RUN_TYPE}:IdleTtl"] = "90.00:00:00",
      [$"Whizbang:StreamLifecycle:Types:{ITEM_TYPE}:IdleTtl"] = "30.00:00:00",
      [$"Whizbang:StreamLifecycle:Types:{ITEM_TYPE}:Action"] = "Purge",
    }).Build());
    host.AddSingleton<IArchiveStore>(new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync));
    host.AddWhizbangWorkers();
    await using var configured = host.BuildServiceProvider();
    await _stepAsync(clock, configured.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value);
  }

  private async Task _stepAsync(FakeTimeProvider clock, StreamLifecycleOptions lifecycle) {
    await using var services = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(_ledger())
      .AddSingleton<IArchiveStore>(new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync))
      .AddSingleton<IStreamPurger>(new PostgresStreamPurger(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync))
      .AddSingleton(Options.Create(lifecycle))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions()))
      .BuildServiceProvider();
    await new StreamDispositionStep(clock, NullLogger<StreamDispositionStep>.Instance).RunAsync(services, CancellationToken.None);
  }

  // A run's stream: one event per type through the emit chain, its ledger row last appended to at _t0, no message waiting.
  private async Task<Guid> _runAsync(params string[] types) {
    _ = await _declareAsync();
    return await _storeAsync(types);
  }

  private async Task<Guid> _storeAsync(params string[] types) {
    var stream = (Guid)TrackedGuid.New();
    foreach (var type in types) {
      var id = (Guid)TrackedGuid.New();
      await _executeAsync("SELECT commit_handler_result(@req::jsonb)", ("req", $$"""
        {
          "instance_id": "{{Guid.NewGuid()}}", "service_name": "test", "host_name": "h", "process_id": 1,
          "new_outbox_messages": [{
            "MessageId": "{{id}}", "Destination": "out", "MessageType": "{{type}}", "EnvelopeType": null,
            "Envelope": {"Payload": {"N": 1}, "MessageId": "{{id}}", "Hops": []},
            "Metadata": null, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
          }]
        }
        """));
    }
    await _executeAsync("DELETE FROM wh_outbox WHERE stream_id = @s", ("s", stream));
    await _executeAsync("UPDATE wh_stream_lifecycle SET first_appended_at = @t, last_appended_bucket = @t, approx_bytes = 100 WHERE stream_id = @s",
      ("t", _t0), ("s", stream));
    return stream;
  }

  private async Task<Guid> _waitingAsync(Guid stream, bool outbox) {
    var id = (Guid)TrackedGuid.New();
    await _executeAsync(outbox
      ? """
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, partition_number, stream_id, is_event, flags, created_at)
        VALUES (@m, 'out', 'Probe.Runs.Late, Probe.Runs', '{}'::jsonb, '{}'::jsonb, 1, 0, 0, @s, true, 0, now())
        """
      : """
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event)
        VALUES (@m, 'h', 'Probe.Runs.Late, Probe.Runs', '{}'::jsonb, '{}'::jsonb, now(), @s, true)
        """, ("m", id), ("s", stream));
    if (!outbox) {
      await _executeAsync("INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number) VALUES (@m, @s, now(), 150, true, 0, 0, 0)", ("m", id), ("s", stream));
    }
    return id;
  }

  private async Task<string> _stateAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT state FROM wh_stream_lifecycle WHERE stream_id = @s", conn);
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task<long> _countAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
