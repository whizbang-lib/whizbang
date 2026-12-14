// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that counts the live instances of this service by the integrity capability level each one's
/// heartbeat announces (#3087), for the <c>whizbang.stream_integrity.instances_by_level</c> gauge: during a rolling deploy
/// it shows how much of the fleet answers the integrity asks of the newest level, and when the last instance of an earlier
/// release is gone.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs</tests>
public sealed class IntegrityLevelReportStep : IMaintenanceStep {
  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static IntegrityLevelReportStep FromServices(IServiceProvider services) {
    _ = services; // RED (#3087)
    return new IntegrityLevelReportStep();
  }

  /// <inheritdoc />
  public string Name => "integrity-level-report";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    _ = context; // RED (#3087)
    return Task.CompletedTask;
  }

  /// <summary>Reads the live instances by level and publishes them to the gauge.</summary>
  /// <param name="services">The maintenance cycle's services.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>The live instances at each level announced.</returns>
  public Task<IReadOnlyList<IntegrityLevelInstances>> ReportAsync(IServiceProvider services, CancellationToken cancellationToken) {
    // RED (#3087): reads nothing yet.
    _ = services;
    _ = cancellationToken;
    _ = Name;
    return Task.FromResult<IReadOnlyList<IntegrityLevelInstances>>([]);
  }
}
