// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// Postgres <see cref="IScheduleManager"/> — the management API over <c>wh_create_schedule</c> and
/// <c>wh_transition_schedule</c>. Opens a direct connection (same resolution as the poll sources /
/// claimer); the DB is the source of truth. Transition status codes: 0=resume/Active, 1=Pause, 3=Cancel.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine</docs>
#pragma warning disable S107 // DI-injection constructor: every parameter is a registered service or an optional seam, and a parameter object would only move the list (same reasoning as Dispatcher)
public sealed partial class PgScheduleManager(
  IOptions<WhizbangNotificationOptions> options,
  IConfiguration configuration,
  IServiceInstanceProvider instanceProvider,
  IOptions<ClaimWorkerOptions> claimWorkerOptions,
  IOptions<TemporalOptions> temporalOptions,
  ILogger<PgScheduleManager> logger,
  INotificationConnectionStringFallback? connectionStringFallback = null,
  ICoordinationDataSource? notificationDataSource = null,
  IEphemeralModeResolver? ephemeralModeResolver = null,
  IMessageTypeCatalog? messageTypes = null) : IScheduleManager {
#pragma warning restore S107
  private const short STATUS_ACTIVE = 0;
  private const short STATUS_PAUSED = 1;
  private const short STATUS_CANCELED = 3;

  private readonly WhizbangNotificationOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly IConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
  private readonly INotificationConnectionStringFallback? _connectionStringFallback = connectionStringFallback;
  private readonly ICoordinationDataSource? _notificationDataSource = notificationDataSource;
  // #3282: whether a schedule's event type is ephemeral. AddWhizbang registers it; without one no type is known to be.
  private readonly IEphemeralModeResolver? _ephemeralModeResolver = ephemeralModeResolver;
  // #3282: the pinned ids of event types, and the names they have now.
  private readonly ScheduledTypeNames _typeNames = new(messageTypes);
  private readonly ILogger<PgScheduleManager> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  private readonly IServiceInstanceProvider _instanceProvider = instanceProvider ?? throw new ArgumentNullException(nameof(instanceProvider));
  private readonly int _partitionCount = (claimWorkerOptions?.Value ?? new ClaimWorkerOptions()).PartitionCount;
  private readonly int _leaseSeconds = (temporalOptions?.Value ?? new TemporalOptions()).LeaseDurationSeconds;

  /// <inheritdoc />
  public async Task<ScheduleHandle> CreateAsync(ScheduleDefinition definition, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(definition);
    if (string.IsNullOrWhiteSpace(definition.EventType)) {
      throw new ArgumentException("ScheduleDefinition.EventType is required.", nameof(definition));
    }
    if (definition.AuthorityPrincipalId == Guid.Empty) {
      throw new ArgumentException(
        "ScheduleDefinition.AuthorityPrincipalId is required — an occurrence fires with no interactive user, "
        + "so the principal it runs as must be stated explicitly.", nameof(definition));
    }
    if (definition.Kind == RecurrenceKind.Interval && definition.Interval is null) {
      throw new ArgumentException("Interval recurrence requires ScheduleDefinition.Interval.", nameof(definition));
    }
    if (definition.Kind == RecurrenceKind.Cron && string.IsNullOrWhiteSpace(definition.Cron)) {
      throw new ArgumentException("Cron recurrence requires ScheduleDefinition.Cron.", nameof(definition));
    }
    if (definition.RunRetention <= TimeSpan.Zero) {
      throw new ArgumentException("ScheduleDefinition.RunRetention must be positive; leave it unset for the service's.", nameof(definition));
    }

    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("No database connection available to create a schedule.");
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = @"
      SELECT o_schedule_id, o_next_fire_at, o_was_created, o_kept_permanent FROM wh_create_schedule(
        p_schedule_id => @id, p_schedule_key => @key, p_stream_id => @stream, p_partition_number => @part,
        p_recurrence_kind => @kind, p_interval_ms => @interval, p_cron => @cron, p_timezone => @tz,
        p_start_at => @start, p_until_at => @until, p_max_occurrences => @maxocc,
        p_misfire_policy => @misfire, p_delivery_guarantee => @delivery,
        p_event_type => @etype, p_event_data => @edata, p_scope => @scope,
        p_catch_up_lookback_ms => @lookback,
        p_authority_principal_id => @authority, p_authority_claims => @claims,
        p_partition_count => @partitions, p_skip_while_pending => @skip, p_run_retention_ms => @retention,
        p_event_flags => @flags, p_ephemeral_ttl_seconds => @ttl, p_event_type_pinned_id => @pinned)";
    var (flags, ttlSeconds) = ScheduledEventMode.Of(definition, _ephemeralModeResolver);
    cmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) {
      Value = definition.ScheduleId ?? TrackedGuid.New().Value
    });
    cmd.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = (object?)definition.Key ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("stream", NpgsqlDbType.Uuid) { Value = definition.StreamId });
    cmd.Parameters.Add(new NpgsqlParameter("part", NpgsqlDbType.Integer) { Value = (object?)definition.PartitionNumber ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Smallint) { Value = (short)definition.Kind });
    cmd.Parameters.Add(new NpgsqlParameter("interval", NpgsqlDbType.Bigint) {
      Value = _millisecondsOrNull(definition.Interval)
    });
    cmd.Parameters.Add(new NpgsqlParameter("cron", NpgsqlDbType.Text) { Value = (object?)definition.Cron ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("tz", NpgsqlDbType.Text) { Value = (object?)definition.TimeZone ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = (object?)definition.StartAt ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = (object?)definition.UntilAt ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("maxocc", NpgsqlDbType.Bigint) { Value = (object?)definition.MaxOccurrences ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("misfire", NpgsqlDbType.Smallint) { Value = (short)definition.MisfirePolicy });
    cmd.Parameters.Add(new NpgsqlParameter("delivery", NpgsqlDbType.Smallint) { Value = (short)definition.DeliveryGuarantee });
    cmd.Parameters.Add(new NpgsqlParameter("etype", NpgsqlDbType.Text) { Value = definition.EventType });
    cmd.Parameters.Add(new NpgsqlParameter("edata", NpgsqlDbType.Jsonb) { Value = (object?)definition.EventDataJson ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Jsonb) { Value = (object?)definition.ScopeJson ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("lookback", NpgsqlDbType.Bigint) {
      Value = _millisecondsOrNull(definition.CatchUpLookback)
    });
    cmd.Parameters.Add(new NpgsqlParameter("authority", NpgsqlDbType.Uuid) { Value = definition.AuthorityPrincipalId });
    cmd.Parameters.Add(new NpgsqlParameter("claims", NpgsqlDbType.Jsonb) {
      Value = (object?)definition.AuthorityClaimsJson ?? DBNull.Value
    });
    // The count the claim computes partitions with; its presence also tells the function this is not an earlier release.
    cmd.Parameters.Add(new NpgsqlParameter("partitions", NpgsqlDbType.Integer) { Value = _partitionCount });
    cmd.Parameters.Add(new NpgsqlParameter("skip", NpgsqlDbType.Boolean) { Value = definition.SkipWhilePending });
    cmd.Parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Bigint) { Value = _millisecondsOrNull(definition.RunRetention) });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(flags), NpgsqlDbType.Integer) { Value = (int)flags });
    cmd.Parameters.Add(new NpgsqlParameter("ttl", NpgsqlDbType.Integer) { Value = (object?)ttlSeconds ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("pinned", NpgsqlDbType.Uuid) {
      Value = (object?)_typeNames.PinnedIdOf(definition.EventType) ?? DBNull.Value
    });

    Guid scheduleId;
    DateTimeOffset nextFire;
    bool wasCreated;
    bool keptPermanent;
    await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      scheduleId = reader.GetGuid(0);
      nextFire = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc), TimeSpan.Zero);
      wasCreated = reader.GetBoolean(2);
      keptPermanent = reader.GetBoolean(3);
    }
    if (keptPermanent) {
      LogKeptPermanent(_logger, definition.Key ?? scheduleId.ToString(), definition.EventType, definition.StreamId);
    }
    // #720: the arm-on-mutation doorbell was queued inside the call's transaction; ring it after the commit.
    await DoorbellRinger.RingAsync(conn, DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken).ConfigureAwait(false);
    return new ScheduleHandle(scheduleId, nextFire, wasCreated);
  }

  /// <inheritdoc />
  public Task<bool> PauseAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
    _transitionAsync(scheduleId, STATUS_PAUSED, expectedVersion, cancellationToken);

  /// <inheritdoc />
  public Task<bool> ResumeAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
    _transitionAsync(scheduleId, STATUS_ACTIVE, expectedVersion, cancellationToken);

  /// <inheritdoc />
  public Task<bool> CancelAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
    _transitionAsync(scheduleId, STATUS_CANCELED, expectedVersion, cancellationToken);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BranchCoverage/SecondPass/PgScheduleManagerAllOutcomesTests.cs:CancelByKey_OfAKeyedSchedule_CancelsIt_AndASecondCancelIsANoOpAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BranchCoverage/SecondPass/PgScheduleManagerAllOutcomesTests.cs:CancelByKey_OfAnUnknownKey_IsANoOpAsync</tests>
  public Task<bool> CancelByKeyAsync(string key, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(key);
    // The same transition as CancelAsync, on the schedule the key names; an unknown key gives a NULL id, which matches
    // no row, so the transition answers false.
    return _transitionAsync(
      "SELECT o_updated FROM wh_transition_schedule((SELECT schedule_id FROM wh_schedules WHERE schedule_key = @id), @target, @ver)",
      new NpgsqlParameter("id", NpgsqlDbType.Text) { Value = key }, STATUS_CANCELED, expectedVersion: null, cancellationToken);
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<ScheduleSummary>> FindByEventTypeAsync(Guid pinnedId, CancellationToken cancellationToken = default) {
    // No connection is no answer: an empty one would tell the caller the type has no schedules.
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false)
      ?? throw new InvalidOperationException("No database connection available to find schedules.");
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = @"
      SELECT schedule_id, schedule_key, status FROM wh_schedules
      WHERE event_type_pinned_id = @pinned ORDER BY schedule_key, schedule_id";
    cmd.Parameters.Add(new NpgsqlParameter("pinned", NpgsqlDbType.Uuid) { Value = pinnedId });
    var found = new List<ScheduleSummary>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var key = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(1);
      found.Add(new ScheduleSummary(reader.GetGuid(0), key, (ScheduleStatus)reader.GetInt16(2)));
    }
    return found;
  }

  /// <inheritdoc />
  public async Task<Guid?> TriggerNowAsync(Guid scheduleId, CancellationToken cancellationToken = default) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    if (conn is null) {
      return null;
    }
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = "SELECT o_triggered, o_occurrence_id FROM wh_trigger_schedule_now(@id, @i, @lease, @pc, @names)";
    cmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = scheduleId });
    cmd.Parameters.Add(new NpgsqlParameter("i", NpgsqlDbType.Uuid) { Value = _instanceProvider.InstanceId });
    cmd.Parameters.Add(new NpgsqlParameter("lease", NpgsqlDbType.TimestampTz) {
      Value = DateTimeOffset.UtcNow.AddSeconds(_leaseSeconds)
    });
    cmd.Parameters.Add(new NpgsqlParameter("pc", NpgsqlDbType.Integer) { Value = _partitionCount });
    cmd.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Jsonb) { Value = (object?)_typeNames.CurrentNamesJson ?? DBNull.Value });

    Guid occurrenceId;
    await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || !reader.GetBoolean(0)) {
        return null;   // missing or terminal
      }
      occurrenceId = reader.GetGuid(1);
    }
    // #720: the spawned occurrence queued its doorbell inside the call's transaction; ring it after the commit.
    await DoorbellRinger.RingAsync(conn, DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken).ConfigureAwait(false);
    return occurrenceId;
  }

  /// <inheritdoc />
  public async Task<ScheduleUpdateResult?> UpdateAsync(
      Guid scheduleId, ScheduleUpdate update, long? expectedVersion = null, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(update);
    if (update.Kind == RecurrenceKind.Interval && update.Interval is null) {
      throw new ArgumentException("Interval recurrence requires ScheduleUpdate.Interval.", nameof(update));
    }
    if (update.Kind == RecurrenceKind.Cron && string.IsNullOrWhiteSpace(update.Cron)) {
      throw new ArgumentException("Cron recurrence requires ScheduleUpdate.Cron.", nameof(update));
    }
    if (update.RunRetention <= TimeSpan.Zero) {
      throw new ArgumentException("ScheduleUpdate.RunRetention must be positive; leave it unset to keep the schedule's.", nameof(update));
    }

    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    if (conn is null) {
      return null;
    }
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = @"
      SELECT o_updated, o_next_fire_at, o_version FROM wh_update_schedule(
        @id, @ver, @kind, @interval, @cron, @tz, @start, @until, @maxocc, @misfire, @delivery, @edata, @scope,
        @lookback, p_skip_while_pending => @skip, p_run_retention_ms => @retention)";
    cmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = scheduleId });
    cmd.Parameters.Add(new NpgsqlParameter("ver", NpgsqlDbType.Bigint) { Value = (object?)expectedVersion ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Smallint) { Value = (short)update.Kind });
    cmd.Parameters.Add(new NpgsqlParameter("interval", NpgsqlDbType.Bigint) {
      Value = _millisecondsOrNull(update.Interval)
    });
    cmd.Parameters.Add(new NpgsqlParameter("cron", NpgsqlDbType.Text) { Value = (object?)update.Cron ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("tz", NpgsqlDbType.Text) { Value = (object?)update.TimeZone ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = (object?)update.StartAt ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = (object?)update.UntilAt ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("maxocc", NpgsqlDbType.Bigint) { Value = (object?)update.MaxOccurrences ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("misfire", NpgsqlDbType.Smallint) { Value = (short)update.MisfirePolicy });
    cmd.Parameters.Add(new NpgsqlParameter("delivery", NpgsqlDbType.Smallint) { Value = (short)update.DeliveryGuarantee });
    cmd.Parameters.Add(new NpgsqlParameter("edata", NpgsqlDbType.Jsonb) { Value = (object?)update.EventDataJson ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Jsonb) { Value = (object?)update.ScopeJson ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("lookback", NpgsqlDbType.Bigint) {
      Value = _millisecondsOrNull(update.CatchUpLookback)
    });
    cmd.Parameters.Add(new NpgsqlParameter("skip", NpgsqlDbType.Boolean) { Value = (object?)update.SkipWhilePending ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Bigint) { Value = _millisecondsOrNull(update.RunRetention) });

    DateTimeOffset nextFire;
    long version;
    await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || !reader.GetBoolean(0)) {
        return null;   // missing / terminal / version mismatch
      }
      nextFire = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc), TimeSpan.Zero);
      version = reader.GetInt64(2);
    }
    // #720: the arm-on-mutation doorbell was queued inside the call's transaction; ring it after the commit.
    await DoorbellRinger.RingAsync(conn, DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken).ConfigureAwait(false);
    return new ScheduleUpdateResult(nextFire, version);
  }

  private Task<bool> _transitionAsync(Guid scheduleId, short targetStatus, long? expectedVersion, CancellationToken cancellationToken) =>
    _transitionAsync(
      "SELECT o_updated FROM wh_transition_schedule(@id, @target, @ver)",
      new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = scheduleId }, targetStatus, expectedVersion, cancellationToken);

  private async Task<bool> _transitionAsync(
      string commandText, NpgsqlParameter id, short targetStatus, long? expectedVersion, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken).ConfigureAwait(false);
    if (conn is null) {
      return false;
    }
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = commandText;
    cmd.Parameters.Add(id);
    cmd.Parameters.Add(new NpgsqlParameter("target", NpgsqlDbType.Smallint) { Value = targetStatus });
    cmd.Parameters.Add(new NpgsqlParameter("ver", NpgsqlDbType.Bigint) { Value = (object?)expectedVersion ?? DBNull.Value });
    var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    var updated = ScalarResult.IsTrue(result);
    if (updated) {
      // #720: the arm-on-mutation doorbell was queued inside the call's transaction; ring it after the commit.
      await DoorbellRinger.RingAsync(conn, DoorbellRinger.FUNCTION_NAME, _logger, cancellationToken).ConfigureAwait(false);
    }
    return updated;
  }

  private async Task<NpgsqlConnection?> _openAsync(CancellationToken cancellationToken) {
    var resolution = NotificationConnectionStringResolver.Resolve(_options, _configuration, _connectionStringFallback).WithAppliedSearchPath();
    // Prefer the registered notification data source - the only path that
    // works under UseNpgsql(NpgsqlDataSource), where the resolver's fallback
    // string has had its credentials stripped by Npgsql.
    var plan = NotificationConnectionPlan.ForCoordination(_notificationDataSource, resolution);
    if (!plan.IsAvailable) {
      return null;
    }
    return await plan.OpenAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// A span as the whole-millisecond bigint the schedule functions take, or SQL NULL when it is not
  /// set. Interval, catch-up lookback and run retention travel this way, on create and on update alike.
  /// </summary>
  private static object _millisecondsOrNull(TimeSpan? span) =>
    span is { } value ? (long)value.TotalMilliseconds : DBNull.Value;

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Schedule '{Schedule}' asks for ephemeral occurrences of {EventType}, but its stream {StreamId} already holds permanent events, which refuses them (WHIZ133). It keeps firing permanent occurrences; register it with a new StreamId to make them ephemeral")]
  private static partial void LogKeptPermanent(ILogger logger, string schedule, string eventType, Guid streamId);
}
