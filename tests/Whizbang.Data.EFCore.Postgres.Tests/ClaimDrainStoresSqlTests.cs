// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A claim whose caller's drain stores what it fetches runs no store pass (#2958, D5). The store pass (158, 349) wrote the
/// event store and the perspective rows for the inbox events the claimer holds, inside every claim that held one, and was
/// 18 percent of the claim's time on a development fleet. The drain now stores the events of the streams it fetches
/// (fetch_inbox_batch_stored, 1142). A caller says so with p_drain_stores; an older caller, whose drain's fetch does not
/// store, keeps the claim's pass (the parameter defaults to FALSE), so a rolling deploy never strands an event unstored.
/// </summary>
/// <remarks>
/// With the drain storing, the claim must hand it the streams whose events are still unstored, which the re-offer used to
/// pass over (349): it offers them, a row the store holds back for its head or its predecessor (failure_reason 30 or 32)
/// included, on the claim's cadence, as the claim's own pass re-tried it before. And a held-back row costs no attempt when
/// it is acquired again (after a release, or a lapse another instance takes over): it has not run, it waits.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#the-claim-runs-only-what-can-find-work</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1120_AClaimAsksOnlyForWorkItCouldTakeNow.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ClaimDrainStoresSqlTests : EFCoreTestBase {
  private const string STORE_PASS = "_emit_event_store_chain_for_inbox(";
  /// <summary>MessageFailureReason.Unknown, the column's value for a row nothing has marked.</summary>
  private const int UNKNOWN_FAILURE_REASON = 99;

  [Test]
  public async Task WithTheDrainStoring_TheClaimRunsNoStorePass_AndOffersTheUnstoredStreamAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var stream = await _heldUnstoredEventAsync(conn, instance, failureReason: null);

    var claim = await _claimAsync(conn, instance, drainStores: true);

    await Assert.That(claim.Ran(STORE_PASS)).IsEqualTo(0).Because("the drain stores the events of the streams it fetches");
    await Assert.That(claim.Offered).Contains(stream)
      .Because("an unstored event is exactly what the drain must be handed now; offered nothing, it would never be stored");
  }

  [Test]
  [Arguments(30)]
  [Arguments(32)]
  public async Task WithTheDrainStoring_AHeldBackEvent_IsOfferedOnTheClaimsCadenceAsync(int heldBack) {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var stream = await _heldUnstoredEventAsync(conn, instance, failureReason: heldBack);

    var claim = await _claimAsync(conn, instance, drainStores: true);

    await Assert.That(claim.Offered).Contains(stream)
      .Because("the drain's pass re-tries a held-back event when it is offered, as the claim's own pass re-tried it on every claim");
  }

  [Test]
  public async Task AnOlderCaller_TheClaimStoresAsBeforeAsync() {
    // Characterization: the caller before D5 passes no p_drain_stores; its drain's fetch does not store. (That the
    // re-offer then passes over an event the pass held back is HeldBackEventsDoNotCrowdTheReOfferTests'.)
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    _ = await _heldUnstoredEventAsync(conn, instance, failureReason: null);

    var claim = await _claimAsync(conn, instance, drainStores: null);

    await Assert.That(claim.Ran(STORE_PASS)).IsEqualTo(1).Because("the claim's own pass stores for a caller whose drain does not");
  }

  [Test]
  [Arguments(30)]
  [Arguments(32)]
  public async Task AHeldBackRow_AcquiredAgain_IsNotChargedAndKeepsItsMarkerAsync(int heldBack) {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var message = Guid.CreateVersion7();
    // Held by an instance that is gone, its lease lapsed: the claim takes it over through its expired lane.
    await _inboxEventAsync(conn, message, Guid.CreateVersion7(), holder: peer, lease: "NOW() - INTERVAL '1 minute'", attempts: 1,
      failureReason: heldBack);

    await _acquireInboxAsync(conn, instance);

    var (holder, attempts, reason) = await _rowAsync(conn, message);
    await Assert.That(holder).IsEqualTo(instance).Because("precondition: the lapsed lease was taken over");
    await Assert.That(attempts).IsEqualTo(1).Because("a row waiting for its head or predecessor has not run; acquiring it costs nothing");
    await Assert.That(reason).IsEqualTo(heldBack).Because("its wait is not an attempt that ended, so it is not stamped LeaseExpired");
  }

  [Test]
  public async Task ARowThatIsNotHeldBack_AcquiredAfterALapse_IsChargedAndStamped_AsBeforeAsync() {
    // Characterization of 740's accounting, which the held-back exception leaves alone.
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var message = Guid.CreateVersion7();
    await _inboxEventAsync(conn, message, Guid.CreateVersion7(), holder: Guid.CreateVersion7(), lease: "NOW() - INTERVAL '1 minute'",
      attempts: 1, failureReason: null);

    await _acquireInboxAsync(conn, instance);

    var (_, attempts, reason) = await _rowAsync(conn, message);
    await Assert.That(attempts).IsEqualTo(2);
    await Assert.That(reason).IsEqualTo(6).Because("LeaseExpired");
  }

  // --- the coordinator's claim ---------------------------------------------------------------------------

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ACoordinatorsClaim_SaysWhetherItsDrainStores_AndTheClaimStoresOnlyWhenItDoesNotAsync(bool drainStores) {
    await using var ctx = CreateDbContext();
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);
    var message = Guid.CreateVersion7();
    await _inboxEventAsync(conn, message, Guid.CreateVersion7(), instance, "NOW() + INTERVAL '5 minutes'", attempts: 1, failureReason: null);

    _ = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions())
      .ClaimWorkAsync(new ClaimWorkRequest(instance, "DrainSvc", "host", 1) { DrainStores = drainStores });

    await Assert.That(await _storedAsync(conn, message)).IsEqualTo(!drainStores)
      .Because(drainStores
        ? "the caller's drain stores what it fetches, so the claim leaves the event to it"
        : "a caller whose drain does not store keeps the claim's own pass");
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
    _execAsync(conn, $$"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ('{{instance}}', 'DrainSvc', 'host', 1, NOW(), NOW(), '{}'::jsonb)
      """);

  /// <summary>
  /// An inbox event the caller holds under a live lease, never stored (chain_emitted_at NULL), with the store's hold-back
  /// marker when given (otherwise Unknown, 99, as the store writes); returns its stream.
  /// </summary>
  private static async Task<Guid> _heldUnstoredEventAsync(NpgsqlConnection conn, Guid instance, int? failureReason) {
    var stream = Guid.CreateVersion7();
    await _inboxEventAsync(conn, Guid.CreateVersion7(), stream, instance, "NOW() + INTERVAL '5 minutes'", attempts: 1, failureReason);
    return stream;
  }

  private static Task _inboxEventAsync(NpgsqlConnection conn, Guid message, Guid stream, Guid holder, string lease, int attempts,
      int? failureReason) =>
    _execAsync(conn, $$$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES ('{{{message}}}', 'TestHandler', 'Test.Domain.ThingHappened, Test', '{"p": {}}', '{}', NOW() - INTERVAL '2 minutes',
                '{{{stream}}}', TRUE, 150)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry, failure_reason)
      SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 1, {{{attempts}}}, 3, '{{{holder}}}', {{{lease}}},
             {{{(failureReason ?? UNKNOWN_FAILURE_REASON).ToString(System.Globalization.CultureInfo.InvariantCulture)}}}
      FROM m
      """);

  /// <summary>One claim, with the text of every statement it ran (auto_explain) and the inbox streams it offered.</summary>
  private static async Task<ClaimRun> _claimAsync(NpgsqlConnection conn, Guid instance, bool? drainStores, bool commit = false) {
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
        var drain = string.Empty;
        if (drainStores is not null) {
          drain = drainStores.Value ? ", p_drain_stores => TRUE" : ", p_drain_stores => FALSE";
        }
        cmd.CommandText = $"""
          SELECT source, work_stream_id FROM claim_work(
            p_instance_id => '{instance}', p_service_name => 'DrainSvc', p_host_name => 'host', p_process_id => 1,
            p_max_streams => 100, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100{drain})
          """;
        cmd.CommandTimeout = 120;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
          if (reader.GetString(0) == "inbox" && !reader.IsDBNull(1)) {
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

  /// <summary>The inbox acquisition alone, as claim_work calls it for a sole instance (no store pass runs after it).</summary>
  private static Task _acquireInboxAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, $"""
      SELECT count(*) FROM claim_orphaned_inbox('{instance}', 0, 1, NOW() + INTERVAL '300 seconds', NOW(), 10000,
        NOW() - INTERVAL '30 seconds', 100, FALSE, 0, TRUE, NULL::SMALLINT[], NULL::SMALLINT)
      """);

  private static async Task<(Guid? Holder, int Attempts, int? Reason)> _rowAsync(NpgsqlConnection conn, Guid message) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT instance_id, attempts, failure_reason FROM wh_inbox_state WHERE message_id = '{message}'";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt32(2));
  }

  private static async Task<bool> _storedAsync(NpgsqlConnection conn, Guid message) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT chain_emitted_at IS NOT NULL FROM wh_inbox_state WHERE message_id = '{message}'";
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
  }
}
