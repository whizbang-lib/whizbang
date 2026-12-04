// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that closes the read contract window (#2773). A rolling deploy that brings in read contracts
/// leaves every read model's name a plain view of its store, writable, because an earlier release still running writes
/// that name. Each cycle this step asks <c>wh_close_read_contract_window</c>, which closes the window once every live
/// instance's heartbeat says it reads contracts (<see cref="Whizbang.Core.Messaging.HeartbeatRequest.READ_CONTRACT_LEVEL"/>):
/// a shared vector model's contract then reads its vector table, and every contract refuses writes. One-way.
/// </summary>
/// <remarks>The schema pass asks the same question at its end, so a deployment with nothing older running closes it
/// there; this step closes it for the deployment that had to wait.</remarks>
/// <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadContractWindowStepTests.cs:Step_IsNamed_KeepsTheWindowOpenWhileAnEarlierReleaseIsLive_AndClosesItOnceItIsGoneAsync</tests>
public sealed partial class ReadContractWindowStep : IMaintenanceStep {
  /// <summary>The status the window returns from the call that closed it.</summary>
  public const string CLOSED_NOW = "closed now";

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs the cycle that closes the window, and an open window at debug level.</param>
  public ReadContractWindowStep(ILogger<ReadContractWindowStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static ReadContractWindowStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new ReadContractWindowStep(
      services.GetService<ILogger<ReadContractWindowStep>>() ?? NullLogger<ReadContractWindowStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "read-contract-window";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await CloseAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Asks the window to close, and says what it answered.</summary>
  /// <param name="services">The maintenance cycle's services; the database is reached through
  /// <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns><c>closed</c>, <c>closed now</c>, or <c>open (...)</c> with the count.</returns>
  public async Task<string> CloseAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = services.GetRequiredService<PostgresArchiveConnection>();
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new NpgsqlCommand($"SELECT {prefix}wh_close_read_contract_window()", connection);
    var status = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    if (status == CLOSED_NOW) {
      LogClosed(_logger);
    } else {
      LogStatus(_logger, status);
    }
    return status;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Every live instance reads read contracts: each read model's name now reads its rows wherever they are stored, and refuses writes. This is one-way")]
  static partial void LogClosed(ILogger logger);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Read contract window: {Status}")]
  static partial void LogStatus(ILogger logger, string status);
}
