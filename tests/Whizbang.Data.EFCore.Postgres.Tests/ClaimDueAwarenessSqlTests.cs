// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The claim asks only about work it could take now (#2958, C2). Its empty-call short-circuit (150) and each acquisition's
/// guard (158) opened on any pending row: a saga timer scheduled days ahead, an idle-band event withheld while the service
/// is busy (167), or an inbox row while the caller's working set is full (390) opened them on every poll, and the poll then
/// planned and ran an acquisition that could take nothing. Now they open only for a row an acquisition could take: due,
/// outside the withheld idle band, unowned or under a lease that ran out, plus the rows the caller already holds.
/// </summary>
/// <remarks>
/// The statements a claim ran are read from auto_explain notices on the test's own connection (nested statements), so
/// what is asserted does not depend on the machine. Each claim is rolled back.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#the-claim-runs-only-what-can-find-work</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1120_AClaimAsksOnlyForWorkItCouldTakeNow.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class ClaimDueAwarenessSqlTests : EFCoreTestBase {
  /// <summary>The first statement past the short-circuit: a claim that runs it did not end at the short-circuit.</summary>
  private const string PAST_THE_SHORT_CIRCUIT = "wh_refresh_stale_queue_statistics()";
  private const string OUTBOX_ACQUISITION = "claim_orphaned_outbox(";
  private const string INBOX_ACQUISITION = "claim_orphaned_inbox(";
  private const string PERSPECTIVE_ACQUISITION = "claim_orphaned_perspective_events(";
  private const int TIMERS = 1240;
  private const int WITHHELD_IDLE_EVENTS = 59;

  // --- saga timers scheduled ahead ------------------------------------------------------------------

  [Test]
  public async Task WithOnlyFutureTimersUnowned_TheClaimEndsAtItsShortCircuitAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _futureTimersAsync(conn, TIMERS);

    var claim = await _claimAsync(conn, instance);

    await Assert.That(claim.Ran(PAST_THE_SHORT_CIRCUIT)).IsEqualTo(0)
      .Because($"{TIMERS} timers scheduled a day or more ahead are no work any acquisition could take now");
  }

  [Test]
  public async Task WithOnlyFutureTimersUnowned_TheOutboxAcquisitionIsNotExecutedAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _futureTimersAsync(conn, TIMERS);
    await _heldInboxAsync(conn, instance);

    var claim = await _claimAsync(conn, instance);

    await Assert.That(claim.Ran(PAST_THE_SHORT_CIRCUIT)).IsEqualTo(1).Because("precondition: the held row keeps the claim going");
    await Assert.That(claim.Ran(OUTBOX_ACQUISITION)).IsEqualTo(0)
      .Because("the outbox guard opened on timers not yet due, and the acquisition planned and walked them to take nothing");
  }

  [Test]
  public async Task ATimerThatIsDue_AmongTimersNotYetDue_IsStillAcquiredAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _futureTimersAsync(conn, TIMERS);
    var due = await _dueTimerAsync(conn);

    var claim = await _claimAsync(conn, instance, commit: true);

    await Assert.That(claim.Ran(OUTBOX_ACQUISITION)).IsEqualTo(1);
    await Assert.That(await _outboxHolderAsync(conn, due)).IsEqualTo(instance)
      .Because("a timer takes its place once it comes due (897), and the guard opens for it");
  }

  [Test]
  [NotInParallel("claim-plan-cache")] // reads the server's table counters, which other cases' claims would add to
  public async Task AnEmptyClaimOverFutureTimers_VisitsNoTimerAsync() {
    // The owner adopted the due index (2026-12-08): without it the guard's candidate read walks every unowned timer to find
    // none due (the walk only moved from the acquisition to the guard); with it the read starts at the first due entry and
    // visits nothing. Measured in rows visited, which does not depend on the machine or on the size of the claim's plans.
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _futureTimersAsync(conn, TIMERS);
    await _execAsync(conn, "VACUUM (ANALYZE) wh_outbox");
    for (var i = 0; i < 6; i++) {
      _ = await _claimAsync(conn, instance);
    }
    var before = await _outboxTuplesReadAsync(conn);

    _ = await _claimAsync(conn, instance);

    var visited = await _outboxTuplesReadAsync(conn) - before;
    await Assert.That(visited).IsLessThanOrEqualTo(10L)
      .Because($"a claim that can take nothing visited {visited} outbox rows over {TIMERS} timers not yet due; the unowned "
        + "outbox rows' due index answers whether one is due from its first entry");
  }

  // --- the idle band while it is withheld ---------------------------------------------------------------

  [Test]
  public async Task WithOnlyWithheldIdleEventsUnowned_TheClaimEndsAtItsShortCircuitAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _idleEventsAsync(conn, WITHHELD_IDLE_EVENTS, age: "INTERVAL '26 minutes'");

    var claim = await _claimAsync(conn, instance);

    await Assert.That(claim.Ran(PAST_THE_SHORT_CIRCUIT)).IsEqualTo(0)
      .Because("idle-band events younger than the trickle bound, on a busy service, are withheld (167): no acquisition takes them");
  }

  [Test]
  public async Task WithOnlyWithheldIdleEventsUnowned_TheInboxAcquisitionIsNotExecutedAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _idleEventsAsync(conn, WITHHELD_IDLE_EVENTS, age: "INTERVAL '26 minutes'");
    await _heldOutboxAsync(conn, instance);

    var claim = await _claimAsync(conn, instance);

    await Assert.That(claim.Ran(PAST_THE_SHORT_CIRCUIT)).IsEqualTo(1).Because("precondition: the held row keeps the claim going");
    await Assert.That(claim.Ran(INBOX_ACQUISITION)).IsEqualTo(0)
      .Because("the inbox guard opened on withheld idle events, and the acquisition planned all its lanes to take nothing");
  }

  [Test]
  public async Task IdleEventsPastTheTrickleBound_AreStillAcquired_ASliceOfThemAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _idleEventsAsync(conn, WITHHELD_IDLE_EVENTS, age: "INTERVAL '31 minutes'");

    var claim = await _claimAsync(conn, instance, commit: true);

    await Assert.That(claim.Ran(INBOX_ACQUISITION)).IsEqualTo(1);
    await Assert.That(await _inboxHeldByAsync(conn, instance)).IsEqualTo(10L)
      .Because("past the trickle bound the band is admitted a slice at a time (167, the default slice of 10)");
  }

  // --- a full working set ------------------------------------------------------------------------------

  [Test]
  public async Task WithOnlyUnownedInbox_AndAFullWorkingSet_TheClaimEndsAtItsShortCircuitAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _unownedInboxAsync(conn, 5);

    var claim = await _claimAsync(conn, instance, acquireInbox: false);

    await Assert.That(claim.Ran(PAST_THE_SHORT_CIRCUIT)).IsEqualTo(0)
      .Because("with the working set at its budget the claim leases no inbox row (390), so unowned inbox rows are not work for it");
  }

  // --- what the short-circuit must never skip ----------------------------------------------------------

  [Test]
  public async Task AClaimerHoldingOnlyWorkToReOffer_StillReOffersItAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var stream = await _heldInboxAsync(conn, instance);

    var claim = await _claimAsync(conn, instance);

    await Assert.That(claim.Offered).Contains(stream).Because("held work is re-offered on every claim (#635)");
  }

  [Test]
  public async Task AClaimerWhoseOwnInboxLeaseRanOut_StillRenewsItAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var stream = await _heldInboxAsync(conn, instance, lease: "NOW() - INTERVAL '1 second'");

    var claim = await _claimAsync(conn, instance, acquireInbox: false);

    await Assert.That(claim.Offered).Contains(stream)
      .Because("the owner renews its own lapsed lease and offers the row again (462), with no inbox acquisition");
  }

  [Test]
  public async Task WithTheIdleBandWithheld_ThePerspectiveAcquisition_LeasesNoIdleEvent_AndTheClaimEndsAtItsShortCircuitAsync() {
    // The owner's ruling on design question 10 (2026-12-08): the perspective acquisition withholds the idle band as the
    // inbox's does (170: a leased idle row can never be held unoffered; the perspective re-offer skips the idle bucket
    // while it is withheld). Before, its window had no admission filter and leased the event, which then sat unoffered.
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _idlePerspectiveEventAsync(conn);

    var claim = await _claimAsync(conn, instance, commit: true);

    await Assert.That(claim.Ran(PERSPECTIVE_ACQUISITION)).IsEqualTo(0)
      .Because("an idle-band event while the band is withheld is no work the claim could take");
    await Assert.That(claim.Ran(PAST_THE_SHORT_CIRCUIT)).IsEqualTo(0);
    await Assert.That(await _perspectiveHeldByAsync(conn, instance)).IsEqualTo(0L);
  }

  [Test]
  public async Task WithTheIdleBandAdmitted_ThePerspectiveAcquisition_LeasesTheIdleEventAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    await _idlePerspectiveEventAsync(conn);

    var claim = await _claimAsync(conn, instance, commit: true, idleSettled: true);

    await Assert.That(claim.Ran(PERSPECTIVE_ACQUISITION)).IsEqualTo(1);
    await Assert.That(await _perspectiveHeldByAsync(conn, instance)).IsEqualTo(1L).Because("a settled service admits the band (167)");
  }

  // --- helpers -----------------------------------------------------------------------------------------

  private sealed record ClaimRun(IReadOnlyList<string> Statements, IReadOnlyList<Guid> Offered) {
    public int Ran(string fragment) => Statements.Count(s => s.Contains(fragment, StringComparison.Ordinal));
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static Task _registerAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, $"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ('{instance}', 'DueSvc', 'host', 1, NOW(), NOW(), '{"{}"}'::jsonb)
      """);

  private static string _claimSql(Guid instance, bool acquireInbox, bool idleSettled) => $"""
    SELECT source, work_stream_id FROM claim_work(
      p_instance_id => '{instance}', p_service_name => 'DueSvc', p_host_name => 'host', p_process_id => 1,
      p_max_streams => 100, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100,
      p_acquire_inbox => {(acquireInbox ? "TRUE" : "FALSE")}, p_idle_settled => {(idleSettled ? "TRUE" : "FALSE")})
    """;

  /// <summary>One claim, with the text of every statement it ran (auto_explain, nested statements) and the streams it offered.</summary>
  private static async Task<ClaimRun> _claimAsync(NpgsqlConnection conn, Guid instance, bool commit = false, bool acquireInbox = true,
      bool idleSettled = false) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _execAsync(conn, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """);
    conn.Notice += Collect;
    var offered = new List<Guid>();
    try {
      await _execAsync(conn, "BEGIN");
      await using (var cmd = conn.CreateCommand()) {
        cmd.CommandText = _claimSql(instance, acquireInbox, idleSettled);
        cmd.CommandTimeout = 120;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
          if (!reader.IsDBNull(1)) {
            offered.Add(reader.GetGuid(1));
          }
        }
      }
      await _execAsync(conn, commit ? "COMMIT" : "ROLLBACK");
    } finally {
      conn.Notice -= Collect;
      await _execAsync(conn, "SET auto_explain.log_min_duration = -1");
    }
    var statements = new List<string>();
    foreach (var notice in notices.Where(n => n.Contains("\"Query Text\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      statements.Add(document.RootElement.GetProperty("Query Text").GetString() ?? string.Empty);
    }
    return new ClaimRun(statements, offered);
  }

  /// <summary>Rows of wh_outbox read so far (sequential and index), with this session's counters flushed.</summary>
  private async Task<long> _outboxTuplesReadAsync(NpgsqlConnection conn) {
    await _execAsync(conn, "SELECT pg_stat_force_next_flush()");
    await using var observer = await _openAsync();
    await using var cmd = observer.CreateCommand();
    cmd.CommandText = """
      SELECT (SELECT coalesce(seq_tup_read, 0) FROM pg_stat_user_tables WHERE relname = 'wh_outbox')
           + (SELECT coalesce(sum(idx_tup_read), 0) FROM pg_stat_user_indexes WHERE relname = 'wh_outbox')::bigint
      """;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Framework saga timers written unowned by the batch strategy, scheduled a day to a week ahead (attempts 0).</summary>
  private static Task _futureTimersAsync(NpgsqlConnection conn, int count) =>
    _execAsync(conn, $"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, scheduled_for)
      SELECT gen_random_uuid(), 'saga-timers',
             CASE WHEN g % 2 = 0 THEN 'Whizbang.Sagas.SagaReclaimDueEvent, Whizbang.Sagas'
                  ELSE 'Whizbang.Sagas.SagaAbandonDeadlineEvent, Whizbang.Sagas' END,
             '{"{}"}', '{"{}"}', 0, 0, NOW() - g * INTERVAL '1 minute', gen_random_uuid(), g % 10000,
             NOW() + INTERVAL '1 day' + (g % 7) * INTERVAL '1 day' + g * INTERVAL '1 second'
      FROM generate_series(1, {count}) g
      """);

  private static async Task<Guid> _dueTimerAsync(NpgsqlConnection conn) {
    var id = Guid.CreateVersion7();
    await _execAsync(conn, $"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, scheduled_for)
      VALUES ('{id}', 'saga-timers', 'Whizbang.Sagas.SagaReclaimDueEvent, Whizbang.Sagas', '{"{}"}', '{"{}"}', 0, 0,
        NOW() - INTERVAL '2 days', gen_random_uuid(), 7, NOW() - INTERVAL '1 second')
      """);
    return id;
  }

  private static Task _heldOutboxAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, $"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, instance_id, lease_expiry)
      VALUES (gen_random_uuid(), 'topic', 'TestEvent', '{"{}"}', '{"{}"}', 0, 1, NOW(), gen_random_uuid(), 3,
        '{instance}', NOW() + INTERVAL '5 minutes')
      """);

  private static async Task<Guid> _heldInboxAsync(NpgsqlConnection conn, Guid instance, string lease = "NOW() + INTERVAL '5 minutes'") {
    var stream = Guid.CreateVersion7();
    await _execAsync(conn, $"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (gen_random_uuid(), 'TestHandler', 'TestCommand', '{"{}"}', '{"{}"}', NOW() - INTERVAL '1 minute', '{stream}', FALSE, 150)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 0, 1, 4, '{instance}', {lease} FROM m
      """);
    return stream;
  }

  private static Task _unownedInboxAsync(NpgsqlConnection conn, int count) =>
    _execAsync(conn, $"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestEvent', '{"{}"}', '{"{}"}', NOW() - INTERVAL '1 minute', gen_random_uuid(), TRUE, 150
        FROM generate_series(1, {count}) g
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 0, 0, 5 FROM m
      """);

  /// <summary>
  /// Idle-band events (priority 450), unowned, all received <paramref name="age"/> ago, already in the event store (the
  /// store pass has nothing to do for them; what is asserted is the acquisition).
  /// </summary>
  private static Task _idleEventsAsync(NpgsqlConnection conn, int count, string age) =>
    _execAsync(conn, $"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestAuditEvent', '{"{}"}', '{"{}"}', NOW() - {age}, gen_random_uuid(), TRUE, 450
        FROM generate_series(1, {count}) g
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        chain_emitted_at)
      SELECT m.message_id, m.stream_id, m.received_at, 450, TRUE, 0, 0, 6, NOW() FROM m
      """);

  private static Task _idlePerspectiveEventAsync(NpgsqlConnection conn) =>
    _execAsync(conn, """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
        created_at, priority)
      VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), 8, 0, 0, NOW(), 450)
      """);

  private static async Task<Guid?> _outboxHolderAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT instance_id FROM wh_outbox WHERE message_id = '{messageId}'";
    return await cmd.ExecuteScalarAsync() is Guid holder ? holder : null;
  }

  private static async Task<long> _inboxHeldByAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_inbox_state WHERE instance_id = '{instance}'";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _perspectiveHeldByAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_perspective_events WHERE instance_id = '{instance}'";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
  }
}
