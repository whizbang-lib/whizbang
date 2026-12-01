// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.EFCore.Postgres.Tests.Operations;

/// <summary>
/// Migration 870 (#2724): each service's durable ledger of the long-running operations it was asked to run. A queued
/// operation is claimed by lease, one instance at a time; a lease holds while its instance is live, so an operation whose
/// instance stopped is claimed again by another, and one that lost its holder on its last attempt is abandoned. A
/// graceful stop hands an operation back without counting the attempt. A routed operation is settled from its
/// multi-stream run. Finished operations are reaped after the retention, and unfinished ones never are. Liveness and
/// ages are seeded on the database's own clock.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/870_EachServiceKeepsALedgerOfItsOperations.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Operations/PgOperationLedger.cs</code-under-test>
[Category("Shard3")]
public class OperationLedgerSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = "Test.Balance";
  private const int MAX_ATTEMPTS = 3;
  private static readonly Guid _a = Guid.Parse("019a2724-0000-7000-8000-0000000000a1");
  private static readonly Guid _b = Guid.Parse("019a2724-0000-7000-8000-0000000000b2");

  // --- recording --------------------------------------------------------------------------------

  [Test]
  public async Task RequestAsync_Queued_IsRecordedRequested_AndOnceAsync() {
    var ledger = _ledger(_a);
    var request = _request(streams: [Guid.CreateVersion7()]);

    await Assert.That(await ledger.RequestAsync(request, OperationStart.Queued, CancellationToken.None)).IsTrue();
    await Assert.That(await ledger.RequestAsync(request with { PerspectiveName = "Other" }, OperationStart.Queued, CancellationToken.None))
      .IsFalse().Because("a redelivered request is one operation; the first recording stands");

    var record = (await ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Requested);
    await Assert.That(record.PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(record.Kind).IsEqualTo(OperationKinds.PERSPECTIVE_REBUILD);
    await Assert.That(record.StreamIds).IsEquivalentTo(request.StreamIds!);
    await Assert.That(record.Mode).IsEqualTo(RebuildMode.InPlace);
    await Assert.That(record.RequestedBy).IsEqualTo(OperationRequesters.OPERATOR)
      .Because("a request that names no requester is an operator's");
    await Assert.That(record.Attempts).IsEqualTo(0);
    await Assert.That(record.StartedAt).IsNull();
    await Assert.That(record.LastOutcome).IsNull();
  }

  [Test]
  public async Task RequestAsync_RunHere_IsRecordedRunningAndLeasedToThisInstanceAsync() {
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _a);
    var request = _request(requestedBy: OperationRequesters.INTEGRITY_AUDIT);

    _ = await _ledger(_a).RequestAsync(request, OperationStart.RunHere, CancellationToken.None);

    var record = (await _ledger(_a).ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Running);
    await Assert.That(record.Attempts).IsEqualTo(1);
    await Assert.That(record.StartedAt.HasValue).IsTrue();
    await Assert.That(record.RequestedBy).IsEqualTo(OperationRequesters.INTEGRITY_AUDIT);
    await Assert.That(await _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None)).IsNull()
      .Because("this instance is live and holds it");
    await Assert.That(await _ledger(_b).FinishAsync(request.OperationId, OperationState.Succeeded, null, null, null, CancellationToken.None))
      .IsFalse();
    await Assert.That(await _ledger(_a).FinishAsync(request.OperationId, OperationState.Succeeded, null, null, null, CancellationToken.None))
      .IsTrue();
  }

  [Test]
  public async Task RequestAsync_Routed_IsRecordedRunning_AndNeverClaimedAsync() {
    var request = _request();

    _ = await _ledger(_a).RequestAsync(request, OperationStart.Routed, CancellationToken.None);

    await Assert.That((await _ledger(_a).ReadOperationAsync(request.OperationId, CancellationToken.None))!.State)
      .IsEqualTo(OperationState.Running);
    await Assert.That(await _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None)).IsNull()
      .Because("a routed operation is worked by its run's stream owners and settled from the run");
  }

  // --- claiming ---------------------------------------------------------------------------------

  [Test]
  public async Task ClaimAsync_TakesTheOldestQueuedOperation_AndLeasesItAsync() {
    var ledger = _ledger(_a);
    var first = _request(origin: new RebuildOrigin(Guid.CreateVersion7(), RebuildTrigger.Requested, "ops-team") {
      ArchivedData = RebuildArchivedData.IncludeWhileLive,
    });
    var second = _request();
    _ = await ledger.RequestAsync(first, OperationStart.Queued, CancellationToken.None);
    _ = await ledger.RequestAsync(second, OperationStart.Queued, CancellationToken.None);

    var claimed = (await ledger.ClaimAsync(MAX_ATTEMPTS, CancellationToken.None))!;

    await Assert.That(claimed.Request).IsEqualTo(first with { StreamIds = claimed.Request.StreamIds });
    await Assert.That(claimed.Request.StreamIds).IsNull();
    await Assert.That(claimed.Request.Origin.RequestId).IsEqualTo(first.Origin.RequestId);
    await Assert.That(claimed.Request.Origin.ArchivedData).IsEqualTo(RebuildArchivedData.IncludeWhileLive);
    await Assert.That(claimed.Request.Origin.RequestedBy).IsEqualTo("ops-team");
    await Assert.That(claimed.Attempts).IsEqualTo(1);
    var record = (await ledger.ReadOperationAsync(first.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Running);
    await Assert.That(record.StartedAt.HasValue).IsTrue();
  }

  [Test]
  public async Task ClaimAsync_TwoInstances_NeverClaimTheSameOperationAsync() {
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _b);
    var only = _request();
    _ = await _ledger(_a).RequestAsync(only, OperationStart.Queued, CancellationToken.None);

    var claims = await Task.WhenAll(
      _ledger(_a).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None),
      _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None));

    await Assert.That(claims.Count(c => c is not null)).IsEqualTo(1)
      .Because("one row is claimed by one instance; the other skips it, and finds it held by a live instance after");
    await Assert.That(await _ledger(_a).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None)).IsNull();
    await Assert.That(await _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task ClaimAsync_ARunningOperationWhoseHolderIsNoLongerLive_IsClaimedByAnotherAsync() {
    await using var conn = await _openAsync();
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _b);
    var request = _request();
    _ = await _ledger(_a).RequestAsync(request, OperationStart.Queued, CancellationToken.None);
    _ = await _ledger(_a).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None);
    await Assert.That(await _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None)).IsNull();

    // _a stops without finishing: its heartbeat ages past every liveness window
    await _execAsync(conn, $"UPDATE wh_service_instances SET last_heartbeat_at = clock_timestamp() - INTERVAL '1 hour' WHERE instance_id = '{_a}'");

    var reclaimed = (await _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None))!;
    await Assert.That(reclaimed.Request.OperationId).IsEqualTo(request.OperationId);
    await Assert.That(reclaimed.Attempts).IsEqualTo(2);
    await Assert.That(await _ledger(_a).FinishAsync(request.OperationId, OperationState.Succeeded, null, null, null, CancellationToken.None))
      .IsFalse().Because("the instance that lost the lease no longer holds it");
  }

  [Test]
  public async Task ClaimAsync_AnOperationThatLostItsHolderOnItsLastAttempt_IsAbandonedAsync() {
    await using var conn = await _openAsync();
    var request = _request();
    _ = await _ledger(_a).RequestAsync(request, OperationStart.Queued, CancellationToken.None);
    _ = await _ledger(_a).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None);
    await _execAsync(conn, $"UPDATE wh_operations SET attempts = {MAX_ATTEMPTS} WHERE operation_id = '{request.OperationId}'");

    // _a never heartbeated, so it is not live: the row lost its holder on its last attempt
    await Assert.That(await _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None)).IsNull();

    var record = (await _ledger(_b).ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Abandoned);
    await Assert.That(record.FinishedAt.HasValue).IsTrue();
    await Assert.That(record.LastReason!).Contains("stopped without finishing it");
  }

  [Test]
  public async Task ReleaseAsync_HandsTheOperationBack_WithoutCountingTheAttemptAsync() {
    var request = _request();
    _ = await _ledger(_a).RequestAsync(request, OperationStart.Queued, CancellationToken.None);
    _ = await _ledger(_a).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None);

    await Assert.That(await _ledger(_b).ReleaseAsync(request.OperationId, CancellationToken.None)).IsFalse();
    await Assert.That(await _ledger(_a).ReleaseAsync(request.OperationId, CancellationToken.None)).IsTrue();

    var record = (await _ledger(_a).ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Requested);
    await Assert.That(record.Attempts).IsEqualTo(0);
    await Assert.That((await _ledger(_b).ClaimAsync(MAX_ATTEMPTS, CancellationToken.None))!.Request.OperationId)
      .IsEqualTo(request.OperationId);
  }

  // --- finishing --------------------------------------------------------------------------------

  [Test]
  public async Task ReadOperationAsync_ReturnsTheRecordedOutcomeAsync() {
    var ledger = _ledger(_a);
    var request = _request(streams: [Guid.CreateVersion7(), Guid.CreateVersion7()]);
    _ = await ledger.RequestAsync(request, OperationStart.Queued, CancellationToken.None);
    _ = await ledger.ClaimAsync(MAX_ATTEMPTS, CancellationToken.None);
    var outcome = new OperationOutcome(Rebuilt: 1, AlreadyCorrect: 2, Refused: 3, Purged: 4, WriteRefused: 5, Skipped: 6, Failed: 0);

    await Assert.That(await ledger.FinishAsync(request.OperationId, OperationState.Refused, outcome, "3 streams refused", null, CancellationToken.None))
      .IsTrue();

    var record = (await ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Refused);
    await Assert.That(record.LastOutcome).IsEqualTo(outcome);
    await Assert.That(record.LastReason).IsEqualTo("3 streams refused");
    await Assert.That(record.FinishedAt.HasValue).IsTrue();
    await Assert.That(record.NextAttemptAt).IsNull();
    await Assert.That(record.Attempts).IsEqualTo(1);
  }

  [Test]
  public async Task ReadOperationAsync_AnUnknownId_IsNullAsync() {
    await Assert.That(await _ledger(_a).ReadOperationAsync(Guid.CreateVersion7(), CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task FinishAsync_ByAnInstanceThatDoesNotHoldIt_ChangesNothingAsync() {
    var request = _request();
    _ = await _ledger(_a).RequestAsync(request, OperationStart.Queued, CancellationToken.None);

    await Assert.That(await _ledger(_a).FinishAsync(request.OperationId, OperationState.Succeeded, null, null, null, CancellationToken.None))
      .IsFalse().Because("a queued operation is held by nobody until it is claimed");
    await Assert.That((await _ledger(_a).ReadOperationAsync(request.OperationId, CancellationToken.None))!.State)
      .IsEqualTo(OperationState.Requested);
  }

  [Test]
  public async Task FinishAsync_WithARetry_QueuesItAgain_AndItIsNotClaimedBeforeItIsDueAsync() {
    await using var conn = await _openAsync();
    var ledger = _ledger(_a);
    var request = _request();
    _ = await ledger.RequestAsync(request, OperationStart.Queued, CancellationToken.None);
    _ = await ledger.ClaimAsync(MAX_ATTEMPTS, CancellationToken.None);

    _ = await ledger.FinishAsync(request.OperationId, OperationState.Failed, null, "shadow table could not be built",
      TimeSpan.FromMinutes(1), CancellationToken.None);

    var record = (await ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Requested);
    await Assert.That(record.NextAttemptAt.HasValue).IsTrue();
    await Assert.That(record.FinishedAt).IsNull();
    await Assert.That(record.LastReason).IsEqualTo("shadow table could not be built");
    await Assert.That(await ledger.ClaimAsync(MAX_ATTEMPTS, CancellationToken.None)).IsNull()
      .Because("a retry waits until it is due");

    await _execAsync(conn, $"UPDATE wh_operations SET next_attempt_at = clock_timestamp() - INTERVAL '1 second' WHERE operation_id = '{request.OperationId}'");
    await Assert.That((await ledger.ClaimAsync(MAX_ATTEMPTS, CancellationToken.None))!.Attempts).IsEqualTo(2);
  }

  // --- routed operations ------------------------------------------------------------------------

  [Test]
  public async Task SettleRunsAsync_ACompletedRun_FinishesItsOperationFromTheStreamsOutcomesAsync() {
    await using var conn = await _openAsync();
    var request = _request();
    await _runAsync(conn, request.OperationId, completed: true, (Guid.CreateVersion7(), 1, null), (Guid.CreateVersion7(), 1, null));
    _ = await _ledger(_a).RequestAsync(request, OperationStart.Routed, CancellationToken.None);

    await Assert.That(await _ledger(_a).SettleRunsAsync(CancellationToken.None)).IsEqualTo(1);

    var record = (await _ledger(_a).ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Succeeded);
    await Assert.That(record.LastOutcome).IsEqualTo(new OperationOutcome(2, 0, 0, 0, 0, 0, 0));
    await Assert.That(record.FinishedAt.HasValue).IsTrue();
    await Assert.That(await _ledger(_a).SettleRunsAsync(CancellationToken.None)).IsEqualTo(0)
      .Because("a settled operation is settled once");
  }

  [Test]
  public async Task SettleRunsAsync_ARunWithAFailedStream_FinishesItFailedWithTheErrorAsync() {
    await using var conn = await _openAsync();
    var request = _request();
    await _runAsync(conn, request.OperationId, completed: true, (Guid.CreateVersion7(), 1, null),
      (Guid.CreateVersion7(), 2, "InvalidOperationException: Rebuilding stream failed: refused"));
    _ = await _ledger(_a).RequestAsync(request, OperationStart.Routed, CancellationToken.None);

    _ = await _ledger(_a).SettleRunsAsync(CancellationToken.None);

    var record = (await _ledger(_a).ReadOperationAsync(request.OperationId, CancellationToken.None))!;
    await Assert.That(record.State).IsEqualTo(OperationState.Failed);
    await Assert.That(record.LastOutcome).IsEqualTo(new OperationOutcome(1, 0, 0, 0, 0, 0, 1));
    await Assert.That(record.LastReason!).Contains("refused");
  }

  [Test]
  public async Task SettleRunsAsync_ARunNoLongerRecorded_AbandonsItsOperation_AndAnUnfinishedRunIsLeftAsync() {
    await using var conn = await _openAsync();
    var gone = _request();
    var pending = _request();
    await _runAsync(conn, pending.OperationId, completed: false, (Guid.CreateVersion7(), 0, null));
    _ = await _ledger(_a).RequestAsync(gone, OperationStart.Routed, CancellationToken.None);
    _ = await _ledger(_a).RequestAsync(pending, OperationStart.Routed, CancellationToken.None);

    await Assert.That(await _ledger(_a).SettleRunsAsync(CancellationToken.None)).IsEqualTo(1);

    var abandoned = (await _ledger(_a).ReadOperationAsync(gone.OperationId, CancellationToken.None))!;
    await Assert.That(abandoned.State).IsEqualTo(OperationState.Abandoned);
    await Assert.That(abandoned.LastOutcome).IsNull();
    await Assert.That(abandoned.LastReason!).Contains("no longer recorded");
    await Assert.That((await _ledger(_a).ReadOperationAsync(pending.OperationId, CancellationToken.None))!.State)
      .IsEqualTo(OperationState.Running);
  }

  // --- retention --------------------------------------------------------------------------------

  [Test]
  public async Task ReapAsync_DeletesOnlyFinishedOperationsPastTheRetention_UpToTheLimitAsync() {
    await using var conn = await _openAsync();
    var ledger = _ledger(_a);
    var oldFinished = await _finishedAsync(ledger);
    var olderFinished = await _finishedAsync(ledger);
    var recentFinished = await _finishedAsync(ledger);
    var oldQueued = _request();
    _ = await ledger.RequestAsync(oldQueued, OperationStart.Queued, CancellationToken.None);
    await _execAsync(conn, $"UPDATE wh_operations SET finished_at = clock_timestamp() - INTERVAL '8 days' WHERE operation_id = '{oldFinished}'");
    await _execAsync(conn, $"UPDATE wh_operations SET finished_at = clock_timestamp() - INTERVAL '9 days' WHERE operation_id = '{olderFinished}'");
    await _execAsync(conn, $"UPDATE wh_operations SET requested_at = clock_timestamp() - INTERVAL '30 days' WHERE operation_id = '{oldQueued.OperationId}'");

    await Assert.That(await ledger.ReapAsync(TimeSpan.FromDays(7), 1, CancellationToken.None)).IsEqualTo(1)
      .Because("the reap is bounded per call");
    await Assert.That(await ledger.ReadOperationAsync(olderFinished, CancellationToken.None)).IsNull()
      .Because("the oldest finished operation goes first");
    await Assert.That(await ledger.ReapAsync(TimeSpan.FromDays(7), 100, CancellationToken.None)).IsEqualTo(1);

    await Assert.That(await ledger.ReadOperationAsync(oldFinished, CancellationToken.None)).IsNull();
    await Assert.That(await ledger.ReadOperationAsync(recentFinished, CancellationToken.None)).IsNotNull()
      .Because("a finished operation inside the retention is kept for its outcome to be read");
    await Assert.That(await ledger.ReadOperationAsync(oldQueued.OperationId, CancellationToken.None)).IsNotNull()
      .Because("an unfinished operation is never reaped, however old");
  }

  // --- the last rebuild of a stream ------------------------------------------------------------

  [Test]
  public async Task ReadLastStreamRebuildAsync_ReturnsTheLatestOperationCoveringTheStream_AndWhetherEventsArrivedSinceAsync() {
    await using var conn = await _openAsync();
    var ledger = _ledger(_a);
    var stream = Guid.CreateVersion7();
    var earlier = _request(streams: [stream]);
    var later = _request(streams: [Guid.CreateVersion7(), stream]);
    var otherStream = _request(streams: [Guid.CreateVersion7()]);
    var otherPerspective = _request(streams: [stream]) with { PerspectiveName = "Test.Inventory" };
    foreach (var request in new[] { earlier, later, otherStream, otherPerspective }) {
      _ = await ledger.RequestAsync(request, OperationStart.Queued, CancellationToken.None);
    }
    await _execAsync(conn, $"UPDATE wh_operations SET requested_at = clock_timestamp() - INTERVAL '2 hours' WHERE operation_id = '{earlier.OperationId}'");
    await _execAsync(conn, $"UPDATE wh_operations SET requested_at = clock_timestamp() - INTERVAL '1 hour', started_at = clock_timestamp() - INTERVAL '50 minutes' WHERE operation_id = '{later.OperationId}'");
    await _eventAsync(conn, stream, 1, "clock_timestamp() - INTERVAL '3 hours'");

    var last = (await ledger.ReadLastStreamRebuildAsync(PERSPECTIVE, stream, CancellationToken.None))!;
    await Assert.That(last.Operation.OperationId).IsEqualTo(later.OperationId);
    await Assert.That(last.EventsSince).IsFalse().Because("the stream's only event is older than the rebuild");

    await _eventAsync(conn, stream, 2, "clock_timestamp()");
    await Assert.That((await ledger.ReadLastStreamRebuildAsync(PERSPECTIVE, stream, CancellationToken.None))!.EventsSince).IsTrue();
    await Assert.That(await ledger.ReadLastStreamRebuildAsync(PERSPECTIVE, Guid.CreateVersion7(), CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task ReadLastStreamRebuildAsync_AWholePerspectiveRebuild_CoversEveryStreamAsync() {
    var ledger = _ledger(_a);
    var whole = _request(streams: null) with { Mode = RebuildMode.BlueGreen };
    _ = await ledger.RequestAsync(whole, OperationStart.Queued, CancellationToken.None);

    var last = (await ledger.ReadLastStreamRebuildAsync(PERSPECTIVE, Guid.CreateVersion7(), CancellationToken.None))!;

    await Assert.That(last.Operation.OperationId).IsEqualTo(whole.OperationId);
    await Assert.That(last.Operation.StreamIds).IsNull();
    await Assert.That(last.Operation.Mode).IsEqualTo(RebuildMode.BlueGreen);
    await Assert.That(last.EventsSince).IsFalse();
  }

  // --- the store itself -------------------------------------------------------------------------

  [Test]
  public async Task Ledger_InANamedSchema_CallsItsFunctionsThereAsync() {
    // The test database is migrated into public; naming it makes the store qualify every call.
    var ledger = new PgOperationLedger(
      new PostgresArchiveConnection(async ct => await _openAsync(ct), "public"),
      new ServiceInstanceProvider(_a, "test", "test-host", 1));
    var request = _request();

    await Assert.That(await ledger.RequestAsync(request, OperationStart.Queued, CancellationToken.None)).IsTrue();
    await Assert.That((await ledger.ReadOperationAsync(request.OperationId, CancellationToken.None))!.State)
      .IsEqualTo(OperationState.Requested);
  }

  [Test]
  public async Task Ledger_StateTexts_RoundTrip_AndAnUnknownValueIsRefusedAsync() {
    foreach (var state in Enum.GetValues<OperationState>()) {
      await Assert.That(PgOperationLedger.StateOf(PgOperationLedger.StateText(state))).IsEqualTo(state);
    }
    await Assert.That(() => PgOperationLedger.StateText((OperationState)99)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => PgOperationLedger.StateOf("paused")).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => _ledger(_a).RequestAsync(_request(), (OperationStart)99, CancellationToken.None))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Ledger_NullArguments_AreRefusedAsync() {
    var database = new PostgresArchiveConnection(_ => throw new InvalidOperationException("not opened"), null);
    var instance = new ServiceInstanceProvider(_a, "test", "test-host", 1);

    await Assert.That(() => new PgOperationLedger(null!, instance)).Throws<ArgumentNullException>();
    await Assert.That(() => new PgOperationLedger(database, null!)).Throws<ArgumentNullException>();
    var ledger = new PgOperationLedger(database, instance);
    await Assert.That(() => ledger.RequestAsync(null!, OperationStart.Queued, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => ledger.ReadLastStreamRebuildAsync(null!, _a, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  // --- helpers ----------------------------------------------------------------------------------

  private PgOperationLedger _ledger(Guid instance) =>
    new(new PostgresArchiveConnection(async ct => await _openAsync(ct), null), new ServiceInstanceProvider(instance, "test", "test-host", 1));

  private static OperationRequest _request(
      IReadOnlyList<Guid>? streams = null, string? requestedBy = null, RebuildOrigin? origin = null) =>
    new(Guid.CreateVersion7(), PERSPECTIVE, RebuildMode.InPlace, streams,
      origin ?? new RebuildOrigin(null, RebuildTrigger.Requested, requestedBy));

  private static async Task<Guid> _finishedAsync(PgOperationLedger ledger) {
    var request = _request();
    _ = await ledger.RequestAsync(request, OperationStart.RunHere, CancellationToken.None);
    _ = await ledger.FinishAsync(request.OperationId, OperationState.Succeeded, new OperationOutcome(1, 0, 0, 0, 0, 0, 0), null, null,
      CancellationToken.None);
    return request.OperationId;
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken = default) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, @mode)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("mode", InstanceConnectionModes.POOLED);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _eventAsync(NpgsqlConnection conn, Guid stream, int version, string createdAt) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at) "
      + $"VALUES (@e, @s, @s, 'TestAggregate', 'Test.Happened, Test', @v, {createdAt})";
    cmd.Parameters.AddWithValue("e", Guid.CreateVersion7());
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("v", version);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>Seeds a multi-stream run (208) with streams in the given outcomes (0 pending, 1 succeeded, 2 failed).</summary>
  private static async Task _runAsync(NpgsqlConnection conn, Guid runId, bool completed, params (Guid Stream, int Outcome, string? Error)[] streams) {
    await _execAsync(conn,
      "INSERT INTO wh_multi_stream_runs (run_id, command_type, payload, stream_count, completed_at) "
      + $"VALUES ('{runId}', 'Probe.Command, Probe', '{{}}', {streams.Length}, {(completed ? "clock_timestamp()" : "NULL")})");
    foreach (var (stream, outcome, error) in streams) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "INSERT INTO wh_multi_stream_run_streams (run_id, stream_id, partition_number, outcome, error, completed_at) "
        + "VALUES (@r, @s, 0, @o, @e, CASE WHEN @o IS NULL THEN NULL ELSE clock_timestamp() END)";
      cmd.Parameters.AddWithValue("r", runId);
      cmd.Parameters.AddWithValue("s", stream);
      cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlTypes.NpgsqlDbType.Smallint) { Value = outcome == 0 ? DBNull.Value : (short)outcome });
      cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
      await cmd.ExecuteNonQueryAsync();
    }
  }
}
