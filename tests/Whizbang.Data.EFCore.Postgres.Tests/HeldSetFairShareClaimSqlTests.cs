// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3007 (defect B): the inbox acquisition shares each claim's row bound between re-taken work (rows claimed before,
/// whose lease lapsed or whose attempt failed) and fresh work (rows never claimed). While both have rows each class is
/// guaranteed its minimum share of the bound (<c>p_minimum_share</c>, a quarter by default), the rest going in the claim's
/// lane order; when one class has none, the other takes the whole bound. Before, the lanes alone decided: interactive
/// commands took every row while they kept arriving, and a set of older re-taken events took every row of their lane.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#fresh-and-re-taken-work</docs>
[Category("Integration")]
[Category("Shard5")]
public class HeldSetFairShareClaimSqlTests : EFCoreTestBase {
  private const int BOUND = 20;

  [Test]
  public async Task BothBusy_FreshCommandsRankingFirst_ReTakenEventsStillGetTheirMinimumAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedReTakenAsync(conn, instance, 40, priority: 150, isEvent: true);
    await _seedFreshAsync(conn, "cmd", 40, priority: 50, isEvent: false);

    await _claimAsync(conn, instance, BOUND);
    var (retaken, fresh) = await _leasedAsync(conn, instance);

    await Assert.That(retaken + fresh).IsEqualTo(BOUND);
    await Assert.That(retaken).IsGreaterThanOrEqualTo(5)
      .Because($"re-taken work is guaranteed a quarter of the bound however many commands rank ahead of it; got {retaken}");
    await Assert.That(fresh).IsGreaterThanOrEqualTo(5);
  }

  [Test]
  public async Task BothBusy_OlderReTakenEventsInTheSameLane_FreshEventsStillGetTheirMinimumAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedReTakenAsync(conn, instance, 40, priority: 150, isEvent: true);
    await _seedFreshAsync(conn, "evt", 40, priority: 150, isEvent: true);

    await _claimAsync(conn, instance, BOUND);
    var (retaken, fresh) = await _leasedAsync(conn, instance);

    await Assert.That(fresh).IsGreaterThanOrEqualTo(5)
      .Because($"fresh events are guaranteed a quarter of the bound however many older re-taken events share their lane; got {fresh}");
    await Assert.That(retaken).IsGreaterThanOrEqualTo(5);
  }

  [Test]
  public async Task BothBusy_OlderFreshEventsInTheSameLane_ReTakenEventsStillGetTheirMinimumAsync() {
    // The first rows the lane sorts all belong to one class (fresh, received before every re-taken row); the re-taken
    // class's heads still reach the pick for its reserve.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedReTakenAsync(conn, instance, 40, priority: 150, isEvent: true);
    await _seedFreshAsync(conn, "evt", 40, priority: 150, isEvent: true, receivedAgo: "2 hours");

    await _claimAsync(conn, instance, BOUND);
    var (retaken, fresh) = await _leasedAsync(conn, instance);

    await Assert.That(retaken).IsGreaterThanOrEqualTo(5)
      .Because($"re-taken events are guaranteed a quarter of the bound however many older fresh events share their lane; got {retaken}");
    await Assert.That(fresh).IsGreaterThanOrEqualTo(5);
  }

  [Test]
  public async Task TheOldestReTakenHeadsOnStreamsALivePeerHolds_AreSkipped_AndTheReserveIsFilledFromTheNextAsync() {
    // The extra heads run the stream tests (ownership among them) on the class's heads oldest first and stop at its
    // reserve. The ten oldest re-taken streams are held by a live peer, so they must be passed over, not counted.
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedReTakenAsync(conn, instance, 40, priority: 150, isEvent: true, noPartition: true);
    await _seedFreshAsync(conn, "cmd", 40, priority: 50, isEvent: false, noPartition: true);
    await _executeAsync(conn, $$"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ('{{peer}}', 'volume', 'peer-host', 2, NOW(), NOW(), '{}'::jsonb);
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      SELECT md5('held-stream' || g)::uuid, 0, '{{peer}}', NOW(), NOW() + INTERVAL '5 minutes' FROM generate_series(1, 10) g
      """);

    await _claimAsync(conn, instance, BOUND);
    var (retaken, fresh) = await _leasedAsync(conn, instance);
    var onPeerStreams = await _scalarAsync(conn,
      $"SELECT count(*) FROM wh_inbox_state WHERE instance_id = '{instance}' AND lease_expiry > NOW() "
      + "AND stream_id IN (SELECT md5('held-stream' || g)::uuid FROM generate_series(1, 10) g)");

    await Assert.That(onPeerStreams).IsEqualTo(0L).Because("a stream a live peer holds is the peer's");
    await Assert.That(retaken).IsGreaterThanOrEqualTo(5)
      .Because($"the reserve is filled from the re-taken heads after the peer's; got {retaken}");
    await Assert.That(fresh).IsGreaterThanOrEqualTo(5);
  }

  [Test]
  public async Task ReTakenWorkIdle_FreshWorkTakesTheWholeBoundAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedFreshAsync(conn, "cmd", 40, priority: 50, isEvent: false);

    await _claimAsync(conn, instance, BOUND);
    var (retaken, fresh) = await _leasedAsync(conn, instance);

    await Assert.That(fresh).IsEqualTo(BOUND);
    await Assert.That(retaken).IsEqualTo(0);
  }

  [Test]
  public async Task FreshWorkIdle_ReTakenWorkTakesTheWholeBoundAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedReTakenAsync(conn, instance, 40, priority: 150, isEvent: true);

    await _claimAsync(conn, instance, BOUND);
    var (retaken, fresh) = await _leasedAsync(conn, instance);

    await Assert.That(retaken).IsEqualTo(BOUND)
      .Because("the acquisition takes the whole bound, and the renewal of the claimer's own lapsed leases adds nothing past it");
    await Assert.That(fresh).IsEqualTo(0);
  }

  [Test]
  public async Task TheMinimumShare_IsTheCallersAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedReTakenAsync(conn, instance, 40, priority: 150, isEvent: true);
    await _seedFreshAsync(conn, "cmd", 40, priority: 50, isEvent: false);

    await _claimAsync(conn, instance, BOUND, minimumShare: 0.5);
    var (retaken, fresh) = await _leasedAsync(conn, instance);

    await Assert.That(retaken).IsEqualTo(10).Because("a half share each leaves nothing to the lane order");
    await Assert.That(fresh).IsEqualTo(10);
  }

  [Test]
  public async Task AClaimOfTheShapeAnOlderBuildSends_StillResolves_AndIsSharedByTheDefaultAsync() {
    var older = Guid.CreateVersion7();
    var newer = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _seedReTakenAsync(conn, older, 40, priority: 150, isEvent: true);
    await _seedFreshAsync(conn, "cmd", 40, priority: 50, isEvent: false);

    // An older build passes claim_work's arguments by position and knows no share.
    await _executeAsync(conn, $"""
      SELECT count(*) FROM claim_work('{older}', 'volume', 'volume-host', 1, {BOUND}, 10000, 300, 0.5, {BOUND}, FALSE,
        NULL, FALSE, NULL, NULL, NULL, NULL, 1, NULL, NULL, FALSE, NULL, TRUE, NULL, TRUE)
      """);
    var (olderRetaken, olderFresh) = await _leasedAsync(conn, older);
    await _claimAsync(conn, newer, BOUND);
    var (newerRetaken, newerFresh) = await _leasedAsync(conn, newer);
    var olderAfter = await _leasedAsync(conn, older);

    await Assert.That(olderRetaken).IsGreaterThanOrEqualTo(5)
      .Because("the share defaults in the store, so an older build's claim is shared too");
    await Assert.That(olderFresh).IsGreaterThanOrEqualTo(5);
    await Assert.That(newerRetaken + newerFresh).IsEqualTo(BOUND)
      .Because("the newer build's claim takes what the older one left, never a row it holds");
    await Assert.That(olderAfter).IsEqualTo((olderRetaken, olderFresh))
      .Because("the older build's leases are its own until they lapse, whatever the newer claim takes");
  }

  [Test]
  public async Task ACoordinatorsClaim_PassesItsMinimumWorkShareAsync() {
    await using var ctx = CreateDbContext();
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    await _seedReTakenAsync(conn, instance, 40, priority: 150, isEvent: true);
    await _seedFreshAsync(conn, "cmd", 40, priority: 50, isEvent: false);

    _ = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions())
      .ClaimWorkAsync(new ClaimWorkRequest(instance, "volume", "volume-host", 1, MaxStreams: BOUND, MaxAcquireRows: BOUND) {
        DrainStores = true,
        MinimumWorkShare = 0.5,
      });
    var (retaken, fresh) = await _leasedAsync(conn, instance);

    await Assert.That((retaken, fresh)).IsEqualTo((10L, 10L))
      .Because("the request's half share reaches the store; the default quarter would have left re-taken work five rows");
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>Rows this instance claimed once whose lease lapsed: attempts 1, received an hour ago.</summary>
  private static Task _seedReTakenAsync(NpgsqlConnection conn, Guid instance, int count, int priority, bool isEvent, bool noPartition = false) =>
    _executeAsync(conn, $$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT md5('held' || g)::uuid, 'Projection', 'Held.Event', '{}', '{}', NOW() - INTERVAL '1 hour' + g * INTERVAL '1 ms',
               md5('held-stream' || g)::uuid, {{isEvent}}, {{priority}}
        FROM generate_series(1, {{count}}) g
        RETURNING message_id, stream_id, received_at)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, {{priority}}, {{isEvent}}, 0, 1,
             {{(noPartition ? "NULL::INTEGER" : "compute_partition(m.stream_id, 10000)")}},
             '{{instance}}', NOW() - INTERVAL '1 second'
      FROM m
      """);

  /// <summary>Rows never claimed: attempts 0, received now, or the given interval ago.</summary>
  private static Task _seedFreshAsync(
      NpgsqlConnection conn, string tag, int count, int priority, bool isEvent, string? receivedAgo = null, bool noPartition = false) =>
    _executeAsync(conn, $$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT md5('{{tag}}' || g)::uuid, 'Handler', 'Fresh.Message', '{}', '{}',
               NOW() {{(receivedAgo is null ? "" : $"- INTERVAL '{receivedAgo}'")}} + g * INTERVAL '1 ms',
               md5('{{tag}}-stream' || g)::uuid, {{isEvent}}, {{priority}}
        FROM generate_series(1, {{count}}) g
        RETURNING message_id, stream_id, received_at)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT m.message_id, m.stream_id, m.received_at, {{priority}}, {{isEvent}}, 0, 0,
             {{(noPartition ? "NULL::INTEGER" : "compute_partition(m.stream_id, 10000)")}} FROM m
      """);

  private static async Task _claimAsync(NpgsqlConnection conn, Guid instance, int rows, double? minimumShare = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      SELECT count(*) FROM claim_work(
        p_instance_id => @inst, p_service_name => 'volume', p_host_name => 'volume-host', p_process_id => 1,
        p_max_streams => @rows, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => @rows,
        p_allow_steal => FALSE, p_acquire_inbox => TRUE, p_drain_stores => TRUE
        {(minimumShare is null ? "" : ", p_minimum_share => @share")})
      """;
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue(nameof(rows), rows);
    if (minimumShare is double share) {
      cmd.Parameters.AddWithValue(nameof(share), share);
    }
    await cmd.ExecuteScalarAsync();
  }

  /// <summary>
  /// The rows this instance holds under a live lease, by the class they were seeded in: re-taken (the lapsed held rows,
  /// whether the acquisition re-took them or the renewal of the claimer's own lapsed leases did) and fresh.
  /// </summary>
  private static async Task<(long Retaken, long Fresh)> _leasedAsync(NpgsqlConnection conn, Guid instance) {
    const string LEASED = "FROM wh_inbox_state s JOIN wh_inbox m ON m.message_id = s.message_id "
      + "WHERE s.instance_id = '{0}' AND s.lease_expiry > NOW() AND s.processed_at IS NULL";
    var retaken = await _scalarAsync(conn,
      "SELECT count(*) " + string.Format(System.Globalization.CultureInfo.InvariantCulture, LEASED, instance) + " AND m.message_type = 'Held.Event'");
    var fresh = await _scalarAsync(conn,
      "SELECT count(*) " + string.Format(System.Globalization.CultureInfo.InvariantCulture, LEASED, instance) + " AND m.message_type <> 'Held.Event'");
    return (retaken, fresh);
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    var value = await cmd.ExecuteScalarAsync();
    return value is null or DBNull ? 0L : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }
}
