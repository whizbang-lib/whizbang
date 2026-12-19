// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3158: whether a digest epoch is still unsettled is asked in three places, and they give one answer for an epoch holding
/// each kind of row: the closure (<c>wh_close_digest_epochs</c>, which closes an epoch only once it is settled), the fold's
/// read (<c>_wh_read_epoch_buckets</c> given the instant an arrival is unsettled from), and the sealed-history re-check
/// (<c>wh_recheck_digest_epochs</c>, which skips an epoch holding an unsettled arrival). The kinds: an event the store
/// holds at a position in the epoch, fresh or settled, counted by the fold or not; history a cut carried away from the
/// epoch (<c>wh_digest_epoch_removed</c>), which has no arrival of its own and is settled by definition; and an event
/// placed in the epoch by verification (<c>wh_verified_placements</c>), which is placed only once it has settled.
/// </summary>
/// <remarks>
/// The closure is asked on one received lane, the re-check on another sealed before the row arrived (a sealed epoch is
/// what it reads), and the read on the first. The instant is fixed, so no row's age depends on when the test runs.
/// </remarks>
/// <docs>resilience/stream-integrity#seal-re-check</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1441_AnEpochsSettlednessIsDecidedOnce.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class UnsettledEpochAgreementTests : EFCoreTestBase {
  private const string TYPE = "Contracts.UnsettledEpochProbe";
  private const string NOW = "2026-06-01T12:00:00Z";
  private const int SETTLE_SECONDS = 3600;
  private static readonly Guid _closedLane = new("3158a000-0000-4000-8000-00000000000a");
  private static readonly Guid _recheckedLane = new("3158b000-0000-4000-8000-00000000000b");

  [Test]
  [Arguments("fresh event", true)]
  [Arguments("fresh event the fold does not count", true)]
  [Arguments("settled event", false)]
  [Arguments("carried history", false)]
  [Arguments("placed event", false)]
  public async Task TheClosureTheReadAndTheRecheck_GiveOneAnswer_ForAnEpochHoldingEachKindOfRowAsync(string kind, bool unsettled) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await _executeAsync(connection, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('integrity_epoch_width', '100', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    // Width 100: a settled event in epoch 0 and one in epoch 2, so the closure's candidates are epochs 0 and 1.
    var ids = 0;
    foreach (var lane in new[] { _closedLane, _recheckedLane }) {
      await _eventAsync(connection, lane, ++ids, 50, ageSeconds: 7200);
      await _eventAsync(connection, lane, ++ids, 250, ageSeconds: 7200);
    }
    // The re-checked lane's epochs are sealed before its row arrives.
    await _executeAsync(connection, $"SELECT * FROM wh_close_digest_epochs('{NOW}', {SETTLE_SECONDS}, 10, ARRAY['{_closedLane}']::uuid[])");
    await Assert.That(await _closedThroughAsync(connection, _recheckedLane)).IsEqualTo(1L).Because("precondition: epochs 0 and 1 are sealed");
    foreach (var lane in new[] { _closedLane, _recheckedLane }) {
      await _rowAsync(connection, lane, kind, ++ids);
    }

    var byRead = await _scalarAsync<bool>(connection,
      $"SELECT EXISTS (SELECT 1 FROM _wh_read_epoch_buckets('{_closedLane}', 1, 100, '{NOW}'::timestamptz - make_interval(secs => {SETTLE_SECONDS})) b "
      + "WHERE b.b_type IS NULL)");
    await _executeAsync(connection, $"SELECT * FROM wh_close_digest_epochs('{NOW}', {SETTLE_SECONDS}, 10, ARRAY['{_recheckedLane}']::uuid[])");
    var byClosure = await _closedThroughAsync(connection, _closedLane) < 1;
    await _executeAsync(connection, $"SELECT * FROM wh_recheck_digest_epochs('{NOW}', {SETTLE_SECONDS}, 10, NULL, 0, FALSE)");
    var byRecheck = !await _scalarAsync<bool>(connection,
      $"SELECT rechecked_at IS NOT NULL FROM wh_digest_epoch_seals WHERE origin_service_id = '{_recheckedLane}' AND epoch_id = 1");

    await Assert.That((byRead, byClosure, byRecheck)).IsEqualTo((unsettled, unsettled, unsettled))
      .Because($"an epoch holding {kind} is {(unsettled ? "unsettled" : "settled")} to the read, the closure and the re-check alike");
  }

  [Test]
  public async Task TheRule_IsInlined_NeverCalledByTheClosureTheReadOrTheRecheckAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await _executeAsync(connection, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('integrity_epoch_width', '100', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var ids = 0;
    foreach (var position in new long[] { 50, 150, 250 }) {
      await _eventAsync(connection, _closedLane, ++ids, position, ageSeconds: 7200);
    }
    await _eventAsync(connection, _closedLane, ids + 1, 160, ageSeconds: 10);
    await using var transaction = await InlinedFunctionCalls.BeginAsync(connection);

    foreach (var sql in new[] {
        $"SELECT * FROM wh_close_digest_epochs('{NOW}', {SETTLE_SECONDS}, 10)",
        $"SELECT * FROM wh_recheck_digest_epochs('{NOW}', {SETTLE_SECONDS}, 10, NULL, 0, TRUE)",
        $"SELECT * FROM _wh_read_epoch_buckets('{_closedLane}', 1, 100, wh_unsettled_from('{NOW}', {SETTLE_SECONDS}))",
        // Every argument a constant, as a statement's first plans bind them: the planner would call an IMMUTABLE function to fold it.
        $"SELECT wh_arrived_unsettled('{NOW}'::timestamptz, wh_unsettled_from('{NOW}', {SETTLE_SECONDS}))" }) {
      await using var command = new NpgsqlCommand(sql, connection, transaction);
      await command.ExecuteNonQueryAsync();
    }
    var calls = await InlinedFunctionCalls.CountAsync(connection, transaction,
      "wh_unsettled_from", "wh_arrived_unsettled", "wh_close_digest_epochs", "wh_recheck_digest_epochs", "_wh_read_epoch_buckets");

    await Assert.That(calls["wh_close_digest_epochs"] * calls["wh_recheck_digest_epochs"] * calls["_wh_read_epoch_buckets"]).IsGreaterThan(0L)
      .Because("precondition: calls are tracked, and the closure, the re-check and the read each ran");
    await Assert.That((calls["wh_unsettled_from"], calls["wh_arrived_unsettled"])).IsEqualTo((0L, 0L))
      .Because("the rule's two functions are inlined into every caller: their expression is in the plan, never a call");
  }

  // The closure's settled maximum asks for a settled arrival as NOT of the rule; the planner turns it back into the
  // comparison it was, so the plan is the one the inline text had, on either lane.
  [Test]
  [Arguments("es.origin_service_id IS NULL AND es.commit_sequence IS NOT NULL", "es.commit_sequence")]
  [Arguments("es.origin_service_id = '3158a000-0000-4000-8000-00000000000a' AND es.origin_commit_sequence IS NOT NULL", "es.origin_commit_sequence")]
  public async Task TheClosuresSettledMaximum_HasThePlanTheInlineTextHadAsync(string lane, string position) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var instant = $"'{NOW}'::timestamptz - make_interval(secs => {SETTLE_SECONDS})";

    var inline = await _planAsync(connection, $"SELECT MAX({position}) FROM wh_event_store es WHERE {lane} AND es.created_at < {instant}");
    var byRule = await _planAsync(connection,
      $"SELECT MAX({position}) FROM wh_event_store es WHERE {lane} AND NOT wh_arrived_unsettled(es.created_at, wh_unsettled_from('{NOW}', {SETTLE_SECONDS}))");

    await Assert.That(byRule).IsEqualTo(inline).Because("the rule's functions are inlined, and NOT (at or after) is planned as before");
  }

  [Test]
  public async Task DigestWindowsAndSettledMax_AgreeWithTheOneRule_OnExactBoundary_AndKeepInlinedPlansAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var lane = Guid.Parse("3195c000-0000-4000-8000-00000000000c");
    // Two events straddling the exact unsettled boundary (NOW - 3600s = 2026-06-01T11:00:00Z):
    // position 10 at 10:59:59Z (settled, age 3601s) and position 20 at 11:00:00Z (at unsettled_from, age 3600s).
    await _eventAsync(connection, lane, 1, 10, ageSeconds: 3601);
    await _eventAsync(connection, lane, 2, 20, ageSeconds: 3600);

    // #3220: EXPLAIN of a PL/pgSQL function shows a Function Scan, never the statements inside it, so a plan read that
    // way cannot see whether the rule is inlined. The statements' real plans call no inlined function: the calls the
    // server counts while the three run are the proof.
    await using var transaction = await InlinedFunctionCalls.BeginAsync(connection);
    var settledMaxReceived = await _scalarAsync<long?>(connection,
      $"SELECT integrity_settled_max('{lane}', '{NOW}', {SETTLE_SECONDS})");
    var windowCount = await _scalarAsync<int>(connection,
      $"SELECT COALESCE(SUM(event_count), 0)::int FROM compute_type_digests_epoch_window('{lane}', ARRAY['{TYPE}']::text[], 0, 100, '{NOW}', {SETTLE_SECONDS})");
    var epochCount = await _scalarAsync<int>(connection,
      $"SELECT COALESCE(SUM(event_count), 0)::int FROM compute_type_digests_epoch('{lane}', ARRAY['{TYPE}']::text[], '{NOW}', {SETTLE_SECONDS})");
    var calls = await InlinedFunctionCalls.CountAsync(connection, transaction, _ruleCallers.Concat(_rule).ToArray());

    await Assert.That(settledMaxReceived).IsEqualTo(10L)
      .Because("the event right at unsettled_from is unsettled and must not close the settled ceiling");
    await Assert.That(windowCount).IsEqualTo(1)
      .Because("the epoch window digest includes the settled event and excludes the boundary event");
    await Assert.That(epochCount).IsEqualTo(1)
      .Because("the epoch digest includes the settled event and excludes the boundary event");
    await Assert.That(_ruleCallers.Select(f => calls[f]).All(n => n > 0)).IsTrue()
      .Because("precondition: calls are tracked, and each of the three ran its own statements");
    await Assert.That((calls["wh_unsettled_from"], calls["wh_arrived_unsettled"])).IsEqualTo((0L, 0L))
      .Because("the rule's two functions are inlined into the statements of the digest paths: never called, so never a plan boundary");
  }

  // The check above can fail: the same three, with the rule made a function the planner cannot inline, count its calls.
  [Test]
  public async Task DigestWindowsAndSettledMax_WithTheRuleNotInlinable_CountItsCallsAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var lane = Guid.Parse("3195c000-0000-4000-8000-00000000000c");
    await _eventAsync(connection, lane, 1, 10, ageSeconds: 3601);
    await _eventAsync(connection, lane, 2, 20, ageSeconds: 3600);
    await using var transaction = await InlinedFunctionCalls.BeginAsync(connection);
    // Rolled back with the transaction: PL/pgSQL is never inlined, and the answer is the same.
    await _executeAsync(connection, """
      CREATE OR REPLACE FUNCTION wh_arrived_unsettled(p_created_at TIMESTAMPTZ, p_unsettled_from TIMESTAMPTZ)
      RETURNS BOOLEAN AS $$ BEGIN RETURN p_created_at >= p_unsettled_from; END; $$ LANGUAGE plpgsql STABLE
      """);

    var settledMaxReceived = await _scalarAsync<long?>(connection,
      $"SELECT integrity_settled_max('{lane}', '{NOW}', {SETTLE_SECONDS})");
    var windowCount = await _scalarAsync<int>(connection,
      $"SELECT COALESCE(SUM(event_count), 0)::int FROM compute_type_digests_epoch_window('{lane}', ARRAY['{TYPE}']::text[], 0, 100, '{NOW}', {SETTLE_SECONDS})");
    var calls = await InlinedFunctionCalls.CountAsync(connection, transaction, "wh_arrived_unsettled");

    await Assert.That((settledMaxReceived, windowCount)).IsEqualTo(((long?)10L, 1)).Because("the answer does not depend on inlining");
    await Assert.That(calls["wh_arrived_unsettled"]).IsGreaterThan(0L)
      .Because("a rule the planner cannot inline is called once per row, and the count sees it");
    await Assert.That(await _planAsync(connection,
        $"SELECT * FROM compute_type_digests_epoch_window('{lane}', ARRAY['{TYPE}']::text[], 0, 100, '{NOW}', {SETTLE_SECONDS})"))
      .DoesNotContain("wh_arrived_unsettled(")
      .Because("EXPLAIN of the PL/pgSQL function, the check this replaced, cannot see the call even now that there is one");
  }

  private static readonly string[] _rule = ["wh_unsettled_from", "wh_arrived_unsettled"];
  private static readonly string[] _ruleCallers = ["integrity_settled_max", "compute_type_digests_epoch_window", "compute_type_digests_epoch"];

  [Test]
  public async Task UnsequencedReceivedDigests_UsesTheOneArrivalRule_WithDatabaseClockAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var lane = Guid.Parse("3195d000-0000-4000-8000-00000000000d");
    var oldId = _id(lane, 1);
    var freshId = _id(lane, 2);
    // NULL origin_commit_sequence (unsequenced received event): one 2h old, one 10s old, settle window 1h.
    await _executeAsync(connection, $"""
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      VALUES
        ('{oldId}', '{_id(lane, 0)}', '{_id(lane, 0)}', 'TestAggregate', '{TYPE}', 'null'::jsonb, 1,
         nextval('wh_commit_seq'), 0, NOW() - INTERVAL '2 hours', '{lane}', NULL),
        ('{freshId}', '{_id(lane, 0)}', '{_id(lane, 0)}', 'TestAggregate', '{TYPE}', 'null'::jsonb, 2,
         nextval('wh_commit_seq'), 0, NOW() - INTERVAL '10 seconds', '{lane}', NULL)
      """);

    var count = await _scalarAsync<int>(connection,
      $"SELECT COALESCE(SUM(event_count), 0)::int FROM wh_unsequenced_received_type_digests('{lane}', ARRAY['{TYPE}']::text[], INTERVAL '1 hour')");

    await Assert.That(count).IsEqualTo(1)
      .Because("only the settled unsequenced event counts when filtered by wh_arrived_unsettled(created_at, NOW() - p_settle)");
  }

  private static async Task<string> _planAsync(NpgsqlConnection connection, string sql) {
    await using var command = new NpgsqlCommand("EXPLAIN (VERBOSE, COSTS OFF) " + sql, connection);
    var lines = new List<string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      // The query identifier is a hash of the query's text, which differs by construction; the plan is the rest.
      if (!reader.GetString(0).TrimStart().StartsWith("Query Identifier:", StringComparison.Ordinal)) {
        lines.Add(reader.GetString(0));
      }
    }
    return string.Join("\n", lines);
  }

  private static Task _eventAsync(NpgsqlConnection connection, Guid lane, int n, long position, int ageSeconds, int flags = 0) =>
    _executeAsync(connection, $"""
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      VALUES ('{_id(lane, n)}', '{_id(lane, 0)}', '{_id(lane, 0)}', 'TestAggregate', '{TYPE}', 'null'::jsonb, {n},
              nextval('wh_commit_seq'), {flags}, '{NOW}'::timestamptz - make_interval(secs => {ageSeconds}), '{lane}', {position})
      """);

  // The row of the kind asked, in epoch 1 of the lane.
  private static Task _rowAsync(NpgsqlConnection connection, Guid lane, string kind, int n) => kind switch {
    "fresh event" => _eventAsync(connection, lane, n, 150, ageSeconds: 10),
    // EventFlags.Ephemeral (8): the fold leaves it out, and it still holds its epoch open.
    "fresh event the fold does not count" => _eventAsync(connection, lane, n, 150, ageSeconds: 10, flags: 8),
    "settled event" => _eventAsync(connection, lane, n, 150, ageSeconds: 7200),
    "carried history" => _executeAsync(connection, $"""
      INSERT INTO wh_digest_epoch_removed
        (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at, removed_from, removed_through)
      VALUES ('{lane}', '', '{TYPE}', 1, 7, 9, 1, '{NOW}', 150, 150)
      """),
    "placed event" => _executeAsync(connection, $"""
      INSERT INTO wh_verified_placements
        (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at)
      VALUES ('{_id(lane, n)}', '{lane}', '{_id(lane, 0)}', '', '{TYPE}', 1, 100, '{NOW}'::timestamptz - interval '2 hours', 'test', '{NOW}')
      """),
    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a kind of row"),
  };

  private static Guid _id(Guid lane, int n) => new($"{lane.ToString("D")[..24]}{n:x12}");

  private static Task<long> _closedThroughAsync(NpgsqlConnection connection, Guid lane) =>
    _scalarAsync<long>(connection, $"SELECT closed_through_epoch FROM wh_digest_epoch_frontiers WHERE origin_service_id = '{lane}'");

  private static async Task _executeAsync(NpgsqlConnection connection, string sql) {
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection connection, string sql) {
    await using var command = new NpgsqlCommand(sql, connection);
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
