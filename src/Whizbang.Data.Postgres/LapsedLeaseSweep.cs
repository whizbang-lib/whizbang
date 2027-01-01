// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Runs the safety sweep (<c>wh_release_lapsed_leases</c>, migration 1140, #2958) on an open connection and rings the
/// doorbells it queued for the instances that may now claim what it released. It also finishes the intake rewrite of a flip
/// that was left unfinished, and the re-stamps the sweep asked for (<see cref="IntakeRewrite"/>, #3004, #3440). Shared by both coordinators, so the two
/// drivers sweep and ring alike.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HolderReleaseCoordinatorTests.cs:ReleaseLapsedLeases_ThroughTheCoordinator_ReleasesTheStray_AndTheOwnerHearsItAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHolderReleaseTests.cs:ReleaseLapsedLeases_ThroughTheCoordinator_ReleasesTheStray_AndTheOwnerHearsItAsync</tests>
internal static class LapsedLeaseSweep {
  /// <summary>The sweep's function.</summary>
  public const string FUNCTION_NAME = "wh_release_lapsed_leases";

  /// <summary>Sweeps once and rings what the sweep queued.</summary>
  /// <param name="connection">An open connection to the service's database, outside any caller transaction.</param>
  /// <param name="functionName">The sweep's function, qualified with the service's schema when it has one.</param>
  /// <param name="ringFunctionName">The ring function (<see cref="DoorbellRinger.FUNCTION_NAME"/>), qualified the same way.</param>
  /// <param name="finishFunctionName">The rewrite function (<see cref="IntakeRewrite.FUNCTION_NAME"/>), qualified the same way.</param>
  /// <param name="grace">How long a lease must have been over before it is released.</param>
  /// <param name="logger">Logs a failed ring.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>How many work rows the sweep released.</returns>
  public static async Task<int> RunAsync(
      NpgsqlConnection connection, string functionName, string ringFunctionName, string finishFunctionName, TimeSpan grace, ILogger? logger,
      CancellationToken cancellationToken) {
    using var doorbells = DoorbellRinger.Watch(connection);
    int released;
    await using (var command = new WhizbangNpgsqlCommand($"SELECT {functionName}($1)", connection)) {
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = grace });
      released = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }
    _ = await IntakeRewrite.FinishAsync(connection, finishFunctionName, logger, cancellationToken).ConfigureAwait(false);
    await doorbells.RingIfQueuedAsync(ringFunctionName, logger, cancellationToken).ConfigureAwait(false);
    return released;
  }
}
