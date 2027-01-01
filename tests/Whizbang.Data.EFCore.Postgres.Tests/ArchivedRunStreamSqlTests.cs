// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
/// Run streams on Postgres (#2765, migration 895), against a database the EF Core driver migrated. An open run (no
/// retained closed claim) is never picked by a trigger that ends the whole stream, and is once its claim exists. A
/// background write an archived stream refused under Refuse, held for review, is moved onto the restore path once the
/// stream's type restores (a saga run stream after the upgrade): bounded per call, idempotent, and leaving an operator's
/// hold, a sealed stream and a type that still refuses alone; the restore step then restores the stream and the recovery
/// service redrives the write into it.
/// </summary>
/// <docs>fundamentals/events/archive-store#run-streams</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/895_AnOpenRunIsNotEndedAndItsRefusedWritesRestore.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ArchiveRestoreRequestStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ArchivedRunStreamSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Probe.Runs.RunSaga+InitiatedEvent, Probe.Runs";
  private const string RUN_TYPE = "Probe.Runs.RunSaga+InitiatedEvent";
  private const string PLAIN_TYPE = "Probe.Runs.Ledger";
  private const string CLOSED_PREFIX = "saga-closed:Run:";
  private const string OTHER_CLOSED_PREFIX = "saga-closed:OtherRun:";
  private const int STREAM_ARCHIVED = 26;
  private const int AWAITING_RESTORE = 27;

  private static readonly DateTimeOffset _t0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

  // ===== An open run is not ended =====

  [Test]
  [Arguments(StreamEndOfLifeTrigger.IdleTtl)]
  [Arguments(StreamEndOfLifeTrigger.MaxAge)]
  [Arguments(StreamEndOfLifeTrigger.TenantByteCap)]
  public async Task AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync(StreamEndOfLifeTrigger trigger) {
    await using var conn = await _openAsync();
    var run = await _ledgerStreamAsync(conn, RUN_TYPE);
    var plain = await _ledgerStreamAsync(conn, PLAIN_TYPE);
    var policies = new[] { _policy(RUN_TYPE, trigger) with { ClosedClaimKeyPrefixes = [CLOSED_PREFIX] }, _policy(PLAIN_TYPE, trigger) };

    var whileOpen = await _ledger().GetPolicyCandidatesAsync(policies, _t0.AddDays(400), 10);
    await _claimAsync(conn, CLOSED_PREFIX + run);
    var onceClosed = await _ledger().GetPolicyCandidatesAsync(policies, _t0.AddDays(400), 10);

    await Assert.That(whileOpen.Select(c => c.StreamId)).IsEquivalentTo([plain])
      .Because("a quiet or old open run is a stall its watchdog and deadline resolve; the control stream of another type is picked");
    await Assert.That(onceClosed.Where(c => c.StreamId == run).Select(c => c.Trigger)).IsEquivalentTo([trigger])
      .Because("a closed run's stream is the policy's to end like any other");
  }

  [Test]
  [Arguments(StreamEndOfLifeTrigger.IdleTtl)]
  [Arguments(StreamEndOfLifeTrigger.MaxAge)]
  [Arguments(StreamEndOfLifeTrigger.TenantByteCap)]
  public async Task ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync(StreamEndOfLifeTrigger trigger) {
    await using var conn = await _openAsync();
    var first = await _ledgerStreamAsync(conn, RUN_TYPE);
    var second = await _ledgerStreamAsync(conn, RUN_TYPE);
    var policies = new[] { _policy(RUN_TYPE, trigger) with { ClosedClaimKeyPrefixes = [CLOSED_PREFIX, OTHER_CLOSED_PREFIX] } };

    var whileOpen = await _ledger().GetPolicyCandidatesAsync(policies, _t0.AddDays(400), 10);
    await _claimAsync(conn, OTHER_CLOSED_PREFIX + second);
    var secondClosed = await _ledger().GetPolicyCandidatesAsync(policies, _t0.AddDays(400), 10);
    await _claimAsync(conn, CLOSED_PREFIX + first);
    var bothClosed = await _ledger().GetPolicyCandidatesAsync(policies, _t0.AddDays(400), 10);

    await Assert.That(whileOpen).IsEmpty().Because("neither run has closed, whichever saga it belongs to");
    await Assert.That(secondClosed.Select(c => c.StreamId)).IsEquivalentTo([second])
      .Because("a run of the second saga sharing the initiated event is closed by that saga's own claim (#2772)");
    await Assert.That(bothClosed.Select(c => c.StreamId)).IsEquivalentTo([first, second]);
  }

  [Test]
  public async Task AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync() {
    await using var conn = await _openAsync();
    var open = await _ledgerStreamAsync(conn, RUN_TYPE);
    var closed = await _ledgerStreamAsync(conn, RUN_TYPE);
    var plain = await _ledgerStreamAsync(conn, PLAIN_TYPE);
    await _claimAsync(conn, CLOSED_PREFIX + closed);

    var picked = await _guidsAsync(conn,
      "SELECT candidate_stream_id FROM wh_stream_policy_candidates(@now, 100, ARRAY[@run, @plain]::text[], ARRAY[1, 1]::bigint[], " +
      "ARRAY[NULL, NULL]::bigint[], ARRAY[NULL, NULL]::bigint[], ARRAY[NULL, NULL]::bigint[], ARRAY[@prefix, NULL]::text[])",
      ("now", _t0.AddDays(400)), ("run", RUN_TYPE), ("plain", PLAIN_TYPE), ("prefix", CLOSED_PREFIX));

    await Assert.That(picked).IsEquivalentTo([closed, plain])
      .Because("an instance of 895 passes one prefix per policy, parallel to the stream types, and must keep its open runs");
    await Assert.That(picked).DoesNotContain(open);
  }

  [Test]
  public async Task TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync() {
    await using var conn = await _openAsync();
    var run = await _ledgerStreamAsync(conn, RUN_TYPE, events: 5);
    var policy = new StreamEndOfLifePolicy(RUN_TYPE, null, null, 2, null, StreamLifecycleAction.Archive) { ClosedClaimKeyPrefixes = [CLOSED_PREFIX] };

    var candidates = await _ledger().GetPolicyCandidatesAsync([policy], _t0, 10);

    await Assert.That(candidates).IsEquivalentTo([new StreamPolicyCandidate(run, RUN_TYPE, StreamEndOfLifeTrigger.VersionCap, 5, 3)])
      .Because("a prefix cut keeps the stream active, so the run's own events still land");
  }

  [Test]
  public async Task WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync() {
    await using var conn = await _openAsync();
    for (var i = 0; i < 3; i++) {
      _ = await _ledgerStreamAsync(conn, RUN_TYPE);
    }

    var plain = await _readsOfAsync(conn, null);
    var runs = await _readsOfAsync(conn, CLOSED_PREFIX);

    await Assert.That(plain).IsEquivalentTo(["wh_stream_lifecycle", "wh_run_stream_declarations"])
      .Because("a service with no run stream type pays one read of a table of one row for the run check (#3359)");
    await Assert.That(runs).IsEquivalentTo(["wh_stream_lifecycle", "wh_run_stream_declarations", "wh_unique_emission_claims"])
      .Because("the run check is a primary key probe of the claims, never a read of the event store");
  }

  [Test]
  public async Task TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync() {
    await using var conn = await _openAsync();
    var stream = await _ledgerStreamAsync(conn, RUN_TYPE);

    var overloads = await _scalarAsync(conn,
      "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace " +
      "WHERE p.proname = 'wh_stream_policy_candidates' AND n.nspname = current_schema()");
    var picked = await _scalarAsync(conn,
      "SELECT count(*) FROM wh_stream_policy_candidates(@now, 100, ARRAY[@t]::text[], ARRAY[1]::bigint[], " +
      "ARRAY[NULL]::bigint[], ARRAY[NULL]::bigint[], ARRAY[NULL]::bigint[]) WHERE candidate_stream_id = @s",
      ("now", _t0.AddDays(400)), ("t", RUN_TYPE), ("s", stream));

    await Assert.That(overloads).IsEqualTo(1)
      .Because("a second overload makes every startup run the duplicate-overload sweep, so no restart takes the fast path");
    await Assert.That(picked).IsEqualTo(1)
      .Because("an instance that has not upgraded calls with seven arguments and gets the candidates it always got");
  }

  // ===== Refused writes of a type that now restores =====

  [Test]
  public async Task Requeue_AHeldStreamArchivedDeadLetter_WhoseTypeNowRestores_AwaitsItsQueuedRestoreAsync() {
    await using var conn = await _openAsync();
    var stream = await _heldStreamArchivedDeadLetterAsync(conn);
    await _syncAsync(conn, RUN_TYPE, "AutoRestore");

    var moved = await _requeueAsync(conn, 100);

    await Assert.That(moved).IsEqualTo(1);
    await Assert.That(await _deadLetterAsync(conn, stream)).IsEqualTo($"{AWAITING_RESTORE}|2|2")
      .Because("it waits for its stream's restore exactly as a write refused under AutoRestore does: held by the request");
    await Assert.That(await _requestAsync(conn, stream)).IsEqualTo("Pending");
  }

  [Test]
  public async Task Requeue_LeavesATypeThatStillRefuses_AnOperatorsHold_AndASealedStreamAloneAsync() {
    await using var conn = await _openAsync();
    var refusing = await _heldStreamArchivedDeadLetterAsync(conn, "Probe.Runs.Refusing, Probe.Runs");
    var operatorHeld = await _heldStreamArchivedDeadLetterAsync(conn);
    await _executeAsync(conn, "UPDATE wh_dead_letters SET operator_disposition = 2 WHERE stream_id = @s", ("s", operatorHeld));
    var sealedStream = await _heldStreamArchivedDeadLetterAsync(conn);
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET sealed_at = @at, sealed_reason = 'ended' WHERE stream_id = @s",
      ("at", _t0), ("s", sealedStream));
    await _syncAsync(conn, RUN_TYPE, "AutoRestore");

    var moved = await _requeueAsync(conn, 100);

    await Assert.That(moved).IsEqualTo(0);
    await Assert.That(await _deadLetterAsync(conn, refusing)).IsEqualTo($"{STREAM_ARCHIVED}|2|0");
    await Assert.That(await _deadLetterAsync(conn, operatorHeld)).IsEqualTo($"{STREAM_ARCHIVED}|2|2")
      .Because("an operator who chose to hold a dead letter decides when it moves");
    await Assert.That(await _deadLetterAsync(conn, sealedStream)).IsEqualTo($"{STREAM_ARCHIVED}|2|0")
      .Because("a sealed stream refuses whatever its type's policy, so a restore would not let the write land");
  }

  [Test]
  public async Task Requeue_IsBoundedPerCall_AndIdempotentAsync() {
    await using var conn = await _openAsync();
    _ = await _heldStreamArchivedDeadLetterAsync(conn);
    _ = await _heldStreamArchivedDeadLetterAsync(conn);
    await _syncAsync(conn, RUN_TYPE, "AutoRestore");

    var first = await _requeueAsync(conn, 1);
    var second = await _requeueAsync(conn, 1);
    var third = await _requeueAsync(conn, 1);

    int[] moved = [first, second, third];
    await Assert.That(moved).IsEquivalentTo([1, 1, 0],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each call moves at most its limit, and a dead letter already moved is not moved again");
  }

  [Test]
  public async Task Requeue_AStreamAlreadyBack_MakesTheDeadLetterDueAtOnceAsync() {
    await using var conn = await _openAsync();
    var stream = await _heldStreamArchivedDeadLetterAsync(conn);
    _ = await _store().RestoreAsync(stream);
    await _syncAsync(conn, RUN_TYPE, "AutoRestore");

    var moved = await _requeueAsync(conn, 100);

    await Assert.That(moved).IsEqualTo(1);
    await Assert.That(await _deadLetterAsync(conn, stream)).IsEqualTo($"{AWAITING_RESTORE}|0|0")
      .Because("there is nothing to restore, so the write is due for the recovery worker now");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_archive_restore_requests WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L);
  }

  [Test]
  public async Task Step_MovesTheHeldWrite_RestoresItsStream_AndTheRecoveryServiceRedrivesItIntoTheStreamAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _heldStreamArchivedDeadLetterAsync(conn);
    await _syncAsync(conn, RUN_TYPE, "AutoRestore");

    await _runStepAsync();
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var due = (await recovery.FetchDueAsync(100)).Single(e => e.StreamId == stream);
    var recovered = await recovery.RecoverAsync(due.DeadLetterId);

    await Assert.That(due.FailureReason).IsEqualTo(MessageFailureReason.AwaitingRestore);
    await Assert.That(recovered).IsTrue();
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L])
      .Because("the step restored the stream, and the write it once refused takes the next version");
  }

  // ===== Helpers =====

  // An instance declares its runs before anything is offered to a policy (#3359); this one has none.
  [Before(Test)]
  public async Task DeclareNoRunsAsync() {
    _ = await _ledger().DeclareRunStreamsAsync([], [], 500, _t0);
    await OpenStreamIndex.BuildAsync(ConnectionString);
  }

  private PostgresStreamDispositionLedger _ledger() =>
    new(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));

  private PostgresTableArchiveStore _store() => new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);

  private static StreamEndOfLifePolicy _policy(string type, StreamEndOfLifeTrigger trigger) => trigger switch {
    StreamEndOfLifeTrigger.IdleTtl => new(type, TimeSpan.FromDays(30), null, null, null, StreamLifecycleAction.Archive),
    StreamEndOfLifeTrigger.MaxAge => new(type, null, TimeSpan.FromDays(30), null, null, StreamLifecycleAction.Archive),
    _ => new(type, null, null, null, 1, StreamLifecycleAction.Archive),
  };

  private async Task _runStepAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));
    services.AddSingleton<IArchiveStore>(_store());
    await using var provider = services.BuildServiceProvider();
    var step = new ArchiveRestoreRequestStep(new FakeTimeProvider(_t0.AddHours(2)), NullLogger<ArchiveRestoreRequestStep>.Instance);
    await step.RunAsync(provider, CancellationToken.None);
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  // A stream of `events` events of `type`, its ledger row made idle, old and over any byte cap as of _t0.
  private static async Task<Guid> _ledgerStreamAsync(NpgsqlConnection conn, string type, int events = 1) {
    var stream = (Guid)TrackedGuid.New();
    _ = await _emitOutboxAsync(conn, _t0, stream, [.. Enumerable.Range(0, events).Select(_ => (Guid)TrackedGuid.New())], type + ", Probe.Runs");
    await _executeAsync(conn,
      "UPDATE wh_stream_lifecycle SET first_appended_at = @t, last_appended_bucket = @t, approx_bytes = 100 WHERE stream_id = @s",
      ("t", _t0), ("s", stream));
    return stream;
  }

  // The tables one call of the candidate function reads, inside a transaction of its own; with a run prefix or without.
  private static async Task<List<string>> _readsOfAsync(NpgsqlConnection conn, string? prefix) {
    await using var tx = await conn.BeginTransactionAsync();
    var before = await _tableReadsAsync(conn);
    await using (var c = conn.CreateCommand()) {
      c.CommandText = "SELECT count(*) FROM wh_stream_policy_candidates(@now, 100, ARRAY[@t]::text[], ARRAY[1]::bigint[], " +
        "ARRAY[NULL]::bigint[], ARRAY[NULL]::bigint[], ARRAY[NULL]::bigint[], ARRAY[@p]::text[])";
      c.Parameters.AddWithValue("now", _t0.AddDays(400));
      c.Parameters.AddWithValue("t", RUN_TYPE);
      c.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Text) { Value = (object?)prefix ?? DBNull.Value });
      _ = await c.ExecuteScalarAsync();
    }
    var after = await _tableReadsAsync(conn);
    await tx.RollbackAsync();
    return [.. after.Where(a => !before.TryGetValue(a.Key, out var was) || was != a.Value).Select(a => a.Key).Order(StringComparer.Ordinal)];
  }

  private static async Task<Dictionary<string, long>> _tableReadsAsync(NpgsqlConnection connection) {
    await using var c = connection.CreateCommand();
    c.CommandText = "SELECT relname, COALESCE(seq_scan, 0) + COALESCE(idx_scan, 0) FROM pg_stat_xact_user_tables WHERE schemaname = current_schema()";
    var reads = new Dictionary<string, long>(StringComparer.Ordinal);
    await using var reader = await c.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      reads[reader.GetString(0)] = reader.GetInt64(1);
    }
    return reads;
  }

  private static Task _claimAsync(NpgsqlConnection conn, string key) =>
    _executeAsync(conn, "INSERT INTO wh_unique_emission_claims (claim_key, claimed_by_event_id) VALUES (@k, @e)",
      ("k", key), ("e", (Guid)TrackedGuid.New()));

  // A stream of `eventType` archived whole while its type refused, with one background write refused, dead-lettered with
  // StreamArchived and held for review, as the recovery worker leaves it.
  private async Task<Guid> _heldStreamArchivedDeadLetterAsync(NpgsqlConnection conn, string eventType = EVENT_TYPE) {
    await _syncAsync(conn, null, null);
    var stream = (Guid)TrackedGuid.New();
    _ = await _emitOutboxAsync(conn, _t0, stream, [(Guid)TrackedGuid.New()], eventType);
    await Assert.That((await _store().WriteAsync(ArchiveBatch.WholeStream(stream))).Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    _ = await _emitOutboxAsync(conn, _t0.AddMinutes(1), stream, [(Guid)TrackedGuid.New()], eventType);
    await _executeAsync(conn, $"UPDATE wh_dead_letters SET recovery_status = 2 WHERE stream_id = @s AND failure_reason = {STREAM_ARCHIVED}",
      ("s", stream));
    await Assert.That(await _deadLetterAsync(conn, stream)).IsEqualTo($"{STREAM_ARCHIVED}|2|0")
      .Because("the control: the write was refused under Refuse and is held for review");
    return stream;
  }

  private static async Task _syncAsync(NpgsqlConnection conn, string? type, string? policy) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_sync_stream_type_policies(@t, @p)";
    string[] types = type is null ? [] : [type];
    string[] policies = policy is null ? [] : [policy];
    cmd.Parameters.AddWithValue("t", NpgsqlDbType.Array | NpgsqlDbType.Text, types);
    cmd.Parameters.AddWithValue("p", NpgsqlDbType.Array | NpgsqlDbType.Text, policies);
    _ = await cmd.ExecuteScalarAsync();
  }

  private static async Task<int> _requeueAsync(NpgsqlConnection conn, int limit) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_requeue_archived_dead_letters(@limit, @now)";
    cmd.Parameters.AddWithValue(nameof(limit), limit);
    cmd.Parameters.AddWithValue("now", _t0.AddHours(1));
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  // The stream's one dead letter as failure_reason|recovery_status|operator_disposition.
  private static async Task<string> _deadLetterAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT failure_reason || '|' || recovery_status || '|' || operator_disposition FROM wh_dead_letters WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _requestAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT state FROM wh_archive_restore_requests WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  // Queues one event per id on the stream, then runs the outbox emit chain over them, as store_outbox_messages does.
  private static async Task<Guid[]> _emitOutboxAsync(NpgsqlConnection conn, DateTimeOffset now, Guid stream, Guid[] ids, string eventType) {
    var instanceId = (Guid)TrackedGuid.New();
    foreach (var id in ids) {
      await _executeAsync(conn, """
        INSERT INTO wh_outbox
          (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
           status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
        VALUES
          (@id, 'run-topic', @type, 'env', jsonb_build_object('p', jsonb_build_object('n', 1)),
           '{}'::jsonb, NULL, 1, 0, @inst, @lease, 0, @sid, true, 0, @now)
        """,
        ("id", id), ("type", eventType), ("inst", instanceId), ("lease", now.AddMinutes(5)), ("sid", stream), ("now", now));
    }
    await using var emit = conn.CreateCommand();
    emit.CommandText = "SELECT _emit_event_store_chain(@ids, @inst, @lease, @now, 10000)";
    emit.Parameters.AddWithValue(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
    emit.Parameters.AddWithValue("inst", instanceId);
    emit.Parameters.AddWithValue("lease", now.AddMinutes(5));
    emit.Parameters.AddWithValue(nameof(now), now);
    _ = await emit.ExecuteScalarAsync();
    return ids;
  }

  private static async Task<List<long>> _hotVersionsAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT version FROM wh_event_store WHERE stream_id = @s ORDER BY version";
    cmd.Parameters.AddWithValue("s", stream);
    var rows = new List<long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetInt64(0));
    }
    return rows;
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task<List<Guid>> _guidsAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    var rows = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetGuid(0));
    }
    return rows;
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
