// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What the temporal engine's occurrence tests share (#3410, #3406): the real <see cref="PgScheduleManager"/> and
/// <see cref="PgScheduleOccurrenceStore"/> over the test's database, a claim that fires a due schedule, and reads of the
/// occurrence's outbox row and run history. Every time a test sets is an offset of the database's <c>NOW()</c>.
/// </summary>
public abstract class TemporalEngineTestBase : EFCoreTestBase {
  protected const string EVENT_TYPE = "TemporalEngineTick";

  protected static Guid NewId() => TrackedGuid.New().Value;

  protected PgScheduleManager ManagerOf(Guid instance) => new(
    Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString }),
    new ConfigurationBuilder().Build(),
    new ServiceInstanceProvider(instance, "temporal-svc", "temporal-host", processId: 1),
    Options.Create(new ClaimWorkerOptions { PartitionCount = 10_000 }),
    Options.Create(new TemporalOptions()),
    NullLogger<PgScheduleManager>.Instance);

  protected PgScheduleOccurrenceStore OccurrenceStore() => new(
    Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString }),
    new ConfigurationBuilder().Build());

  protected static ScheduleDefinition Hourly(string key, Guid? stream = null) => new() {
    Key = key,
    EventType = EVENT_TYPE,
    EventDataJson = """{"v": 1}""",
    AuthorityPrincipalId = NewId(),
    StreamId = stream ?? NewId(),
    Kind = RecurrenceKind.Interval,
    Interval = TimeSpan.FromHours(1),
  };

  protected static string NewKey() => "temporal-" + NewId().ToString("N");

  protected async Task<NpgsqlConnection> OpenAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  protected async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await OpenAsync();
    await using var command = Command(connection, sql, parameters);
    await command.ExecuteNonQueryAsync();
  }

  protected async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await OpenAsync();
    await using var command = Command(connection, sql, parameters);
    return (T)(await command.ExecuteScalarAsync())!;
  }

  protected static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters) {
    var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    return command;
  }

  /// <summary>A live instance: the claims lease to it and judge it by its heartbeat.</summary>
  protected async Task<Guid> RegisterInstanceAsync() {
    var instance = NewId();
    await ExecuteAsync("""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'temporal-svc', 'temporal-host', 1, NOW(), NOW(), '{}'::jsonb)
      """, ("id", instance));
    return instance;
  }

  /// <summary>
  /// Creates an hourly schedule, makes it due on the database's clock and fires it once: the occurrence is in the outbox,
  /// leased to <paramref name="instance"/> for five minutes, and its run row says fired.
  /// </summary>
  protected async Task<(Guid Schedule, Guid Occurrence)> FireOneAsync(Guid instance, string? key = null, Guid? stream = null) {
    key ??= NewKey();
    var handle = await ManagerOf(instance).CreateAsync(Hourly(key, stream));
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @id", ("id", handle.ScheduleId));
    var occurrence = await ScalarAsync<Guid>(
      "SELECT o_occurrence_id FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000)", (nameof(instance), instance));
    return (handle.ScheduleId, occurrence);
  }

  /// <summary>Lets the occurrence's lease run out on the database's clock: no instance holds it any more.</summary>
  protected Task ExpireLeaseAsync(Guid occurrence) =>
    ExecuteAsync("UPDATE wh_outbox SET lease_expiry = NOW() - INTERVAL '1 second' WHERE message_id = @id", ("id", occurrence));

  /// <summary>Fails the occurrence's delivery through the failure function the completion flush calls.</summary>
  protected Task FailAsync(Guid occurrence, string error = "boom") =>
    ExecuteAsync("""
      SELECT process_outbox_failures(jsonb_build_array(jsonb_build_object(
        'MessageId', @id, 'CompletedStatus', 0, 'Error', @error, 'Reason', 0)), NOW())
      """, ("id", occurrence), (nameof(error), error));

  protected Task<long> OutboxRowsAsync(Guid occurrence) =>
    ScalarAsync<long>("SELECT count(*) FROM wh_outbox WHERE message_id = @id", ("id", occurrence));

  protected Task<short> ScheduleStatusAsync(Guid schedule) =>
    ScalarAsync<short>("SELECT status FROM wh_schedules WHERE schedule_id = @id", ("id", schedule));

  /// <summary>The statuses of the occurrence's run rows, oldest first, as text ("0", "0,1").</summary>
  protected Task<string> RunStatusesAsync(Guid occurrence) =>
    ScalarAsync<string>(
      "SELECT COALESCE(string_agg(status::text, ',' ORDER BY run_id), '') FROM wh_schedule_runs WHERE occurrence_id = @id", ("id", occurrence));

  protected static string Script(string resource) {
    using var stream = typeof(PostgresMigrationProvider).Assembly.GetManifestResourceStream("Whizbang.Data.Postgres." + resource)
      ?? throw new InvalidOperationException($"{resource} is embedded");
    using var reader = new StreamReader(stream);
    return MigrationConstants.Apply(reader.ReadToEnd().Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }
}
