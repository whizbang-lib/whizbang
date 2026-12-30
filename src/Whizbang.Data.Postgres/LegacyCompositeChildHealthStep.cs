// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that states a store's legacy composite children in the integrity health report (#3184, #3164).
/// Each cycle it runs the identification (<see cref="ILegacyCompositeChildren.IdentifyAsync"/>) once and records its count
/// of eligible duplicates per origin, the children an operator can clear now, as the health fact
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
/// count, a floor its truncation fact states. A failure propagates, and the cycle logs it by the step's name.
/// </para>
/// </remarks>
/// <docs>resilience/legacy-composite-children#in-the-integrity-health-report</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed class LegacyCompositeChildHealthStep : IMaintenanceStep {
  /// <inheritdoc />
  public string Name => "legacy-composite-child-health";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return RecordAsync(context.Services, context.StartedAt, context.CancellationToken);
  }

  /// <summary>Identifies the store's legacy composite children once and records the eligible duplicates as a health fact.</summary>
  /// <param name="services">The cycle's services: the identification and the store, through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="at">When the fact is recorded: the pass's start.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>The identification the fact was recorded from.</returns>
  public static async Task<LegacyCompositeChildReport> RecordAsync(IServiceProvider services, DateTimeOffset at, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var report = await services.GetRequiredService<ILegacyCompositeChildren>().IdentifyAsync(null, cancellationToken).ConfigureAwait(false);
    // #3267: every origin with rows in any source is read, each to its own bound, so the read is complete across origins:
    // an origin it does not name holds none.
    var origins = report.Counts.Select(c => c.OriginServiceId).Concat(report.TruncatedOrigins).Distinct().Order().ToArray();
    var eligible = Array.ConvertAll(origins, o => _count(report, o, LegacyCompositeChildState.EligibleDuplicate));
    var awaiting = Array.ConvertAll(origins, o => _count(report, o, LegacyCompositeChildState.AwaitingOperator));
    var truncated = Array.ConvertAll(origins, o => report.TruncatedOrigins.Contains(o) ? 1L : 0L);

    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    // One fact for every origin the identification named, and zero for every other origin.
    await _replaceAsync(connection, prefix, IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, origins, eligible, at, cancellationToken).ConfigureAwait(false);
    await _replaceAsync(connection, prefix, IntegrityHealthFacts.LEGACY_CHILD_AWAITING_OPERATOR, origins, awaiting, at, cancellationToken).ConfigureAwait(false);
    // #3244, #3267: per origin, whether its own read stopped at its bound (the service-wide row an earlier release kept reads 0).
    await _replaceAsync(connection, prefix, IntegrityHealthFacts.LEGACY_CHILD_REPORT_TRUNCATED, origins, truncated, at, cancellationToken).ConfigureAwait(false);
    return report;
  }

  private static async Task _replaceAsync(
      NpgsqlConnection connection, string prefix, string fact, Guid[] origins, long[] values, DateTimeOffset at, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {prefix}wh_integrity_replace_health_fact($1, $2, $3, $4, $5)", connection);
    command.Parameters.AddWithValue(fact);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = origins });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = values });
    command.Parameters.AddWithValue(true);
    command.Parameters.AddWithValue(at);
    _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static long _count(LegacyCompositeChildReport report, Guid origin, LegacyCompositeChildState state) =>
    report.Counts.Where(c => c.OriginServiceId == origin && c.State == state).Sum(c => c.Count);
}
