// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The one row filter for "work this instance could take now" (#2958, C2): <c>_wh_claimable_candidates</c> returns the
/// pending rows of one queue an acquisition could lease, ownership aside, at most the number asked for. A row counts when
/// it is due, unowned or under a lease that ran out (the caller's own, or anyone's when asked), and outside the withheld
/// idle band. A live lease never counts. The claim's early exit and every acquisition guard ask it for one row; the
/// pull sources test ownership over the rows it returns.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#planning</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1120_AClaimAsksOnlyForWorkItCouldTakeNow.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class ClaimableCandidatesSqlTests : EFCoreTestBase {
  private const short OUTBOX = 0;
  private const short INBOX = 1;
  private const short PERSPECTIVE = 2;
  private static readonly Guid _me = new("00000000-0000-0000-0000-0000000000a1");
  private static readonly Guid _peer = new("00000000-0000-0000-0000-0000000000b2");

  // --- the outbox ------------------------------------------------------------------------------------

  [Test]
  public async Task Outbox_OnlyTimersNotYetDue_AreNotCandidatesAsync() {
    await using var conn = await _openAsync();
    for (var i = 1; i <= 20; i++) {
      await _outboxAsync(conn, partition: i, scheduled: $"NOW() + INTERVAL '{i} hours'");
    }

    await Assert.That(await _candidatesAsync(conn, OUTBOX, limit: 10)).IsEmpty()
      .Because("a timer scheduled ahead is not claimable until it comes due (897)");
  }

  [Test]
  public async Task Outbox_ADueRowBehindTimersNotYetDue_IsACandidate_WithItsPartitionAndStreamAsync() {
    await using var conn = await _openAsync();
    for (var i = 1; i <= 20; i++) {
      await _outboxAsync(conn, partition: i, scheduled: $"NOW() + INTERVAL '{i} hours'", age: "INTERVAL '1 day'");
    }
    var stream = Guid.CreateVersion7();
    await _outboxAsync(conn, partition: 77, scheduled: "NOW() - INTERVAL '1 second'", stream: stream);

    var candidates = await _candidatesAsync(conn, OUTBOX, limit: 10);

    await Assert.That(candidates.Count).IsEqualTo(1);
    await Assert.That(candidates[0].Partition).IsEqualTo(77);
    await Assert.That(candidates[0].Stream).IsEqualTo(stream);
  }

  [Test]
  public async Task Outbox_LiveLeases_CoalescePendingAndProcessedRows_AreNotCandidatesAsync() {
    await using var conn = await _openAsync();
    await _outboxAsync(conn, partition: 1, holder: _me, lease: "NOW() + INTERVAL '5 minutes'");
    await _outboxAsync(conn, partition: 2, holder: _peer, lease: "NOW() + INTERVAL '5 minutes'");
    await _outboxAsync(conn, partition: 3, coalesce: true);
    await _outboxAsync(conn, partition: 4, processed: true);

    await Assert.That(await _candidatesAsync(conn, OUTBOX, limit: 10)).IsEmpty();
  }

  [Test]
  public async Task Outbox_ALapsedLease_IsTheCallersOwn_OrAnyonesWhenAskedAsync() {
    await using var conn = await _openAsync();
    await _outboxAsync(conn, partition: 1, holder: _me, lease: "NOW() - INTERVAL '1 second'");
    await _outboxAsync(conn, partition: 2, holder: _peer, lease: "NOW() - INTERVAL '1 second'");

    var own = await _candidatesAsync(conn, OUTBOX, limit: 10, peerLapsed: false);
    var any = await _candidatesAsync(conn, OUTBOX, limit: 10, peerLapsed: true);

    await Assert.That(_partitions(own)).IsEquivalentTo([1]);
    await Assert.That(_partitions(any)).IsEquivalentTo([1, 2]);
  }

  // --- the inbox -------------------------------------------------------------------------------------

  [Test]
  public async Task Inbox_IdleBandEventsWhileWithheld_AreNotCandidates_AndAreOnceAdmittedAsync() {
    await using var conn = await _openAsync();
    for (var i = 1; i <= 59; i++) {
      await _inboxAsync(conn, partition: i, priority: 450, isEvent: true);
    }

    await Assert.That(await _candidatesAsync(conn, INBOX, limit: 1, idleAdmitted: false)).IsEmpty()
      .Because("the idle band is withheld while the service is busy (167); acquisition would take none of these");
    await Assert.That(await _candidatesAsync(conn, INBOX, limit: 1, idleAdmitted: true)).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Inbox_AnIdleBandCommand_IsACandidateWhileTheBandIsWithheldAsync() {
    // The acquisition's command lane takes a command of any priority above 99, the idle band included (170), so the
    // filter must not withhold it.
    await using var conn = await _openAsync();
    for (var i = 1; i <= 10; i++) {
      await _inboxAsync(conn, partition: i, priority: 450, isEvent: true);
    }
    await _inboxAsync(conn, partition: 42, priority: 450, isEvent: false);

    var candidates = await _candidatesAsync(conn, INBOX, limit: 1, idleAdmitted: false);

    await Assert.That(_partitions(candidates)).IsEquivalentTo([42]);
  }

  [Test]
  public async Task Inbox_AWithheldIdleBacklogPastTheProbe_IsReportedAsUndecided_NotHiddenAsync() {
    // Telling an idle command from idle events needs each row's kind, which no unowned index carries. The probe reads a
    // bounded number of the band's rows; a band deeper than that may hide a command, so it answers with one row of no
    // partition (anyone's), never with nothing: the guard opens as before, the pull source wakes as before.
    await using var conn = await _openAsync();
    await _inboxIdleEventsAsync(conn, 70);

    var candidates = await _candidatesAsync(conn, INBOX, limit: 1, idleAdmitted: false);

    await Assert.That(candidates.Count).IsEqualTo(1);
    await Assert.That(candidates[0].Partition).IsNull();
    await Assert.That(candidates[0].Stream).IsNull();
  }

  [Test]
  [Arguments(50, false)]
  [Arguments(150, true)]
  [Arguments(150, false)]
  [Arguments(250, true)]
  public async Task Inbox_ADueUnownedRowOutsideTheIdleBand_IsACandidateAsync(int priority, bool isEvent) {
    await using var conn = await _openAsync();
    await _inboxAsync(conn, partition: 9, priority: 450, isEvent: true);
    await _inboxAsync(conn, partition: 5, priority: priority, isEvent: isEvent);

    var candidates = await _candidatesAsync(conn, INBOX, limit: 1, idleAdmitted: false);

    await Assert.That(_partitions(candidates)).IsEquivalentTo([5]);
  }

  [Test]
  public async Task Inbox_ARowNotYetDue_AndLiveLeases_AreNotCandidatesAsync() {
    await using var conn = await _openAsync();
    await _inboxAsync(conn, partition: 1, priority: 150, isEvent: true, scheduled: "NOW() + INTERVAL '1 hour'");
    await _inboxAsync(conn, partition: 2, priority: 150, isEvent: true, holder: _me, lease: "NOW() + INTERVAL '5 minutes'");
    await _inboxAsync(conn, partition: 3, priority: 150, isEvent: true, holder: _peer, lease: "NOW() + INTERVAL '5 minutes'");

    await Assert.That(await _candidatesAsync(conn, INBOX, limit: 10, idleAdmitted: true)).IsEmpty();
  }

  [Test]
  public async Task Inbox_ALapsedLease_IsTheCallersOwn_OrAnyonesWhenAskedAsync() {
    await using var conn = await _openAsync();
    await _inboxAsync(conn, partition: 1, priority: 150, isEvent: true, holder: _me, lease: "NOW() - INTERVAL '1 second'");
    await _inboxAsync(conn, partition: 2, priority: 450, isEvent: true, holder: _peer, lease: "NOW() - INTERVAL '1 second'");

    var own = await _candidatesAsync(conn, INBOX, limit: 10, peerLapsed: false);
    var any = await _candidatesAsync(conn, INBOX, limit: 10, peerLapsed: true);

    await Assert.That(_partitions(own)).IsEquivalentTo([1]);
    await Assert.That(_partitions(any)).IsEquivalentTo([1, 2])
      .Because("the expired lanes take a lapsed idle row whatever the band's admission (170)");
  }

  // --- the perspective events --------------------------------------------------------------------------

  [Test]
  public async Task Perspective_TheIdleBand_IsACandidateOnlyOnceAdmitted_AndALiveLeaseNeverAsync() {
    await using var conn = await _openAsync();
    await _perspectiveAsync(conn, partition: 1, priority: 450);
    await _perspectiveAsync(conn, partition: 2, priority: 150, holder: _peer, lease: "NOW() + INTERVAL '5 minutes'");
    await _perspectiveAsync(conn, partition: 3, priority: 150, scheduled: "NOW() + INTERVAL '1 hour'");

    await Assert.That(await _candidatesAsync(conn, PERSPECTIVE, limit: 10, idleAdmitted: false)).IsEmpty();
    await Assert.That(_partitions(await _candidatesAsync(conn, PERSPECTIVE, limit: 10, idleAdmitted: true)))
      .IsEquivalentTo([1]);
  }

  [Test]
  public async Task Perspective_ALapsedLease_IsTheCallersOwn_OrAnyonesWhenAskedAsync() {
    await using var conn = await _openAsync();
    await _perspectiveAsync(conn, partition: 1, priority: 150, holder: _me, lease: "NOW() - INTERVAL '1 second'");
    await _perspectiveAsync(conn, partition: 2, priority: 150, holder: _peer, lease: "NOW() - INTERVAL '1 second'");

    var own = await _candidatesAsync(conn, PERSPECTIVE, limit: 10, peerLapsed: false);
    var any = await _candidatesAsync(conn, PERSPECTIVE, limit: 10, peerLapsed: true);

    await Assert.That(_partitions(own)).IsEquivalentTo([1]);
    await Assert.That(_partitions(any)).IsEquivalentTo([1, 2]);
  }

  // --- the bound -------------------------------------------------------------------------------------

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE)]
  public async Task EveryQueue_ReturnsAtMostTheRowsAskedForAsync(short queue) {
    await using var conn = await _openAsync();
    for (var i = 1; i <= 12; i++) {
      switch (queue) {
        case OUTBOX: await _outboxAsync(conn, partition: i); break;
        case INBOX: await _inboxAsync(conn, partition: i, priority: 150, isEvent: true); break;
        default: await _perspectiveAsync(conn, partition: i, priority: 150); break;
      }
    }

    await Assert.That(await _candidatesAsync(conn, queue, limit: 5)).Count().IsEqualTo(5);
    await Assert.That(await _candidatesAsync(conn, queue, limit: 1)).Count().IsEqualTo(1);
  }

  [Test]
  public async Task TheFilter_KeepsItsPlans_AndWritesNothingAsync() {
    await using var conn = await _openAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT p.provolatile, coalesce(array_to_string(p.proconfig, ','), '')
      FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
      WHERE n.nspname = 'public' AND p.proname = '_wh_claimable_candidates'
      """;
    await using var reader = await cmd.ExecuteReaderAsync();
    await Assert.That(await reader.ReadAsync()).IsTrue().Because("the filter is installed");
    await Assert.That(reader.GetChar(0)).IsEqualTo('s').Because("STABLE: it reads, and writes nothing");
    await Assert.That(reader.GetString(1)).Contains("plan_cache_mode=auto")
      .Because("asked on every claim, its plans are kept between polls (1016), whatever claim_work forces");
  }

  // --- helpers -----------------------------------------------------------------------------------------

  /// <summary>The candidates' partitions, a row of no partition as -1.</summary>
  private static List<int> _partitions(List<(int? Partition, Guid? Stream)> candidates) => candidates.ConvertAll(c => c.Partition ?? -1);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task<List<(int? Partition, Guid? Stream)>> _candidatesAsync(NpgsqlConnection conn, short queue, int limit,
      bool idleAdmitted = true, bool peerLapsed = true) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT partition_number, stream_id FROM _wh_claimable_candidates(@queue, @me, NOW(), @idle, @peer, @limit)";
    cmd.Parameters.AddWithValue(nameof(queue), queue);
    cmd.Parameters.AddWithValue("me", _me);
    cmd.Parameters.AddWithValue("idle", idleAdmitted);
    cmd.Parameters.AddWithValue("peer", peerLapsed);
    cmd.Parameters.AddWithValue(nameof(limit), limit);
    var rows = new List<(int?, Guid?)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
    }
    return rows;
  }

  private static async Task _outboxAsync(NpgsqlConnection conn, int partition, string scheduled = "NULL", Guid? holder = null,
      string lease = "NULL", bool coalesce = false, bool processed = false, string age = "INTERVAL '1 minute'", Guid? stream = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $$"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, instance_id, lease_expiry, scheduled_for, coalesce_group, processed_at)
      VALUES (gen_random_uuid(), 'topic', 'Whizbang.Sagas.SagaReclaimDueEvent, Whizbang.Sagas', '{}', '{}', 0, 0,
        NOW() - {{age}}, @stream, @partition, @holder, {{lease}}, {{scheduled}},
        {{(coalesce ? "'group'" : "NULL")}}, {{(processed ? "NOW()" : "NULL")}})
      """;
    cmd.Parameters.AddWithValue(nameof(stream), stream ?? Guid.CreateVersion7());
    cmd.Parameters.AddWithValue(nameof(partition), partition);
    cmd.Parameters.AddWithValue(nameof(holder), (object?)holder ?? DBNull.Value);
    cmd.Parameters[2].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _inboxAsync(NpgsqlConnection conn, int partition, int priority, bool isEvent, string scheduled = "NULL",
      Guid? holder = null, string lease = "NULL") {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (gen_random_uuid(), 'TestHandler', 'TestMessage', '{}', '{}', NOW() - INTERVAL '1 minute', gen_random_uuid(),
                @isEvent, @priority)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry, scheduled_for)
      SELECT m.message_id, m.stream_id, m.received_at, @priority, @isEvent, 0, 0, @partition, @holder, {{lease}}, {{scheduled}}
      FROM m
      """;
    cmd.Parameters.AddWithValue(nameof(isEvent), isEvent);
    cmd.Parameters.AddWithValue(nameof(priority), priority);
    cmd.Parameters.AddWithValue(nameof(partition), partition);
    cmd.Parameters.AddWithValue(nameof(holder), (object?)holder ?? DBNull.Value);
    cmd.Parameters[3].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _inboxIdleEventsAsync(NpgsqlConnection conn, int count) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'TestHandler', 'TestEvent', '{}', '{}', NOW() - INTERVAL '1 minute' + g * INTERVAL '1 microsecond',
               gen_random_uuid(), TRUE, 450
        FROM generate_series(1, @count) g
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT m.message_id, m.stream_id, m.received_at, 450, TRUE, 0, 0, 1 FROM m
      """;
    cmd.Parameters.AddWithValue(nameof(count), count);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _perspectiveAsync(NpgsqlConnection conn, int partition, int priority, string scheduled = "NULL",
      Guid? holder = null, string lease = "NULL") {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
        created_at, priority, instance_id, lease_expiry, scheduled_for)
      VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), @partition, 0, 0, NOW(), @priority,
        @holder, {lease}, {scheduled})
      """;
    cmd.Parameters.AddWithValue(nameof(partition), partition);
    cmd.Parameters.AddWithValue(nameof(priority), priority);
    cmd.Parameters.AddWithValue(nameof(holder), (object?)holder ?? DBNull.Value);
    cmd.Parameters[2].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid;
    await cmd.ExecuteNonQueryAsync();
  }
}
