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
/// #3406: the Dapper coordinator's completion carries the outcome of each schedule occurrence among the rows, and its
/// failure report carries the stack trace and the attempt's duration, so the run history row written when the schedule
/// fired says what became of the occurrence. The overload that names no outcome completes as before.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperOccurrenceOutcomeTests : PostgresTestBase {
  [Test]
  public async Task TheCoordinator_RecordsTheOutcomeOfACompletedOccurrence_AndTheFailureOfAnotherAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    await conn.ExecuteAsync("""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@instance, 'OutcomeSvc', 'host', 1, NOW(), NOW(), '{}'::jsonb)
      """, new { instance });
    var succeeded = await _fireAsync(conn, instance);
    var failed = await _fireAsync(conn, instance);
    var plain = await _fireAsync(conn, instance);
    IWorkCoordinator coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

    var completed = await coordinator.CompleteOutboxPublishedAsync([succeeded], epochs: null, sentWithoutPosition: null,
      [new OccurrenceOutcome(succeeded, ScheduleRunStatus.Succeeded, 41, instance, Note: null)], debugMode: false);
    await coordinator.ReportFailuresAsync(WorkCategory.Outbox, [new MessageFailure {
      MessageId = failed, CompletedStatus = MessageProcessingStatus.Stored, Error = "it threw", StackTrace = "   at Sample.RunAsync()", DurationMilliseconds = 8,
    }]);
    var plainCompleted = await coordinator.CompleteOutboxPublishedAsync([plain], epochs: null, sentWithoutPosition: null, debugMode: false);

    await Assert.That(completed).IsEqualTo(1);
    await Assert.That(plainCompleted).IsEqualTo(1);
    await Assert.That(await _runAsync(conn, succeeded)).IsEqualTo($"4|41|{instance}||");
    await Assert.That(await _runAsync(conn, failed)).IsEqualTo($"1|8|{instance}|it threw|   at Sample.RunAsync()");
    await Assert.That(await _runAsync(conn, plain)).IsEqualTo($"0||{instance}||").Because("a completion that names no outcome reads no run row");
  }

  // Creates an hourly schedule, makes it due on the database's clock and fires it: its occurrence is in the outbox.
  private static async Task<Guid> _fireAsync(NpgsqlConnection conn, Guid instance) {
    var schedule = Guid.CreateVersion7();
    await conn.ExecuteAsync("""
      SELECT o_schedule_id FROM wh_create_schedule(
        p_schedule_id => @schedule, p_schedule_key => @key, p_stream_id => gen_random_uuid(), p_partition_number => 0,
        p_recurrence_kind => 1::smallint, p_interval_ms => 3600000::bigint, p_cron => NULL, p_timezone => NULL,
        p_start_at => NULL, p_until_at => NULL, p_max_occurrences => NULL, p_misfire_policy => 0::smallint,
        p_delivery_guarantee => 0::smallint, p_event_type => 'DapperOutcomeTick', p_event_data => '{"v":1}'::jsonb,
        p_scope => NULL::jsonb, p_catch_up_lookback_ms => NULL::bigint, p_authority_principal_id => gen_random_uuid(),
        p_authority_claims => NULL::jsonb);
      UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @schedule;
      """, new { schedule, key = "dapper-outcome-" + schedule.ToString("N") });
    return await conn.ExecuteScalarAsync<Guid>(
      "SELECT c.o_occurrence_id FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000) c WHERE c.o_schedule_id = @schedule",
      new { schedule, instance });
  }

  private static async Task<string> _runAsync(NpgsqlConnection conn, Guid occurrence) =>
    (await conn.ExecuteScalarAsync<string>("""
      SELECT string_agg(concat_ws('|', status, COALESCE(duration_ms::text, ''), instance_id, COALESCE(error_message, ''), COALESCE(error_stacktrace, '')), ';')
      FROM wh_schedule_runs WHERE occurrence_id = @occurrence
      """, new { occurrence }))!;
}
