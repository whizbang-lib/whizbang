// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3410: the Dapper coordinator's take-up of a schedule occurrence, which the outbox drain calls before it first
/// delivers an occurrence its instance was leased at the fire. Taken up, the occurrence is in flight and a cancel of its
/// schedule leaves it to finish; canceled first, the take-up is refused and the drain delivers nothing.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperOccurrenceTakeUpTests : PostgresTestBase {
  private const short CANCEL = 3;

  [Test]
  public async Task TakeUp_OfAJustFiredOccurrence_MarksIt_AndACancelThenLeavesItToFinishAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var instance = await _registerAsync(conn);
    var (schedule, occurrence) = await _fireAsync(conn, instance);
    IWorkCoordinator coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

    var taken = await coordinator.TakeUpOccurrenceAsync(occurrence, instance);
    var canceled = await conn.ExecuteScalarAsync<bool>("SELECT o_updated FROM wh_transition_schedule(@schedule, @cancel, NULL)", new { schedule, cancel = CANCEL });

    await Assert.That(taken).IsTrue();
    await Assert.That(canceled).IsTrue();
    await Assert.That(await conn.ExecuteScalarAsync<int>("SELECT status & 8 FROM wh_outbox WHERE message_id = @occurrence", new { occurrence }))
      .IsEqualTo((int)MessageProcessingStatus.DeliveryStarted);
    await Assert.That(await _runStatusAsync(conn, occurrence)).IsEqualTo((short)ScheduleRunStatus.Fired)
      .Because("the drain took it up: it is in flight and finishes");
  }

  [Test]
  public async Task TakeUp_OfAnOccurrenceItsScheduleCanceled_AnswersFalseAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var instance = await _registerAsync(conn);
    var another = await _registerAsync(conn);
    var (schedule, occurrence) = await _fireAsync(conn, instance);
    var (_, others) = await _fireAsync(conn, instance);
    // Through the coordinator's gate, as a host that bounds its database calls runs it.
    using var gate = new WorkCoordinatorGate(maxConcurrent: 1,
      logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkCoordinatorGate>.Instance);
    IWorkCoordinator coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default },
      Microsoft.Extensions.Logging.Abstractions.NullLogger<DapperWorkCoordinator>.Instance, gate: gate);

    await Assert.That(await conn.ExecuteScalarAsync<bool>("SELECT o_updated FROM wh_transition_schedule(@schedule, @cancel, NULL)", new { schedule, cancel = CANCEL }))
      .IsTrue();

    await Assert.That(await coordinator.TakeUpOccurrenceAsync(occurrence, instance)).IsFalse()
      .Because("the cancel removed the just-fired occurrence: the drain that fetched it is told not to deliver it");
    await Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_outbox WHERE message_id = @occurrence", new { occurrence })).IsEqualTo(0L);
    await Assert.That(await _runStatusAsync(conn, occurrence)).IsEqualTo((short)ScheduleRunStatus.Canceled);
    await Assert.That(await coordinator.TakeUpOccurrenceAsync(others, another)).IsFalse().Because("another instance holds that one");
    await Assert.That(await conn.ExecuteScalarAsync<int>("SELECT status & 8 FROM wh_outbox WHERE message_id = @others", new { others })).IsEqualTo(0);
  }

  private static async Task<Guid> _registerAsync(NpgsqlConnection conn) {
    var instance = Guid.CreateVersion7();
    await conn.ExecuteAsync("""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@instance, 'TakeUpSvc', 'host', 1, NOW(), NOW(), '{}'::jsonb)
      """, new { instance });
    return instance;
  }

  // Creates an hourly schedule, makes it due on the database's clock and fires it: its occurrence is in the outbox,
  // leased to the instance for five minutes.
  private static async Task<(Guid Schedule, Guid Occurrence)> _fireAsync(NpgsqlConnection conn, Guid instance) {
    var schedule = Guid.CreateVersion7();
    await conn.ExecuteAsync("""
      SELECT o_schedule_id FROM wh_create_schedule(
        p_schedule_id => @schedule, p_schedule_key => @key, p_stream_id => gen_random_uuid(), p_partition_number => 0,
        p_recurrence_kind => 1::smallint, p_interval_ms => 3600000::bigint, p_cron => NULL, p_timezone => NULL,
        p_start_at => NULL, p_until_at => NULL, p_max_occurrences => NULL, p_misfire_policy => 0::smallint,
        p_delivery_guarantee => 0::smallint, p_event_type => 'DapperTakeUpTick', p_event_data => '{"v":1}'::jsonb,
        p_scope => NULL::jsonb, p_catch_up_lookback_ms => NULL::bigint, p_authority_principal_id => gen_random_uuid(),
        p_authority_claims => NULL::jsonb);
      UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @schedule;
      """, new { schedule, key = "dapper-take-up-" + schedule.ToString("N") });
    var occurrence = await conn.ExecuteScalarAsync<Guid>(
      "SELECT c.o_occurrence_id FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000) c WHERE c.o_schedule_id = @schedule",
      new { schedule, instance });
    return (schedule, occurrence);
  }

  private static Task<short> _runStatusAsync(NpgsqlConnection conn, Guid occurrence) =>
    conn.ExecuteScalarAsync<short>("SELECT status FROM wh_schedule_runs WHERE occurrence_id = @occurrence", new { occurrence });
}
