// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What the schedule tests of #3282 share: the real <see cref="PgScheduleManager"/> per instance, the registration an
/// earlier release sends, the claim on the database's clock, and one row read of <c>wh_schedules</c>.
/// </summary>
public abstract class ScheduleEngineTestBase : EFCoreTestBase {
  protected const short ACTIVE = 0;
  protected const short PAUSED = 1;
  protected const short COMPLETED = 2;
  protected const short CANCELED = 3;

  protected sealed record StoredSchedule(
    Guid Id, Guid? Stream, int Partition, short Status, string? Cron, DateTimeOffset NextFireAt, DateTimeOffset? LastFireAt,
    long Occurrences, Guid? Authority, string? EventData, long Version);

  protected static Guid NewId() => TrackedGuid.New().Value;

  /// <summary>One service instance's schedule manager over the test's database.</summary>
  protected PgScheduleManager ManagerOf(Guid instance, int partitionCount = 10_000) => new(
    Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString }),
    new ConfigurationBuilder().Build(),
    new ServiceInstanceProvider(instance, "schedule-svc", "schedule-host", processId: 1),
    Options.Create(new ClaimWorkerOptions { PartitionCount = partitionCount }),
    Options.Create(new TemporalOptions()),
    NullLogger<PgScheduleManager>.Instance);

  protected static ScheduleDefinition Hourly(string key, Guid? stream = null, Guid? authority = null) => new() {
    Key = key,
    EventType = "ScheduleEngineTick",
    EventDataJson = """{"v": 1}""",
    AuthorityPrincipalId = authority ?? NewId(),
    StreamId = stream ?? NewId(),
    Kind = RecurrenceKind.Interval,
    Interval = TimeSpan.FromHours(1),
  };

  protected async Task<NpgsqlConnection> OpenAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  protected async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await OpenAsync();
    await using var command = _command(connection, sql, parameters);
    await command.ExecuteNonQueryAsync();
  }

  protected async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = await OpenAsync();
    await using var command = _command(connection, sql, parameters);
    return (T)(await command.ExecuteScalarAsync())!;
  }

  private static NpgsqlCommand _command(NpgsqlConnection connection, string sql, (string Name, object Value)[] parameters) {
    var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    return command;
  }

  protected async Task<StoredSchedule> ReadAsync(string key) {
    await using var connection = await OpenAsync();
    await using var command = _command(connection, """
      SELECT schedule_id, stream_id, partition_number, status, cron, next_fire_at, last_fire_at, occurrence_count,
             authority_principal_id, event_data::text, version
      FROM wh_schedules WHERE schedule_key = @key
      """, [(nameof(key), key)]);
    await using var reader = await command.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException($"No schedule is stored under '{key}'.");
    }
    return new StoredSchedule(
      reader.GetGuid(0),
      reader.IsDBNull(1) ? null : reader.GetGuid(1),
      reader.GetInt32(2),
      reader.GetInt16(3),
      reader.IsDBNull(4) ? null : reader.GetString(4),
      _utc(reader.GetDateTime(5)),
      reader.IsDBNull(6) ? null : _utc(reader.GetDateTime(6)),
      reader.GetInt64(7),
      reader.IsDBNull(8) ? null : reader.GetGuid(8),
      reader.IsDBNull(9) ? null : reader.GetString(9),
      reader.GetInt64(10));
  }

  private static DateTimeOffset _utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

  /// <summary>Puts the schedule's next fire <paramref name="ago"/> before the database's now, so the next claim takes it.</summary>
  protected Task MakeDueAsync(string key, string ago = "1 second") =>
    ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() - @ago::interval WHERE schedule_key = @key", (nameof(key), key), (nameof(ago), ago));

  /// <summary>One claim pass of <paramref name="instance"/>, due judged by the database's clock.</summary>
  protected async Task<long> ClaimAsync(Guid instance) =>
    await ScalarAsync<long>("SELECT count(*) FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000)", (nameof(instance), instance));

  /// <summary>
  /// Registers <paramref name="definition"/> with the exact call the release before #3282 makes: the nineteen arguments it
  /// knows, by name, with 0 for a partition nobody named.
  /// </summary>
  protected async Task RegisterAsTheEarlierReleaseAsync(ScheduleDefinition definition, int partitionNumber = 0) {
    await using var connection = await OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = """
      SELECT o_schedule_id, o_next_fire_at, o_was_created FROM wh_create_schedule(
        p_schedule_id => @id, p_schedule_key => @key, p_stream_id => @stream, p_partition_number => @part,
        p_recurrence_kind => @kind, p_interval_ms => @interval, p_cron => @cron, p_timezone => @tz,
        p_start_at => @start, p_until_at => @until, p_max_occurrences => @maxocc,
        p_misfire_policy => @misfire, p_delivery_guarantee => @delivery,
        p_event_type => @etype, p_event_data => @edata, p_scope => NULL::jsonb,
        p_catch_up_lookback_ms => NULL::bigint,
        p_authority_principal_id => @authority, p_authority_claims => NULL::jsonb)
      """;
    void Add(string name, NpgsqlDbType type, object? value) =>
      command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
    Add("id", NpgsqlDbType.Uuid, definition.ScheduleId ?? NewId());
    Add("key", NpgsqlDbType.Text, definition.Key);
    Add("stream", NpgsqlDbType.Uuid, definition.StreamId);
    Add("part", NpgsqlDbType.Integer, partitionNumber);
    Add("kind", NpgsqlDbType.Smallint, (short)definition.Kind);
    Add("interval", NpgsqlDbType.Bigint, definition.Interval is { } interval ? (long)interval.TotalMilliseconds : null);
    Add("cron", NpgsqlDbType.Text, definition.Cron);
    Add("tz", NpgsqlDbType.Text, definition.TimeZone);
    Add("start", NpgsqlDbType.TimestampTz, definition.StartAt);
    Add("until", NpgsqlDbType.TimestampTz, definition.UntilAt);
    Add("maxocc", NpgsqlDbType.Bigint, definition.MaxOccurrences);
    Add("misfire", NpgsqlDbType.Smallint, (short)definition.MisfirePolicy);
    Add("delivery", NpgsqlDbType.Smallint, (short)definition.DeliveryGuarantee);
    Add("etype", NpgsqlDbType.Text, definition.EventType);
    Add("edata", NpgsqlDbType.Jsonb, definition.EventDataJson);
    Add("authority", NpgsqlDbType.Uuid, definition.AuthorityPrincipalId);
    await command.ExecuteNonQueryAsync();
  }
}
