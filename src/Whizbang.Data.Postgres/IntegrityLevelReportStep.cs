// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that counts the live instances of this service by the integrity capability level each one's
/// heartbeat announces (#3087), for the <c>whizbang.stream_integrity.instances_by_level</c> gauge: during a rolling deploy
/// it shows how much of the fleet answers the integrity asks of the newest level, and when the last instance of an earlier
/// release is gone.
/// </summary>
/// <remarks>
/// It reads <c>wh_integrity_instances_by_level()</c> (migration 1338), one row per level held by a live instance, each
/// maintenance cycle.
/// </remarks>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; there are no values.")]
public sealed class IntegrityLevelReportStep : IMaintenanceStep {
  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs:Step_FromServices_RunsWithoutMetrics_AndRefusesNullsAsync</tests>
  public static IntegrityLevelReportStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new IntegrityLevelReportStep();
  }

  /// <inheritdoc />
  public string Name => "integrity-level-report";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await ReportAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Reads the live instances by level and publishes them to the gauge.</summary>
  /// <param name="services">The maintenance cycle's services; the database is reached through
  /// <see cref="PostgresArchiveConnection"/>, the gauge through <see cref="StreamIntegrityMetrics"/> when registered.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>The live instances at each level announced, lowest level first.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs:Step_PublishesTheCountsToTheGauge_EachCycleAsync</tests>
  public static async Task<IReadOnlyList<IntegrityLevelInstances>> ReportAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    var counts = new List<IntegrityLevelInstances>();
    await using (var connection = await database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT integrity_level, instances FROM {prefix}wh_integrity_instances_by_level()", connection);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        counts.Add(new IntegrityLevelInstances(reader.GetInt32(0), reader.GetInt64(1)));
      }
    }
    services.GetService<StreamIntegrityMetrics>()?.UpdateInstancesByLevel(counts);
    return counts;
  }
}
