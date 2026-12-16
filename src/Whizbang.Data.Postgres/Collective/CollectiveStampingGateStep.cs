// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The maintenance step that opens the collective stamping gate (#3028) once every live instance stamps: each heartbeat of
/// a release that stamps says <c>collective_stamping_level 1</c>, a release before it says nothing, and the gate latches
/// <c>wh_settings collective_stamping = 1</c> once at least one instance is live and every live instance says it. One-way.
/// An apply decides at its first batch whether it stamps, so an apply created before the gate opened stays legacy.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingGateTests.cs</tests>
public sealed partial class CollectiveStampingGateStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs the opening, and the gate's state at debug.</param>
  public CollectiveStampingGateStep(ILogger<CollectiveStampingGateStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>The step as a driver registers it.</summary>
  /// <param name="services">The services.</param>
  /// <returns>The step.</returns>
  public static CollectiveStampingGateStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new CollectiveStampingGateStep(
      services.GetService<ILogger<CollectiveStampingGateStep>>() ?? NullLogger<CollectiveStampingGateStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "collective-stamping-gate";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await OpenAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Asks the gate to open, and returns what it answered: opened, open, open (...) or closed (...).</summary>
  /// <param name="services">The services the database is reached through.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The gate's state.</returns>
  public async Task<string> OpenAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {prefix}wh_open_collective_stamping_gate()", connection);
    var status = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    if (status == "opened") {
      LogOpened(_logger);
    } else {
      LogStatus(_logger, status);
    }
    return status;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Every live instance stamps collective applies: applies created from now on stamp the records they reach (#3028). This is one-way")]
  static partial void LogOpened(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Collective stamping gate: {Status}")]
  static partial void LogStatus(ILogger logger, string status);
}
