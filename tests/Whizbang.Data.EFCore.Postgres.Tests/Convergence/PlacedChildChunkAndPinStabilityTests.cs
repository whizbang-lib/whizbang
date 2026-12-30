// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3200: placed composite children (<c>wh_placed_child_origin_ids</c>) must fold equal under their origin's id at
/// every comparison level (window, epoch, chunk/stream, cut prefix), never be marked unhealable for placed children, and
/// seal cleanly. And a given-up ledger row that is temporarily re-armed (<c>given_up_rearms &gt; 0</c>) must remain
/// visible in <c>wh_integrity_seal_pins</c> and <c>wh_integrity_health_findings</c> without flickering until healed.
/// </summary>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class PlacedChildChunkAndPinStabilityTests : EFCoreTestBase {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext ctx) =>
    new(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  [Test]
  public async Task LegacyChildrenPlacedAboveTheSeal_BesideAMismatch_NeverMarkedUnhealable_ThroughRearmWindow_AndSealsAsync() {
    await using var pair = await ConvergenceScenarios.LegacyChildrenPlacedAboveTheSealBesideAMismatchAsync(
      ConnectionString, DbContextOptions);
    var h = pair.Harness;

    // Identify the already-placed composite stream before running any cycle: it holds only placed composite children.
    var placedStream = await TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(DISTINCT stream_id) FROM wh_placed_child_origin_ids");
    await Assert.That(placedStream).IsEqualTo(1L);
    Guid placedStreamId;
    await using (var conn = await IntegrityServiceNode.OpenAsync(h.Consumer)) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT DISTINCT stream_id FROM wh_placed_child_origin_ids";
      placedStreamId = (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    var log = new List<string>();
    // Run enough cycles + time advances to cover the duplicate's #2818 exclusion (3 days) AND re-arm window (~2 hours).
    for (var cycle = 1; cycle <= 16; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      var sealNow = await h.SealAsync();
      log.Add($"cycle {cycle}: seal={sealNow}");
      var unhealableForPlaced = await TwoServiceHarness.CountAsync(h.Consumer, """
        SELECT count(*) FROM wh_integrity_ledger
        WHERE stream_id = @s AND (unhealable_at IS NOT NULL OR exhausted_at IS NOT NULL OR lost_reason IS NOT NULL)
        """, ("s", placedStreamId));
      await Assert.That(unhealableForPlaced).IsEqualTo(0L)
        .Because($"cycle {cycle}: a stream whose only difference is placed composite children must never be marked unhealable or identity_unresolved (#3200)");
      if (cycle is 2 or 3) {
        pair.Clock.Advance(TimeSpan.FromHours(3));
      } else {
        pair.Clock.Advance(TimeSpan.FromDays(1));
      }
      var census = await ConvergenceCensus.TakeAsync(pair);
      if (census.Seal >= census.SealableHead && census.Blockers.Count == 0) {
        break;
      }
    }

    var finalCensus = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(finalCensus.Seal).IsGreaterThanOrEqualTo(finalCensus.SealableHead)
      .Because($"seal must advance past the placed composite children to head {finalCensus.SealableHead} (at {finalCensus.Seal})\n{string.Join("\n", log)}");
    await Assert.That(finalCensus.BelowSeal).IsEmpty();
  }

  [Test]
  public async Task ComputeStreamDigestsForChunk_AndCountingArchived_FoldPlacedCompositeChildrenUnderOriginIdsAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    var origin = (Guid)TrackedGuid.New();
    var liveStream = (Guid)TrackedGuid.New();
    var archivedStream = (Guid)TrackedGuid.New();
    const string EVENT_TYPE = "Contracts.LegacyPlacedChildTest";

    var liveLegacyId = (Guid)TrackedGuid.New();
    var liveOriginId = (Guid)TrackedGuid.New();
    var archivedLegacyId = (Guid)TrackedGuid.New();
    var archivedOriginId = (Guid)TrackedGuid.New();

    // Seed live placed child under its legacy id in wh_event_store + wh_placed_child_origin_ids.
    await _insertStoredAsync(conn, origin, liveStream, liveLegacyId, EVENT_TYPE, originSeq: 12);
    await _insertPlacedOriginIdAsync(conn, origin, liveStream, EVENT_TYPE, liveLegacyId, liveOriginId, originSeq: 12);

    // Seed archived placed child under its legacy id in wh_event_archive + wh_placed_child_origin_ids (removed from wh_event_store).
    await _insertArchivedAsync(conn, origin, archivedStream, archivedLegacyId, EVENT_TYPE, originSeq: 15);
    await _insertPlacedOriginIdAsync(conn, origin, archivedStream, EVENT_TYPE, archivedLegacyId, archivedOriginId, originSeq: 15);

    var (Lo, Hi) = await _digestOfAsync(conn, liveOriginId);
    var expectedArchived = await _digestOfAsync(conn, archivedOriginId);

    var chunk = await coordinator.ComputeStreamDigestsForChunkAsync(
      origin, [liveStream], sinceSequence: 10, untilSequence: 20, TimeSpan.Zero);
    await Assert.That(chunk).IsNotNull();
    var liveDigest = chunk!.Single(d => d.StreamId == liveStream);
    await Assert.That((liveDigest.DigestLo, liveDigest.DigestHi, liveDigest.EventCount))
      .IsEqualTo((Lo, Hi, 1))
      .Because("windowed chunk stream fold must apply wh_placed_child_origin_ids so placed children fold under origin_event_id (#3200)");

    var archivedChunk = await coordinator.ComputeStreamDigestsForChunkCountingArchivedAsync(
      origin, [liveStream, archivedStream], sinceSequence: 10, untilSequence: 20, TimeSpan.Zero);
    await Assert.That(archivedChunk).IsNotNull();
    var aLive = archivedChunk!.Digests.Single(d => d.StreamId == liveStream);
    var aArch = archivedChunk.Digests.Single(d => d.StreamId == archivedStream);
    await Assert.That((aLive.DigestLo, aLive.DigestHi, aLive.EventCount)).IsEqualTo((Lo, Hi, 1));
    await Assert.That((aArch.DigestLo, aArch.DigestHi, aArch.EventCount)).IsEqualTo((expectedArchived.Lo, expectedArchived.Hi, 1))
      .Because("archived-counting chunk fold must also fold placed composite children (live and archived) under origin_event_id (#3200)");

    // Also verify whole-history chunk fold with a carried legacy child in wh_stream_digests + cut-prefix fold.
    var carriedStream = (Guid)TrackedGuid.New();
    var carriedLegacyId = (Guid)TrackedGuid.New();
    var carriedOriginId = (Guid)TrackedGuid.New();
    var carriedLegacy = await _digestOfAsync(conn, carriedLegacyId);
    var expectedCarried = await _digestOfAsync(conn, carriedOriginId);
    await _executeAsync(conn, """
      INSERT INTO wh_stream_digests
        (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count,
         carried_lo, carried_hi, carried_count, carried_at, updated_at)
      VALUES (@o, 'tenant-a', @ty, @s, @lo, @hi, 1, @lo, @hi, 1, @ts, @ts)
      """, ("o", origin), ("ty", EVENT_TYPE), ("s", carriedStream),
      ("lo", carriedLegacy.Lo), ("hi", carriedLegacy.Hi), ("ts", _t0 - TimeSpan.FromHours(2)));
    await _insertPlacedOriginIdAsync(conn, origin, carriedStream, EVENT_TYPE, carriedLegacyId, carriedOriginId, originSeq: 18);

    var whole = await coordinator.ComputeStreamDigestsForChunkAsync(
      origin, [liveStream, carriedStream], sinceSequence: null, untilSequence: null, TimeSpan.Zero);
    await Assert.That(whole).IsNotNull();
    var wCarried = whole!.Single(d => d.StreamId == carriedStream);
    await Assert.That((wCarried.DigestLo, wCarried.DigestHi, wCarried.EventCount))
      .IsEqualTo((expectedCarried.Lo, expectedCarried.Hi, 1))
      .Because("whole-history chunk fold must also fold carried placed children under origin_event_id (#3200)");

    var cutPrefix = await coordinator.ComputeCutPrefixDigestsAsync(
      origin, [new StreamCutFloor(liveStream, 999, 100)], sinceSequence: 10, untilSequence: 20, TimeSpan.Zero);
    await Assert.That(cutPrefix).IsNotNull();
    var cutPlaced = cutPrefix!.Placed.Single(d => d.StreamId == liveStream);
    await Assert.That((cutPlaced.DigestLo, cutPlaced.DigestHi, cutPlaced.EventCount))
      .IsEqualTo((Lo, Hi, 1))
      .Because("cut-prefix fold must fold placed children under origin_event_id so leaving out cut prefixes cancels cleanly (#3200)");
  }

  [Test]
  public async Task SealPins_AndHealthFindings_DoNotFlicker_WhenAGivenUpRowIsReArmedAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    const string EVENT_TYPE = "Contracts.PinFlickerTest";
    const int MAX_ATTEMPTS = 6;

    await _executeAsync(conn, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at)
      VALUES (@o, 10, @now)
      """, ("o", origin), ("now", _t0));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at, last_commit_sequence)
      VALUES (@o, 'orders-origin', 'origin.requests', @now, 100)
      """, ("o", origin), ("now", _t0));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_ledger
        (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
         repair_attempts, first_seen_at, last_reported_at, window_from, window_until, unhealable_at)
      VALUES (@o, 'tenant-a', @ty, @s, 1, 2, 0, 0, 0, @seen, @seen, 20, 30, @seen)
      """, ("o", origin), ("ty", EVENT_TYPE), ("s", stream), ("seen", _t0 - TimeSpan.FromHours(5)));

    // Before re-arm: 1 pin in wh_integrity_seal_pins and pinned/unhealthy in health findings/report.
    await Assert.That(await _pinCountAsync(conn, origin, MAX_ATTEMPTS)).IsEqualTo(1L);
    var beforeHealth = await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS);
    var beforePair = beforeHealth.Pairs.Single(p => p.OriginServiceId == origin);
    await Assert.That(beforePair.UnhealableBuckets + beforePair.ExhaustedBuckets).IsGreaterThan(0L);

    // Re-arm the given-up row after 5 hours: unhealable_at becomes NULL, repair_attempts = 0, given_up_rearms = 1.
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync(
      [origin], _t0 - TimeSpan.FromMinutes(1), _t0, 10,
      new IntegrityGivenUpRearm(MAX_ATTEMPTS, TimeSpan.FromHours(2), TimeSpan.FromHours(24)));

    var rearms = await _scalarAsync<int>(conn,
      "SELECT given_up_rearms FROM wh_integrity_ledger WHERE origin_service_id = @o AND stream_id = @s",
      ("o", origin), ("s", stream));
    await Assert.That(rearms).IsEqualTo(1);

    await Assert.That(await _pinCountAsync(conn, origin, MAX_ATTEMPTS)).IsEqualTo(1L)
      .Because("re-arming a given-up row must not drop it from wh_integrity_seal_pins while it remains unhealed (#3200)");
    var duringRearmHealth = await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS);
    var pairHealth = duringRearmHealth.Pairs.Single(p => p.OriginServiceId == origin);
    await Assert.That(pairHealth.UnhealableBuckets + pairHealth.ExhaustedBuckets).IsGreaterThan(0L)
      .Because("the health findings must continue reporting the pin while the re-armed discrepancy has not healed (#3200)");
    var (reportHealthy, reportReason) = await _reportStateAsync(conn, MAX_ATTEMPTS, origin);
    await Assert.That(reportHealthy).IsFalse()
      .Because("the health report must continue reporting the pair as unhealthy while the re-armed discrepancy has not healed (#3200)");
    await Assert.That(reportReason).IsEqualTo("pinned");
  }

  /// <summary>
  /// #3220 item 7: a pin's age is measured from when repair gave up on the discrepancy (its <c>unhealable_at</c> or
  /// <c>exhausted_at</c>), not from the first health reading after an upgrade, which read every long-standing pin as age 0
  /// for the whole <c>DegradedAfter</c> threshold. Re-arming the given-up row clears <c>unhealable_at</c>, and the pin's age
  /// must not restart with it.
  /// </summary>
  [Test]
  public async Task PinnedSince_IsWhenRepairGaveUp_NotTheFirstReading_AndSurvivesARearmAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    const int MAX_ATTEMPTS = 6;
    var gaveUp = _t0 - TimeSpan.FromHours(5);
    await _executeAsync(conn, "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, 10, @now)",
      ("o", origin), ("now", _t0));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at, last_commit_sequence)
      VALUES (@o, 'orders-origin', 'origin.requests', @now, 100)
      """, ("o", origin), ("now", _t0));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_ledger
        (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
         repair_attempts, first_seen_at, last_reported_at, window_from, window_until, unhealable_at)
      VALUES (@o, 'tenant-a', 'Contracts.PinAgeTest', @s, 1, 2, 0, 0, 0, @seen, @seen, 20, 30, @seen)
      """, ("o", origin), ("s", stream), ("seen", gaveUp));

    var first = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single(p => p.OriginServiceId == origin);

    await Assert.That(first.PinnedSince).IsEqualTo(gaveUp)
      .Because("the pin has stood since repair gave up on the discrepancy, whenever the report first read it");

    _ = await coordinator.IntegrityClaimLedgerRecheckAsync(
      [origin], _t0 - TimeSpan.FromMinutes(1), _t0, 10,
      new IntegrityGivenUpRearm(MAX_ATTEMPTS, TimeSpan.FromHours(2), TimeSpan.FromHours(24)));
    await Assert.That(await _scalarAsync<int>(conn,
      "SELECT given_up_rearms FROM wh_integrity_ledger WHERE origin_service_id = @o", ("o", origin))).IsEqualTo(1)
      .Because("precondition: the given-up row was re-armed, which clears its unhealable_at");
    var rearmed = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single(p => p.OriginServiceId == origin);

    await Assert.That(rearmed.PinnedSince).IsEqualTo(gaveUp)
      .Because("a re-armed row still pins its origin, and its age keeps counting from when repair first gave up");
  }

  private static async Task<(bool Healthy, string? Reason)> _reportStateAsync(NpgsqlConnection conn, int maxAttempts, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT healthy, reason FROM wh_integrity_health_report(@m, 100) WHERE origin_service_id = @o";
    cmd.Parameters.AddWithValue("m", maxAttempts);
    cmd.Parameters.AddWithValue("o", origin);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1));
  }

  private static async Task<(long Lo, long Hi)> _digestOfAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT _wh_digest_lane(@id, 0), _wh_digest_lane(@id, 1)";
    cmd.Parameters.AddWithValue("id", eventId);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task _insertStoredAsync(NpgsqlConnection conn, Guid origin, Guid stream, Guid eventId, string type, long originSeq) {
    await _executeAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence, origin_stream_version)
      VALUES (@e, @s, @s, 'TestAgg', @ty, '{"t":"tenant-a"}'::jsonb, @oseq,
              nextval('wh_commit_seq'), 0, @ts, @o, @oseq, @oseq)
      """, ("e", eventId), ("s", stream), ("ty", type), ("o", origin), ("oseq", originSeq), ("ts", _t0 - TimeSpan.FromHours(2)));
    await _executeAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@e, '{}'::jsonb, '{}'::jsonb)", ("e", eventId));
  }

  private static Task _insertArchivedAsync(NpgsqlConnection conn, Guid origin, Guid stream, Guid eventId, string type, long originSeq) =>
    _executeAsync(conn, """
      INSERT INTO wh_event_archive
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, archived_at, origin_service_id, origin_commit_sequence)
      VALUES (@e, @s, @s, 'TestAgg', @ty, '{"t":"tenant-a"}'::jsonb, @oseq,
              nextval('wh_commit_seq'), 0, @ts, @ts, @o, @oseq)
      """, ("e", eventId), ("s", stream), ("ty", type), ("o", origin), ("oseq", originSeq), ("ts", _t0 - TimeSpan.FromHours(2)));

  private static Task _insertPlacedOriginIdAsync(
      NpgsqlConnection conn, Guid origin, Guid stream, string type, Guid eventId, Guid originEventId, long originSeq) =>
    _executeAsync(conn, """
      INSERT INTO wh_placed_child_origin_ids
        (event_id, origin_service_id, origin_event_id, origin_commit_sequence, scope_tenant, event_type, stream_id, recorded_at)
      VALUES (@e, @o, @oe, @oseq, 'tenant-a', @ty, @s, @ts)
      """, ("e", eventId), ("o", origin), ("oe", originEventId), ("oseq", originSeq), ("ty", type), ("s", stream), ("ts", _t0 - TimeSpan.FromHours(2)));

  private static Task<long> _pinCountAsync(NpgsqlConnection conn, Guid origin, int maxAttempts) =>
    _scalarAsync<long>(conn,
      "SELECT count(*) FROM wh_integrity_seal_pins(@max, 100) WHERE pin_origin_service_id = @o",
      ("max", maxAttempts), ("o", origin));

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
