// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The doorbell debounce's volume axis is calibrated to the traffic it meets (#2958): a flood toward one target
/// escalates to the ceiling window, so the target drains on its linger polls instead of being rung on every store,
/// while a lone ring, and the steady rate of the busiest target measured on a development fleet, stay at the floor and
/// ring in real time.
/// </summary>
/// <remarks>
/// <para>
/// Measured over 21.8 minutes on a development fleet: the busiest (instance, kind) target was rung 1,383 times, about
/// one ring a second (mean gap 944 ms); the median target about one ring every 7.7 seconds. The axis advanced its run
/// only on rings under 100 ms apart and escalated after five in a row, a rate of more than ten rings a second sustained
/// for half a second, so no target ever left the 50 ms floor and the debounce never backed anything off.
/// </para>
/// <para>
/// Calibrated: a ring under 200 ms after the previous one is rapid. Escalation then needs five rapid rings in a row,
/// at least five a second sustained for a second, five times the busiest steady rate measured; at that steady
/// rate of about one a second, five consecutive gaps under 200 ms occur about once in five thousand rings. A ring after
/// a calm gap resets the run, so a lone ring is rung at once.
/// </para>
/// <para>
/// Nothing here sleeps: each ring is presented with the gap it is to see by writing <c>last_attempt_at</c> in the
/// ring's own transaction (the harness of <c>NotifyDebounceEscalationSqlTests</c>).
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer#the-doorbell-backs-off-under-a-flood</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1112_TheDoorbellBacksOffUnderAMeasuredFlood.sql</code-under-test>
[Category("Shard1")]
[Category("Integration")]
public class NotifyDebounceCalibrationSqlTests : EFCoreTestBase {
  private const string KIND = "inbox";
  private const int WINDOW_SECONDS = 7;
  private const int CHURN_RUN = 5;
  private const int FLOOR_MS = 50;

