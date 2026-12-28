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
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A run that finished before the framework took closed claims (#3355, migration 1750), against a database the EF Core driver
/// migrated: its stream shows it ended, so its end-of-life policy ends it once past its trigger. A run nothing ended stays,
/// however old, as does one opened again since; one with a message still waiting is not ended early; and no claim is written.
/// </summary>
/// <docs>fundamentals/events/archive-store#a-run-that-ended-before-closed-claims</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1750_ARunThatEndedBeforeClosedClaimsIsFound.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class EndedRunWithoutClaimSqlTests : EFCoreTestBase {
  private const string RUN_TYPE = "Probe.Runs.RunSaga+InitiatedEvent";
  private const string INITIATED = RUN_TYPE + ", Probe.Runs";
  private const string ITEM = "Probe.Runs.RunSaga+ItemCompletedEvent, Probe.Runs";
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
    await _executeAsync("UPDATE wh_stream_lifecycle SET last_appended_bucket = @b WHERE stream_id = @s", ("b", _pastIdle.AddDays(-6)), ("s", recent));
    var oldest = await _runAsync(INITIATED, COMPLETED);
    await _executeAsync("UPDATE wh_stream_lifecycle SET last_appended_bucket = @b WHERE stream_id = @s", ("b", _t0.AddDays(-1)), ("s", oldest));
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
    var host = new ServiceCollection();
    host.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamLifecycle:Enabled"] = "true",
      [$"Whizbang:StreamLifecycle:Types:{RUN_TYPE}:IdleTtl"] = "90.00:00:00",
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

  private async Task<long> _countAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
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
