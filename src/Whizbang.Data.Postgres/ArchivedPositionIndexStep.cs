// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The maintenance step that keeps the positions of events archived to an object store before the archive kept them
/// (#2701, migration 800). An archive written by this release records each archived event's position in the transaction
/// that moves it into an object, so the origin-position answer (<c>wh_origin_positions_of</c>) still places it. An object
/// an earlier release wrote, or one an instance of the previous release writes during a rolling deploy, has no such
/// record: each cycle this step reads those objects through the registered <see cref="PostgresObjectArchiveStore"/> in
/// batches of <see cref="ArchivedPositionIndexOptions.BatchSize"/> (<c>Whizbang:StreamIntegrity:ArchivedPositionIndex:BatchSize</c>,
/// default <see cref="BATCH_SIZE"/>) and records their positions
/// (<see cref="PostgresObjectArchiveStore.IndexArchivedPositionsAsync"/>), batch after batch until nothing is left, the
/// walk reached the end of its pass, or <see cref="ArchivedPositionIndexOptions.MaxCycleDuration"/> (default 10 seconds,
/// measured on the host's <see cref="TimeProvider"/>) is spent; the next cycle continues where it stopped (#2708). An object that cannot be read is counted, left
/// unindexed and read again on a later lap, without holding back the objects after it. With the table store registered it
/// does nothing: that archive keeps its events, positions included, in the database. The same reads record the received
/// events an object listed before migration 908 holds without an origin position, so the position fill places them into
/// their windows (#2727); after each cycle the objects left to read are reported on
/// <see cref="ArchiveSweepMetrics.PositionIndexObjectsRemaining"/>.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-without-a-position-are-placed</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Step_ReportsTheObjectsLeftToRead_AndNothingBeforeItMeasuredAsync</tests>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_IndexesThroughTheRegisteredCoordinator_AndDoesNothingWithTheTableStoreAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_OneCycle_ReadsBatchAfterBatchUntilCaughtUp_AndTheOriginPlacesEveryEventAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_ACycleThatSpentItsBudget_Stops_AndTheNextCycleContinuesFromTheCursorAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_AllUnreadable_EndsTheCycleAfterOnePass_CountingEachOnceAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_CanceledBetweenBatches_StopsTheCycleAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_WithoutOptionsRegistered_ReadsTheDefaultBatchAsync</tests>
public sealed partial class ArchivedPositionIndexStep : IMaintenanceStep {
  /// <summary>
  /// The most objects one read of the walk lists when <see cref="ArchivedPositionIndexOptions.BatchSize"/> is not
  /// configured. Each object holds at most the store's chunk size of events; a cycle takes as many reads as its time budget
  /// allows.
  /// </summary>
  public const int BATCH_SIZE = 20;

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each cycle that indexed an object.</param>
  public ArchivedPositionIndexStep(ILogger<ArchivedPositionIndexStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>
  /// Builds the step from a host's services, as both drivers register it, logging to the host's logger when it has
  /// logging and discarding the log when it has none.
  /// </summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_FromServices_UsesTheRegisteredLoggerOrNoneAsync</tests>
  public static ArchivedPositionIndexStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new ArchivedPositionIndexStep(
      services.GetService<ILogger<ArchivedPositionIndexStep>>() ?? NullLogger<ArchivedPositionIndexStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "archived-position-index";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.GetService<IArchiveStore>() is not PostgresObjectArchiveStore coordinator) {
      return;
    }
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value.ArchivedPositionIndex ?? new ArchivedPositionIndexOptions();
    // #2708: batch after batch, each bounded, until the walk ends its pass (nothing left, or every remaining object read
    // once this cycle, so unreadable ones are not looped on) or the cycle's budget is spent; the next cycle continues there.
    var clock = coordinator.Clock;
    var started = clock.GetTimestamp();
    var indexed = 0;
    var batches = 0;
    bool passEnded;
    do {
      cancellationToken.ThrowIfCancellationRequested();
      (var batchIndexed, passEnded) = await coordinator.IndexArchivedPositionsBatchAsync(options.BatchSize, cancellationToken).ConfigureAwait(false);
      indexed += batchIndexed;
      batches++;
    } while (!passEnded && clock.GetElapsedTime(started) < options.MaxCycleDuration);
    // #2727: what is left, for the remaining gauge and the log.
    var remaining = await coordinator.CountObjectsToIndexAsync(cancellationToken).ConfigureAwait(false);
    coordinator.Metrics?.RecordObjectsRemaining(remaining);
    if (indexed > 0) {
      LogIndexed(_logger, indexed, batches, passEnded, remaining);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Read back {Objects} archived object(s) written before the archive kept their events' positions or recorded their carried received events, so those can still be placed, in {Batches} read(s); pass ended: {PassEnded}; {Remaining} object(s) left to read (#2701, #2708, #2727)")]
  static partial void LogIndexed(ILogger logger, int objects, int batches, bool passEnded, long remaining);
}