  [Test]
  public async Task AFloodOfRingsAFifthOfASecondApartOrCloser_EscalatesToTheCeilingAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);
    var instance = await _registerLiveInstanceAsync(conn);

    await _ringAsync(conn, instance);
    for (var i = 0; i < CHURN_RUN; i++) {
      // About seven rings a second toward one target: a flood, seven times the busiest steady rate measured.
      await _ringAfterGapAsync(conn, instance, milliseconds: 150);
    }

    var state = await _readStateAsync(conn, instance);
    await Assert.That(state.RapidRun).IsGreaterThanOrEqualTo(CHURN_RUN);
    await Assert.That(state.EffectiveWindowMs).IsEqualTo(WINDOW_SECONDS * 1000)
      .Because("a flood must escalate, so the target drains on its linger polls instead of being rung on every store");
  }

  [Test]
  public async Task AFloodedTargetThatIsDraining_IsNotRungAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);
    var instance = await _registerLiveInstanceAsync(conn);
    await _ringAsync(conn, instance);
    for (var i = 0; i < CHURN_RUN; i++) {
      await _ringAfterGapAsync(conn, instance, milliseconds: 150);
    }
    var before = await _readStateAsync(conn, instance);

    // The target found work 3 s ago (its claim stamped the watermark) and is draining.
    await _ringAfterGapAsync(conn, instance, milliseconds: 150, watermarkAgoMs: 3_000);

    var after = await _readStateAsync(conn, instance);
    await Assert.That(after.SuppressedCount).IsEqualTo(before.SuppressedCount + 1)
      .Because("inside the ceiling window a draining target's ring is redundant: its linger polls find the work");
  }

  [Test]
  public async Task SteadyRingsAtTheBusiestMeasuredRate_StayAtTheFloorAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);
    var instance = await _registerLiveInstanceAsync(conn);

    await _ringAsync(conn, instance);
    for (var i = 0; i < CHURN_RUN * 2; i++) {
      // About one ring a second: the busiest target measured (mean gap 944 ms).
      await _ringAfterGapAsync(conn, instance, milliseconds: 944);
    }

    var state = await _readStateAsync(conn, instance);
    await Assert.That(state.RapidRun).IsEqualTo(0);
    await Assert.That(state.EffectiveWindowMs).IsEqualTo(FLOOR_MS)
      .Because("steady traffic is not a flood; every ring is rung in real time");
  }

  [Test]
  public async Task ALoneRingAfterAFlood_ResetsTheRun_AndIsRungAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);
    var instance = await _registerLiveInstanceAsync(conn);
    await _ringAsync(conn, instance);
    for (var i = 0; i < CHURN_RUN; i++) {
      await _ringAfterGapAsync(conn, instance, milliseconds: 150);
    }
    var before = await _readStateAsync(conn, instance);

    // A ring a second after the flood ended, toward a target that found work 3 s ago.
    await _ringAfterGapAsync(conn, instance, milliseconds: 1_000, watermarkAgoMs: 3_000);

    var after = await _readStateAsync(conn, instance);
    await Assert.That(after.RapidRun).IsEqualTo(0).Because("a calm gap ends the run");
    await Assert.That(after.EffectiveWindowMs).IsEqualTo(FLOOR_MS);
    await Assert.That(after.FiredCount).IsEqualTo(before.FiredCount + 1).Because("a lone ring is rung in real time");
  }

  [Test]
  public async Task TheRapidGapSetting_IsTheCalibratedValue_AndAnOperatorsOwnValueIsKeptAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);

    await Assert.That(await _settingAsync(conn, "notify_rapid_gap_ms")).IsEqualTo("200");
    await Assert.That(await _settingAsync(conn, "notify_churn_run")).IsEqualTo("5");
  }

  // --- helpers (the harness of NotifyDebounceEscalationSqlTests) ---

  private readonly record struct DebounceState(int RapidRun, int EffectiveWindowMs, long FiredCount, long SuppressedCount);

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext dbContext, CancellationToken cancellationToken) {
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync(cancellationToken);
    }
    return conn;
  }

  private static async Task<string?> _settingAsync(NpgsqlConnection conn, string key) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT setting_value FROM wh_settings WHERE setting_key = @key";
    cmd.Parameters.AddWithValue(nameof(key), key);
    return (string?)await cmd.ExecuteScalarAsync();
  }

  private static async Task<Guid> _registerLiveInstanceAsync(NpgsqlConnection conn) {
    var instance = Guid.NewGuid();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'test-svc', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)";
    cmd.Parameters.AddWithValue("id", instance);
    await cmd.ExecuteNonQueryAsync();
    return instance;
  }

  private static async Task _ringAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT _notify_debounced(@id, @kind, @kind, @window)";
    cmd.Parameters.AddWithValue("id", instance);
    cmd.Parameters.AddWithValue("kind", KIND);
    cmd.Parameters.AddWithValue("window", WINDOW_SECONDS);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Rings with a chosen gap since the last attempt, and, when asked, a found-work watermark that many milliseconds old,
  /// all in the ring's own transaction so they share its <c>NOW()</c>.
  /// </summary>
  private static async Task _ringAfterGapAsync(NpgsqlConnection conn, Guid instance, int milliseconds, int? watermarkAgoMs = null) {
    await using var tx = await conn.BeginTransactionAsync();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = @"
        UPDATE wh_service_instances SET last_heartbeat_at = NOW() WHERE instance_id = @id;
        UPDATE wh_notify_state
        SET last_attempt_at = NOW() - (@ms * INTERVAL '1 millisecond'),
            last_work_at = CASE WHEN @ago::int IS NULL THEN last_work_at ELSE NOW() - (@ago::int * INTERVAL '1 millisecond') END
        WHERE instance_id = @id AND payload_kind = @kind";
      cmd.Parameters.AddWithValue("id", instance);
      cmd.Parameters.AddWithValue("kind", KIND);
      cmd.Parameters.AddWithValue("ms", milliseconds);
      cmd.Parameters.Add(new NpgsqlParameter("ago", NpgsqlDbType.Integer) { Value = (object?)watermarkAgoMs ?? DBNull.Value });
      await cmd.ExecuteNonQueryAsync();
    }
    await _ringAsync(conn, instance);
    await tx.CommitAsync();
  }

  private static async Task<DebounceState> _readStateAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      SELECT rapid_run, effective_window_ms, fired_count, suppressed_count
      FROM wh_notify_state WHERE instance_id = @id AND payload_kind = @kind";
    cmd.Parameters.AddWithValue("id", instance);
    cmd.Parameters.AddWithValue("kind", KIND);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException("The debounce recorded no state for this target.");
    }
    return new DebounceState(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3));
  }
}
