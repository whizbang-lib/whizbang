// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Goes on with the intake-owner rewrite of a partition flip (<c>wh_finish_intake_rewrites</c>, migration 1713, #3004).
/// The flip rewrites one bounded batch of its rows in its own transaction and waits for none; the rest follows here, each
/// batch a transaction of its own, so a large flip never holds thousands of rows at once. Shared by both coordinators and
/// the assigner's store.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:AcknowledgeHandover_ThroughTheCoordinator_FinishesTheRewriteOfALargeFlipAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:AFlipLeftUnfinished_IsFinishedByTheSafetySweep_ThroughTheCoordinatorAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperHolderReleaseTests.cs:AcknowledgeHandover_ThroughTheCoordinator_FinishesTheRewriteOfALargeFlipAsync</tests>
internal static partial class IntakeRewrite {
  /// <summary>The function that rewrites one batch.</summary>
  public const string FUNCTION_NAME = "wh_finish_intake_rewrites";

  /// <summary>Rewrites batch after batch until a call rewrites nothing.</summary>
  /// <remarks>
  /// The flip is committed by now, and the database records that its rewrite is unfinished, so a failure here loses
  /// nothing: it is logged, and the next safety sweep goes on with it.
  /// </remarks>
  /// <param name="connection">An open connection to the service's database, outside any caller transaction.</param>
  /// <param name="functionName">The function, qualified with the service's schema when it has one.</param>
  /// <param name="logger">Logs a batch that failed.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>How many rows were rewritten.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BulkWriterLockOrderSqlTests.cs:FinishingARewrite_ThatFails_IsLogged_AndLeavesTheFlipToTheNextSweepAsync</tests>
  public static async Task<int> FinishAsync(
      NpgsqlConnection connection, string functionName, ILogger? logger, CancellationToken cancellationToken) {
    var total = 0;
    try {
      await using var command = new WhizbangNpgsqlCommand($"SELECT {functionName}()", connection);
      int rewritten;
      do {
        rewritten = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        total += rewritten;
      } while (rewritten > 0);
    } catch (NpgsqlException ex) {
      if (logger is not null) {
        LogRewriteUnfinished(logger, ex, total);
      }
    }
    return total;
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "The intake-owner rewrite of a partition flip stopped after {Rewritten} rows; the next safety sweep goes on with it")]
  private static partial void LogRewriteUnfinished(ILogger logger, Exception ex, int rewritten);
}
