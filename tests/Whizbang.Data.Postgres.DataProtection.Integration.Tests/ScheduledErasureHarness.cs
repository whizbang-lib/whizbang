// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Locks;
using Whizbang.Core.Temporal;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// The clock a scheduled-erasure or retention test drives (#3009): the key database dates keys and erasures on it, the
/// scheduler checks requested times against it, the retention sweep measures a key's age on it, and the test hands it to
/// the temporal engine's claim as "now". Nothing reads the machine's clock, and nothing waits for time to pass.
/// </summary>
internal sealed class ErasureClock(DateTimeOffset start) : TimeProvider {
  private DateTimeOffset _now = start;

  public override DateTimeOffset GetUtcNow() => _now;

  public void Advance(TimeSpan by) => _now += by;

  /// <summary>
  /// Registers this clock for the pieces that measure time, ahead of the turnkey registrations (which then keep these),
  /// and <paramref name="policies"/> as the service's retention policies, one key per bulk erasure.
  /// </summary>
  public void Register(IServiceCollection services, params SubjectRetentionPolicy[] policies) {
    services.AddSingleton(this);
    services.AddSingleton(sp => new PostgresSubjectKeyStore(sp.GetRequiredService<SubjectKeyDatabaseOptions>(), this));
    services.AddSingleton<ISubjectErasureScheduler>(sp => new SubjectErasureScheduler(
      sp.GetRequiredService<IScheduleManager>(), sp.GetRequiredService<IPendingSubjectErasureCatalog>(), this));
    services.AddWhizbangSubjectRetention(options => {
      options.BatchSize = 1;
      foreach (var policy in policies) {
        options.Policies.Add(policy);
      }
    });
    services.AddSingleton<ISubjectRetentionSweeper>(sp => new SubjectRetentionSweeper(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetRequiredService<ISubjectEraser>(), sp.GetRequiredService<ILocks>(),
      sp.GetRequiredService<IOptions<SubjectRetentionOptions>>(), this, NullLogger<SubjectRetentionSweeper>.Instance));
  }
}

/// <summary>What the scheduled-erasure tests do to a service beyond erasing: fire its due schedules and read its record.</summary>
internal static class ScheduledErasureHarness {
  private const int PARTITION_COUNT = 16;

  /// <summary>
  /// The temporal engine's claim at <paramref name="now"/>: every due schedule spawns its occurrence, once. Each
  /// scheduled-erasure occurrence is then handed to the built-in receptor, as the dispatcher hands it. Returns the
  /// targets fired.
  /// </summary>
  public static async Task<IReadOnlyList<ScheduledSubjectErasure>> FireDueAsync(this ErasureService service, DateTimeOffset now, CancellationToken ct) {
    List<Guid> occurrences = [];
    await using (var connection = new NpgsqlConnection(service.Databases.ConnectionString)) {
      await connection.OpenAsync(ct);
      await using var claim = new NpgsqlCommand("""
        SELECT o_occurrence_id FROM wh_claim_due_schedules(
          p_instance_id => @i, p_lease_expiry => @lease, p_partition_count => @pc, p_limit => 100, p_now => @now)
        """, connection);
      claim.Parameters.AddWithValue("i", ProtectedDrainWorkers.Instance.InstanceId);
      claim.Parameters.Add(new NpgsqlParameter(nameof(now), NpgsqlDbType.TimestampTz) { Value = now });
      claim.Parameters.Add(new NpgsqlParameter("lease", NpgsqlDbType.TimestampTz) { Value = now.AddMinutes(5) });
      claim.Parameters.Add(new NpgsqlParameter("pc", NpgsqlDbType.Integer) { Value = PARTITION_COUNT });
      await using var reader = await claim.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct)) {
        occurrences.Add(reader.GetGuid(0));
      }
    }
    var receptor = new ScheduledSubjectErasureReceptor(
      service.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledSubjectErasureReceptor>.Instance);
    List<ScheduledSubjectErasure> fired = [];
    foreach (var occurrence in occurrences) {
      var payload = await service.ScalarAsync<string>(
        $"SELECT COALESCE(event_data::jsonb -> 'p', event_data::jsonb -> 'Payload')::text FROM wh_outbox WHERE message_id = '{occurrence}' AND message_type = '{SubjectErasureSchedule.EventType}'", ct);
      var target = SubjectErasureSchedule.TargetOf(payload);
      await receptor.HandleAsync(target, ct);
      fired.Add(target);
    }
    return fired;
  }

  /// <summary>Each tombstone's origin and counts, in feed order, without its sequence and times.</summary>
  public static Task<string> TombstonesAsync(this ErasureService service, CancellationToken ct) => service.ScalarAsync<string>("""
    SELECT coalesce(string_agg(origin || ':keys=' || keys_removed || ',subjects=' || subjects_removed || ',rebuilt=' || streams_rebuilt
      || ',hashes=' || hashes_cleared || ',selector_subjects=' || coalesce(selector_subject_count::text, 'any'), ' | ' ORDER BY sequence), '')
    FROM wh_subject_erasure_tombstones
    """, ct);

  /// <summary>The current value of one of the service's subject data protection instruments, with the given tags.</summary>
  public static double Meter(this ErasureService service, string instrument, params (string Tag, string Value)[] tags) {
    var meter = service.Services.GetRequiredService<SubjectDataProtectionMetrics>().Meter;
    double? value = null;
    using var listener = new MeterListener {
      InstrumentPublished = (published, self) => {
        if (ReferenceEquals(published.Meter, meter) && published.Name == instrument) {
          self.EnableMeasurementEvents(published);
        }
      },
    };
    void record(double measured, ReadOnlySpan<KeyValuePair<string, object?>> measuredTags) {
      foreach (var (tag, wanted) in tags) {
        var found = false;
        foreach (var pair in measuredTags) {
          found |= pair.Key == tag && (string?)pair.Value == wanted;
        }
        if (!found) {
          return;
        }
      }
      value = measured;
    }
    listener.SetMeasurementEventCallback<long>((_, measured, measuredTags, _) => record(measured, measuredTags));
    listener.SetMeasurementEventCallback<int>((_, measured, measuredTags, _) => record(measured, measuredTags));
    listener.SetMeasurementEventCallback<double>((_, measured, measuredTags, _) => record(measured, measuredTags));
    listener.Start();
    listener.RecordObservableInstruments();
    return value ?? throw new InvalidOperationException($"{instrument} reported no measurement with those tags.");
  }
}
