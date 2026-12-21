// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3164: the integrity health findings the maintenance tick reads, and the same report for an operator who reads SQL,
/// against the real schema. Per audited origin: the discrepancies repair gave up on at or above the seal by state, the stop
/// the audit recorded while the seal has not passed it, and the facts recorded (the extension point); for the operator,
/// also where the seal stands against the origin's last checkpoint, the unverified lag, the held events, the streams the
/// seal holds, and whether the pair is healthy and why not, by the very rule the log uses. Bounded: one row per audited
/// origin, and one for the service's facts.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1420_IntegrityStatesItsHealth.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityHealthReportSqlTests : EFCoreTestBase {
  private const int MAX_ATTEMPTS = 6;
  private const string TYPE = "Shop.Orders.OrderPlaced";
  private static readonly DateTimeOffset _at = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task Findings_CountTheDiscrepanciesRepairGaveUpOn_AtOrAboveTheSeal_ByState_OfEachAuditedOriginAsync() {
    await using var conn = await _openAsync();
    var pinned = (Guid)TrackedGuid.New();
    var clean = (Guid)TrackedGuid.New();
    var unaudited = (Guid)TrackedGuid.New();
    await _auditAsync(conn, pinned, sealedThrough: 10, name: "orders");
    await _auditAsync(conn, clean, sealedThrough: 10, name: "");
    await _sealAsync(conn, unaudited, 0);
    await _ledgerAsync(conn, pinned, from: 30, until: 40, unhealable: true);
    await _ledgerAsync(conn, pinned, from: null, until: null, unhealable: true);   // compared over the whole history
    await _ledgerAsync(conn, pinned, from: 12, until: 20, exhausted: true);
    await _ledgerAsync(conn, pinned, from: 15, until: 25, attempts: MAX_ATTEMPTS);   // its budget spent
    await _ledgerAsync(conn, pinned, from: 2, until: 5, exhausted: true);            // below the seal
    await _ledgerAsync(conn, pinned, from: 11, until: 15);                           // repair still trying
    await _ledgerAsync(conn, unaudited, from: 1, until: 5, exhausted: true);

    var reading = await _coordinator().GetIntegrityHealthAsync(MAX_ATTEMPTS);

    await Assert.That(reading.Reported).IsTrue();
    await Assert.That(reading.Pairs.Select(p => p.OriginServiceId).ToList()).IsEquivalentTo([pinned, clean])
      .Because("an origin nothing audits has no pair to report");
    var pair = reading.Pairs.Single(p => p.OriginServiceId == pinned);
    await Assert.That((pair.OriginServiceName, pair.UnhealableBuckets, pair.ExhaustedBuckets)).IsEqualTo(("orders", 2L, 2L))
      .Because("only what repair gave up on at or above the seal pins it; unhealable wins over exhausted on one row");
    var healthy = reading.Pairs.Single(p => p.OriginServiceId == clean);
    await Assert.That((healthy.OriginServiceName, healthy.UnhealableBuckets, healthy.ExhaustedBuckets, healthy.StopReason))
      .IsEqualTo((clean.ToString(), 0L, 0L, (string?)null)).Because("an origin no checkpoint named is named by its id");
    await Assert.That(reading.ServiceFacts).IsEmpty();
  }

  /// <summary>
  /// #3245: the instance that has just taken the maintainer duty reports integrity health on its maintenance tick before its
  /// first origin-position fill. Its report must state the held counts the database holds (here three events held without
  /// the origin's position, two of them awaiting an operator), never "0 held", which reads as the opposite of the truth.
  /// </summary>
  [Test]
  public async Task AHealthReportOnANewMaintainer_BeforeItsFirstFillCycle_StatesTheHeldCountsTheDatabaseHoldsAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _auditAsync(conn, origin, sealedThrough: 10, name: "billing");
    var held = new[] { (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New() };
    foreach (var id in held) {
      await _executeAsync(conn, """
        INSERT INTO wh_unplaced_carried_events (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at, placed_position)
        VALUES (@e, @e, @o, '', @ty, @s, @at, @at, NULL)
        """, ("e", id), ("o", origin), ("ty", TYPE), ("s", (Guid)TrackedGuid.New()), ("at", _at));
    }
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      SELECT x, @o, @at, 3, @at FROM unnest(@ids) AS x
      """, ("o", origin), ("at", _at), ("ids", held.Take(2).ToArray()));
    var whizbang = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    // The previous maintainer's fill read the counts; the duty moved, and the new maintainer's own metrics have read nothing.
    var previous = new StreamIntegrityMetrics(whizbang);
    previous.UpdateUnfilledOriginPositions([(origin, 3L)]);
    previous.UpdateOriginPositionsAwaitingOperator([(origin, 2L)]);
    var newMaintainer = new StreamIntegrityMetrics(whizbang);

    newMaintainer.UpdateIntegrityHealth(await _coordinator().GetIntegrityHealthAsync(MAX_ATTEMPTS));
    var pair = newMaintainer.HealthReport().Pairs.Single(p => p.OriginServiceId == origin);

    await Assert.That(pair.UnplacedHeldEvents).IsEqualTo(3L)
      .Because("three events are held without the origin's position; a report before the first fill must not say none are");
    await Assert.That(pair.AwaitingOperator).IsEqualTo(2L)
      .Because("two of them were escalated to an operator and are still unsettled");
    await Assert.That(pair.Healthy).IsFalse().Because("held events awaiting an operator make the pair unhealthy from the first report");
  }

  [Test]
  public async Task Findings_StateAStopOnlyWhileTheSealHasNotPassedIt_TheLaterReplacingTheEarlierAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _auditAsync(conn, origin, sealedThrough: 10, name: "billing");
    var coordinator = _coordinator();

    await coordinator.IntegrityRecordSealStopAsync(origin, IntegritySealStops.SEALED_EPOCH, 10, 20, _at);
    await Assert.That((await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single().StopReason)
      .IsEqualTo(IntegritySealStops.SEALED_EPOCH);

    await coordinator.IntegrityRecordSealStopAsync(origin, IntegritySealStops.HELD_EVENTS, 15, 30, _at.AddMinutes(5));
    await Assert.That((await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single().StopReason)
      .IsEqualTo(IntegritySealStops.HELD_EVENTS).Because("one stop per origin: the later replaces the earlier");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_seal_stops WHERE origin_service_id = @o", ("o", origin)))
      .IsEqualTo(1L);

    await _executeAsync(conn, "UPDATE wh_integrity_seals SET sealed_through = 16 WHERE origin_service_id = @o", ("o", origin));
    await Assert.That((await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single().StopReason).IsNull()
      .Because("a seal that passed the stop says the stop no longer holds it");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_seal_stops WHERE origin_service_id = @o", ("o", origin)))
      .IsEqualTo(0L)
      .Because("#3209: once the seal advances past stop_from, the resolved stop row is pruned");
  }

  [Test]
  public async Task SealStops_ArePruned_WhenSealAdvancesPastStopFromAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _auditAsync(conn, origin, sealedThrough: 10, name: "billing");
    var coordinator = _coordinator();

    await coordinator.IntegrityRecordSealStopAsync(origin, IntegritySealStops.SEALED_EPOCH, 10, 20, _at);
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_seal_stops WHERE origin_service_id = @o", ("o", origin)))
      .IsEqualTo(1L);

    await coordinator.AdvanceIntegritySealAsync(origin, 11);

    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_seal_stops WHERE origin_service_id = @o", ("o", origin)))
      .IsEqualTo(0L)
      .Because("#3209: advancing the seal past stop_from prunes the resolved wh_integrity_seal_stops row");
  }

  [Test]
  public async Task Findings_CarryEveryFactRecorded_PerOriginAndForTheService_TheLaterReplacingTheEarlierAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _auditAsync(conn, origin, sealedThrough: 10, name: "inventory");
    var coordinator = _coordinator();

    await coordinator.IntegrityRecordHealthFactAsync(origin, "zz_later", 2, _at);
    await coordinator.IntegrityRecordHealthFactAsync(origin, "aa_first", 1, _at);
    await coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 3, _at);
    await coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 0, _at.AddHours(1));
    var reading = await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS);

    await Assert.That(reading.Pairs.Single().Facts.Select(f => (f.Name, f.Value)).ToList())
      .IsEquivalentTo([("aa_first", 1L), ("zz_later", 2L)]);
    await Assert.That(reading.Pairs.Single().Facts[0].Name).IsEqualTo("aa_first").Because("facts come in name order");
    await Assert.That(reading.ServiceFacts.Single()).IsEqualTo(new IntegrityHealthFact(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 0, _at.AddHours(1)))
      .Because("the later count replaces the earlier, and a zero is recorded: evidence that nothing needs attention");
  }

  [Test]
  public async Task Findings_ThatCannotBeRead_ThrowForTheTickToReportAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, "SELECT drop_all_overloads('wh_integrity_health_findings')");

    await Assert.That(async () => await _coordinator().GetIntegrityHealthAsync(MAX_ATTEMPTS)).Throws<PostgresException>()
      .Because("the maintenance tick logs what failed and withdraws the reading; a swallowed failure would read as healthy");
  }

  [Test]
  public async Task Report_StatesEachPairsSealLagAndFindings_AndWhyItIsNotHealthy_InTheReportsOwnOrderAsync() {
    await using var conn = await _openAsync();
    var pinned = (Guid)TrackedGuid.New();
    var epoch = (Guid)TrackedGuid.New();
    var healthy = (Guid)TrackedGuid.New();
    var awaiting = (Guid)TrackedGuid.New();
    await _auditAsync(conn, pinned, sealedThrough: 51, name: "orders", latest: 100);
    await _auditAsync(conn, epoch, sealedThrough: 1001, name: "billing", latest: 1500);
    await _auditAsync(conn, healthy, sealedThrough: 201, name: "catalog", latest: 200);
    await _auditAsync(conn, awaiting, sealedThrough: 11, name: "shipping");
    await _ledgerAsync(conn, pinned, from: 60, until: 70, exhausted: true);
    await _heldAsync(conn, pinned, 3);
    await _heldAsync(conn, epoch, 2);
    await _unsequencedAsync(conn, pinned, 7);
    await _awaitingOperatorAsync(conn, awaiting);
    var coordinator = _coordinator();
    await coordinator.IntegrityRecordSealStopAsync(epoch, IntegritySealStops.SEALED_EPOCH, 1001, 1101, _at);
    await coordinator.IntegrityRecordHealthFactAsync(Guid.Empty, IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 3, _at);

    var rows = await _reportAsync(conn, cap: 2);

    await Assert.That(rows.ConvertAll(r => r.Origin)).IsEquivalentTo([pinned, epoch, awaiting, healthy, Guid.Empty]);
    await Assert.That(rows.Take(3).All(r => !r.Healthy) && rows[3].Healthy && rows[4].Origin == Guid.Empty).IsTrue()
      .Because("the pairs that need attention come first, the healthy ones after, the service's own facts last");
    var p = rows.Single(r => r.Origin == pinned);
    await Assert.That((p.Name, p.Reason, p.SealedThrough, p.Latest, p.Unverified)).IsEqualTo(("orders", "pinned", (long?)51L, (long?)100L, (long?)50L))
      .Because("a seal of 51 verified up to 50 of the 100 the origin's last checkpoint announced");
    await Assert.That((p.Unhealable, p.Exhausted, p.Unplaced, p.Awaiting, p.Held, p.HeldCapped))
      .IsEqualTo((0L, 1L, (long?)7L, (long?)0L, (long?)2L, (bool?)true)).Because("the held streams are counted up to the cap");
    var e = rows.Single(r => r.Origin == epoch);
    await Assert.That((e.Reason, e.StopReason, e.Unverified)).IsEqualTo(("sealed_epoch", "sealed_epoch", (long?)500L));
    var a = rows.Single(r => r.Origin == awaiting);
    await Assert.That((a.Reason, a.Latest, a.Unverified, a.Awaiting, a.Unplaced)).IsEqualTo(("awaiting_operator", (long?)null, (long?)null, (long?)1L, (long?)1L))
      .Because("with no checkpoint announcing a latest, the lag is unknown, not zero");
    var h = rows.Single(r => r.Origin == healthy);
    await Assert.That((h.Reason, h.Unverified, h.Held, h.HeldCapped)).IsEqualTo(((string?)null, (long?)0L, (long?)0L, (bool?)false));
    var service = rows.Single(r => r.Origin == Guid.Empty);
    await Assert.That((service.Healthy, service.Reason, service.SealedThrough, service.Unplaced, service.Facts))
      .IsEqualTo((false, IntegrityHealthFacts.COVERAGE_GAP_STREAMS, (long?)null, (long?)null, "{\"coverage_gap_streams\": 3}"));
  }

  [Test]
  public async Task Report_ReasonAgreesWithTheLogsRule_ForEveryPairAsync() {
    await using var conn = await _openAsync();
    var origins = Enumerable.Range(0, 6).Select(_ => (Guid)TrackedGuid.New()).ToArray();
    foreach (var origin in origins) {
      await _auditAsync(conn, origin, sealedThrough: 10, name: "svc");
    }
    var coordinator = _coordinator();
    // Each origin carries every reason from its index on, so each reason is decided against all the lower-ranked ones.
    await _ledgerAsync(conn, origins[0], from: 12, until: 20, unhealable: true);
    await coordinator.IntegrityRecordSealStopAsync(origins[0], IntegritySealStops.HELD_EVENTS, 10, 20, _at);
    await coordinator.IntegrityRecordSealStopAsync(origins[1], IntegritySealStops.HELD_EVENTS, 10, 20, _at);
    await _awaitingOperatorAsync(conn, origins[0]);
    await _awaitingOperatorAsync(conn, origins[1]);
    await _awaitingOperatorAsync(conn, origins[2]);
    foreach (var origin in origins.Take(4)) {
      await coordinator.IntegrityRecordHealthFactAsync(origin, "b_fact", 1, _at);
      await coordinator.IntegrityRecordHealthFactAsync(origin, "a_fact", 0, _at);
    }
    await coordinator.IntegrityRecordHealthFactAsync(origins[4], "a_fact", 0, _at);

    var rows = await _reportAsync(conn, cap: 100);
    var findings = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.ToDictionary(p => p.OriginServiceId);

    foreach (var row in rows.Where(r => origins.Contains(r.Origin))) {
      var health = findings[row.Origin];
      var logs = new IntegrityPairReport(row.Origin, row.Name) {
        UnhealableBuckets = health.UnhealableBuckets,
        ExhaustedBuckets = health.ExhaustedBuckets,
        StopReason = health.StopReason,
        AwaitingOperator = row.Awaiting,
        Facts = health.Facts,
      };
      await Assert.That(row.Reason).IsEqualTo(logs.Reason)
        .Because($"the operator's report and the log judge a pair by one rule ({row.Origin})");
      await Assert.That(row.Healthy).IsEqualTo(logs.Healthy);
    }
    await Assert.That(rows.Where(r => origins.Contains(r.Origin)).Select(r => r.Reason).ToList())
      .IsEquivalentTo(["pinned", "held_events", "awaiting_operator", "b_fact", null, null]);
  }

  [Test]
  public async Task Report_WithNothingAudited_IsEmpty_AndReadsNoCoverageWalkAsync() {
    await using var conn = await _openAsync();

    var rows = await _reportAsync(conn, cap: 100);

    await Assert.That(rows).IsEmpty().Because("bounded by origins: nothing audited, nothing to say, and no walk of the store");
    await Assert.That((await _coordinator().GetIntegrityHealthAsync(MAX_ATTEMPTS)).Reported).IsTrue()
      .Because("an empty reading is a real one: nothing is unhealthy");
  }

  [Test]
  public async Task PinAge_IsRecordedWhenFirstSeen_KeptAcrossTicks_AndClearedWhenPinClearsAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _auditAsync(conn, origin, sealedThrough: 10, name: "orders");
    await _ledgerAsync(conn, origin, from: 12, until: 20, unhealable: true);
    var coordinator = _coordinator();

    // First reading records pinned_since.
    var first = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single();
    await Assert.That(first.PinnedSince.HasValue).IsTrue();
    await Assert.That(first.PinAgeSeconds.HasValue).IsTrue();
    var originalPinnedSince = first.PinnedSince!.Value;

    // Backdate pinned_since to simulate a pin standing for 25 hours; a subsequent read keeps it and reports age >= 25h.
    await _executeAsync(conn, "UPDATE wh_integrity_seal_stops SET pinned_since = NOW() - INTERVAL '25 hours' WHERE origin_service_id = @o",
      ("o", origin));
    var second = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single();
    await Assert.That(second.PinnedSince!.Value).IsLessThan(originalPinnedSince.AddMinutes(-1));
    await Assert.That(second.PinAgeSeconds!.Value).IsGreaterThanOrEqualTo(TimeSpan.FromHours(25).TotalSeconds - 60);

    // wh_integrity_health_report returns the same pinned_since and pin_age_seconds from wh_integrity_health_findings.
    await using (var reportCmd = conn.CreateCommand()) {
      reportCmd.CommandText = "SELECT pinned_since, pin_age_seconds FROM wh_integrity_health_report(@max, 100) WHERE origin_service_id = @o";
      reportCmd.Parameters.AddWithValue("max", MAX_ATTEMPTS);
      reportCmd.Parameters.AddWithValue("o", origin);
      await using var reader = await reportCmd.ExecuteReaderAsync();
      await Assert.That(await reader.ReadAsync()).IsTrue();
      await Assert.That(reader.GetFieldValue<DateTimeOffset>(0)).IsEqualTo(second.PinnedSince!.Value);
      await Assert.That(reader.GetDouble(1)).IsGreaterThanOrEqualTo(TimeSpan.FromHours(25).TotalSeconds - 60);
    }

    // Clear the pin (advance seal past window_until) -> pinned_since and pin_age_seconds clear and stop row is gone.
    await coordinator.AdvanceIntegritySealAsync(origin, 25);
    var third = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single();
    await Assert.That(third.PinnedSince).IsNull();
    await Assert.That(third.PinAgeSeconds).IsNull();
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_seal_stops WHERE origin_service_id = @o", ("o", origin)))
      .IsEqualTo(0L);
  }

  /// <summary>
  /// #3220 item 7: 1481 recorded pinned_since when the first health reading saw the pin, which on an upgraded database is
  /// the upgrade. The next reading takes it back to when repair gave up on the discrepancy.
  /// </summary>
  [Test]
  public async Task PinAge_RecordedAtTheUpgrade_IsTakenBackToWhenRepairGaveUpAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _auditAsync(conn, origin, sealedThrough: 10, name: "orders");
    await _ledgerAsync(conn, origin, from: 12, until: 20, unhealable: true);
    await _ledgerAsync(conn, origin, from: 22, until: 30, exhausted: true);
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET unhealable_at = @at - INTERVAL '3 days', exhausted_at = @at - INTERVAL '2 days' WHERE origin_service_id = @o",
      ("o", origin), ("at", _at));
    // As 1481 left it on an upgraded database: the pin recorded at the upgrade.
    await _executeAsync(conn, "INSERT INTO wh_integrity_seal_stops (origin_service_id, pinned_since) VALUES (@o, @at)",
      ("o", origin), ("at", _at));

    var reading = (await _coordinator().GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single();

    await Assert.That(reading.PinnedSince).IsEqualTo(_at.AddDays(-3))
      .Because("the pin has stood since repair gave up on the earlier of its two discrepancies, not since the upgrade");
  }

  [Test]
  public async Task SealStops_PrunesStopOnly_KeepingPinnedSince_WhilePinStandsAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _auditAsync(conn, origin, sealedThrough: 10, name: "orders");
    await _ledgerAsync(conn, origin, from: 20, until: 30, exhausted: true);
    var coordinator = _coordinator();

    await coordinator.IntegrityRecordSealStopAsync(origin, IntegritySealStops.SEALED_EPOCH, 10, 15, _at);
    var initial = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single();
    await Assert.That(initial.StopReason).IsEqualTo(IntegritySealStops.SEALED_EPOCH);
    await Assert.That(initial.PinnedSince.HasValue).IsTrue();

    // Advance seal past the stop (15), still below the pin (20..30): stop clears, pinned_since remains intact.
    await coordinator.AdvanceIntegritySealAsync(origin, 16);
    var afterStopCleared = (await coordinator.GetIntegrityHealthAsync(MAX_ATTEMPTS)).Pairs.Single();
    await Assert.That(afterStopCleared.StopReason).IsNull();
    await Assert.That(afterStopCleared.PinnedSince).IsEqualTo(initial.PinnedSince);
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_integrity_seal_stops WHERE origin_service_id = @o AND reason IS NULL AND pinned_since IS NOT NULL", ("o", origin)))
      .IsEqualTo(1L);
  }

  // ===== helpers =====

  private sealed record ReportRow(
    Guid Origin, string Name, bool Healthy, string? Reason, long? SealedThrough, long? Latest, long? Unverified, long Unhealable,
    long Exhausted, string? StopReason, long? Unplaced, long? Awaiting, long? Held, bool? HeldCapped, string Facts);

  private static async Task<List<ReportRow>> _reportAsync(NpgsqlConnection conn, int cap) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_service_id, origin_service_name, healthy, reason, sealed_through, latest_commit_sequence, " +
      "unverified_sequences, unhealable_buckets, exhausted_buckets, stop_reason, unplaced_held_events, awaiting_operator, " +
      "streams_held, streams_held_capped, facts::text FROM wh_integrity_health_report(@max, @cap)";
    cmd.Parameters.AddWithValue("max", MAX_ATTEMPTS);
    cmd.Parameters.AddWithValue(nameof(cap), cap);
    var rows = new List<ReportRow>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(new ReportRow(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2), _null<string>(reader, 3),
        _nullLong(reader, 4), _nullLong(reader, 5), _nullLong(reader, 6), reader.GetInt64(7), reader.GetInt64(8),
        _null<string>(reader, 9), _nullLong(reader, 10), _nullLong(reader, 11), _nullLong(reader, 12),
        reader.IsDBNull(13) ? null : reader.GetBoolean(13), reader.GetString(14)));
    }
    return rows;
  }

  private static T? _null<T>(NpgsqlDataReader reader, int i) where T : class => reader.IsDBNull(i) ? null : reader.GetFieldValue<T>(i);

  private static long? _nullLong(NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, new StreamIntegrityMetrics(whizbangMetrics)));
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static Task _sealAsync(NpgsqlConnection conn, Guid origin, long sealedThrough) =>
    _executeAsync(conn, "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, @t, NOW())",
      ("o", origin), ("t", sealedThrough));

  private static async Task _auditAsync(NpgsqlConnection conn, Guid origin, long sealedThrough, string name, long? latest = null) {
    await _sealAsync(conn, origin, sealedThrough);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at, last_commit_sequence)
      VALUES (@o, @n, 'origin.requests', NOW(), @l)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("n", name);
    cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Bigint) { Value = (object?)latest ?? DBNull.Value });
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _ledgerAsync(NpgsqlConnection conn, Guid origin, long? from, long? until,
      bool exhausted = false, bool unhealable = false, int attempts = 0) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo,
                                       local_hi, repair_attempts, window_from, window_until, exhausted_at, unhealable_at)
      VALUES (@o, 'tenant-a', @ty, @s, 1, 1, 0, 0, @a, @f, @u,
              CASE WHEN @ex THEN NOW() END, CASE WHEN @un THEN NOW() END)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("ty", TYPE);
    cmd.Parameters.AddWithValue("s", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("a", attempts);
    cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Bigint) { Value = (object?)from ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("u", NpgsqlDbType.Bigint) { Value = (object?)until ?? DBNull.Value });
    cmd.Parameters.AddWithValue("ex", exhausted);
    cmd.Parameters.AddWithValue("un", unhealable);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _heldAsync(NpgsqlConnection conn, Guid origin, int streams) {
    for (var i = 0; i < streams; i++) {
      await _executeAsync(conn, """
        INSERT INTO wh_integrity_cuts_awaiting_seal (stream_id, task, since, refusals, origin_service_id, held_through)
        VALUES (@s, 'archive', NOW(), 1, @o, 5)
        """, ("s", (Guid)TrackedGuid.New()), ("o", origin));
    }
  }

  // Events held without the origin's position, as the maintained totals hold them (452).
  private static Task _unsequencedAsync(NpgsqlConnection conn, Guid origin, long events) =>
    _executeAsync(conn, """
      INSERT INTO wh_unsequenced_digest_totals (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
      VALUES (@o, 'tenant-a', 'Shop.Orders.OrderPlaced', 1, 2, @n)
      """, ("o", origin), ("n", events));

  // One event a cut carried without a position, which the origin kept answering unknown and was escalated (1210).
  private static async Task _awaitingOperatorAsync(NpgsqlConnection conn, Guid origin) {
    var eventId = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_unplaced_carried_events (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at)
      VALUES (@e, @e, @o, 'tenant-a', 'Shop.Orders.OrderPlaced', @s, NOW(), NOW())
      """, ("e", eventId), ("o", origin), ("s", (Guid)TrackedGuid.New()));
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, escalated_at) VALUES (@e, @o, NOW())
      """, ("e", eventId), ("o", origin));
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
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
