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
/// whether the read stopped at its bound service-wide (<see cref="IntegrityHealthFacts.LEGACY_CHILD_REPORT_TRUNCATED"/>), so
/// a truncated read is not an operator's only view of the counts.
/// </para>
/// <para>
/// An origin the identification no longer names is recorded at zero, but only after a complete read: a read that stopped at
/// its bound (<see cref="LegacyCompositeChildReport.Truncated"/>) leaves the origins it did not reach as they were, since a
/// stale count is safer than a false zero. A failure propagates, and the cycle logs it by the step's name.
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
    var origins = report.Counts.Select(c => c.OriginServiceId).Distinct().Order().ToArray();
    var eligible = Array.ConvertAll(origins, o => _count(report, o, LegacyCompositeChildState.EligibleDuplicate));
    var awaiting = Array.ConvertAll(origins, o => _count(report, o, LegacyCompositeChildState.AwaitingOperator));

    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    // One fact for every origin the identification counted; after a complete read, zero for every other origin.
    await replaceAsync(IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, origins, eligible, !report.Truncated).ConfigureAwait(false);
    await replaceAsync(IntegrityHealthFacts.LEGACY_CHILD_AWAITING_OPERATOR, origins, awaiting, !report.Truncated).ConfigureAwait(false);
    // #3244: service-wide, whether the read stopped at its bound; it is the only origin the fact has, so the read is complete.
    await replaceAsync(IntegrityHealthFacts.LEGACY_CHILD_REPORT_TRUNCATED, [Guid.Empty], [report.Truncated ? 1L : 0L], true).ConfigureAwait(false);
    return report;

    async Task replaceAsync(string fact, Guid[] factOrigins, long[] values, bool complete) {
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT {prefix}wh_integrity_replace_health_fact($1, $2, $3, $4, $5)", connection);
      command.Parameters.AddWithValue(fact);
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = factOrigins });
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = values });
      command.Parameters.AddWithValue(complete);
      command.Parameters.AddWithValue(at);
      _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  private static long _count(LegacyCompositeChildReport report, Guid origin, LegacyCompositeChildState state) =>
    report.Counts.Where(c => c.OriginServiceId == origin && c.State == state).Sum(c => c.Count);
}
