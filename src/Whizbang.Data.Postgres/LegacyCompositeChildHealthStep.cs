// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that states a store's legacy composite children in the integrity health report (#3184, #3164).
/// Each cycle it runs the identification (<see cref="ILegacyCompositeChildren.IdentifyAsync"/>) for each origin and records its count
/// of eligible duplicates, the children an operator can clear now, as the health fact
/// <see cref="IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES"/> (<c>wh_integrity_replace_health_fact</c>, migration
/// 1460), so the report, the <c>health_facts</c> gauge and the log state it with no count of their own.
/// </summary>
/// <remarks>
/// <para>
/// One source: the fact is the identification's count, never a second count. It runs in the maintenance cycle, so under
/// the maintainer duty and idle-gated, and reads what the identification reads: at most
/// <see cref="LegacyCompositeChildOptions.MaxRowsRead"/> rows of each source, through their own indexes. Nothing on a claim,
/// inbox, outbox or emit path.
/// </para>
/// <para>
/// The children waiting for the origin's answer are not recorded: waiting is their normal state between the origin's daily
/// re-asks, with nothing for an operator to do, so a fact for them would warn for days. Their count stays available through
/// <see cref="ILegacyCompositeChildren.IdentifyAsync"/> and <c>wh_legacy_composite_children</c>. The children escalated to
/// an operator are recorded per origin (<see cref="IntegrityHealthFacts.LEGACY_CHILD_AWAITING_OPERATOR"/>, #3244), and
/// whether each origin's read stopped at its bound (<see cref="IntegrityHealthFacts.LEGACY_CHILD_REPORT_TRUNCATED"/>, per
/// origin since #3267), so a truncated read is not an operator's only view of the counts.
/// </para>
/// <para>
/// #3267: the identification reads every origin to a bound of its own
/// (<see cref="LegacyCompositeChildReport.TruncatedOrigins"/>), so its read is complete across origins: an origin it no
/// longer names holds none and is recorded at zero, and one whose own read stopped at its bound is recorded at the read's
/// count, a floor its truncation fact states.
/// </para>
/// <para>
/// #3388: each origin is read by a statement of its own and recorded at once. One that fails keeps its earlier facts, the
/// others are still read, and the failure then propagates, so the cycle logs it by the step's name. A cycle starts no more
/// origins once it has run for 30 seconds; the next goes on with the following origin.
/// </para>
/// </remarks>
/// <docs>resilience/legacy-composite-children#in-the-integrity-health-report</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed class LegacyCompositeChildHealthStep : IMaintenanceStep {
  // How long a cycle goes on starting origins; each statement has the command's own timeout besides.
  private static readonly TimeSpan _cycleBudget = TimeSpan.FromSeconds(30);

  private static readonly string[] _facts = [
    IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES,
    IntegrityHealthFacts.LEGACY_CHILD_AWAITING_OPERATOR,
    IntegrityHealthFacts.LEGACY_CHILD_REPORT_TRUNCATED,
  ];

  /// <inheritdoc />
  public string Name => "legacy-composite-child-health";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return RecordAsync(context.Services, context.StartedAt, context.CancellationToken);
  }

  /// <summary>
  /// Identifies the store's legacy composite children, one origin at a time, and records each origin's health facts as soon as
  /// it is read (#3388).
  /// </summary>
  /// <param name="services">The cycle's services: the identification and the store, through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="at">When the fact is recorded: the pass's start.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>The identification the facts were recorded from: every origin this run read.</returns>
  /// <exception cref="AggregateException">More than one origin could not be read; a single failure is thrown as it is. Every
  /// other origin the run reached is recorded.</exception>
  public static async Task<LegacyCompositeChildReport> RecordAsync(IServiceProvider services, DateTimeOffset at, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var children = services.GetRequiredService<ILegacyCompositeChildren>();
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";

    var started = clock.GetTimestamp();
    var origins = await _originsAsync(database, prefix, cancellationToken).ConfigureAwait(false);
    // #3267: an origin no source holds a row of has none.
    await _clearAsync(database, prefix, "<> ALL($3)", origins, at, cancellationToken).ConfigureAwait(false);

    List<LegacyCompositeChildReport> read = [];
    List<Exception> failures = [];
    foreach (var (index, origin) in origins.Index()) {
      if (index > 0 && clock.GetElapsedTime(started) >= _cycleBudget) {
        await _keepPositionAsync(database, prefix, origins[index - 1], cancellationToken).ConfigureAwait(false);
        break;
      }
      try {
        var report = await children.IdentifyAsync(origin, cancellationToken).ConfigureAwait(false);
        await _recordOriginAsync(database, prefix, origin, report, at, cancellationToken).ConfigureAwait(false);
        read.Add(report);
      } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
        // The origin keeps its earlier facts, and the next one is read.
        failures.Add(ex);
      }
    }
    if (failures.Count > 0) {
      ExceptionDispatchInfo.Throw(failures.Count == 1 ? failures[0] : new AggregateException(failures));
    }
    return new LegacyCompositeChildReport {
      Counts = [.. read.SelectMany(r => r.Counts)],
      Truncated = read.Exists(r => r.Truncated),
      TruncatedOrigins = [.. read.SelectMany(r => r.TruncatedOrigins)],
    };
  }

  private static async Task<Guid[]> _originsAsync(PostgresArchiveConnection database, string prefix, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT o FROM {prefix}wh_legacy_composite_child_origins() AS o", connection);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    List<Guid> origins = [];
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      origins.Add(reader.GetGuid(0));
    }
    return [.. origins];
  }

  private static async Task _recordOriginAsync(PostgresArchiveConnection database, string prefix, Guid origin,
      LegacyCompositeChildReport report, DateTimeOffset at, CancellationToken cancellationToken) {
    Guid[] origins = [origin];
    if (report.Counts.Count == 0 && !report.Truncated) {
      await _clearAsync(database, prefix, "= ANY($3)", origins, at, cancellationToken).ConfigureAwait(false);
      return;
    }
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    foreach (var (fact, value) in new[] {
      (IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, report.CountOf(LegacyCompositeChildState.EligibleDuplicate)),
      (IntegrityHealthFacts.LEGACY_CHILD_AWAITING_OPERATOR, report.CountOf(LegacyCompositeChildState.AwaitingOperator)),
      // #3244, #3267: whether this origin's own read stopped at its bound.
      (IntegrityHealthFacts.LEGACY_CHILD_REPORT_TRUNCATED, report.Truncated ? 1L : 0L),
    }) {
      await _replaceAsync(connection, prefix, fact, origins, [value], at, cancellationToken).ConfigureAwait(false);
    }
  }

  // Records zero for the facts still stating a count of an origin the condition selects ($3: the origins).
  private static async Task _clearAsync(PostgresArchiveConnection database, string prefix, string condition, Guid[] origins,
      DateTimeOffset at, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"UPDATE {prefix}wh_integrity_health_facts SET value = 0, recorded_at = $1 " +
      $"WHERE fact = ANY($2) AND value <> 0 AND origin_service_id {condition}", connection);
    command.Parameters.AddWithValue(at);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = _facts });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = origins });
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // The last origin of a cycle that ran out of its time; wh_legacy_composite_child_origins (1971) follows on from it.
  private static async Task _keepPositionAsync(PostgresArchiveConnection database, string prefix, Guid origin, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"""
      INSERT INTO {prefix}wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES ('legacy_child_health_position', $1, 'string',
              '1971 (#3388): the last origin the legacy composite child health step read before it ran out of its time; the next cycle goes on after it.',
              NOW(), 'legacy-composite-child-health')
      ON CONFLICT (setting_key) DO UPDATE SET
        setting_value = EXCLUDED.setting_value, updated_at = EXCLUDED.updated_at, updated_by = EXCLUDED.updated_by
      """, connection);
    command.Parameters.AddWithValue(origin.ToString());
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static async Task _replaceAsync(
      NpgsqlConnection connection, string prefix, string fact, Guid[] origins, long[] values, DateTimeOffset at, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {prefix}wh_integrity_replace_health_fact($1, $2, $3, $4, $5)", connection);
    command.Parameters.AddWithValue(fact);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = origins });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = values });
    command.Parameters.AddWithValue(false);
    command.Parameters.AddWithValue(at);
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }
}
