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
/// record: each cycle this step reads up to <see cref="ArchivedPositionIndexOptions.BatchSize"/>
/// (<c>Whizbang:StreamIntegrity:ArchivedPositionIndex:BatchSize</c>, default <see cref="BATCH_SIZE"/>, #2708) of those
/// objects through the registered <see cref="PostgresObjectArchiveStore"/> and records their positions
/// (<see cref="PostgresObjectArchiveStore.IndexArchivedPositionsAsync"/>). An object that cannot be read is counted, left
/// unindexed and read again on a later lap, without holding back the objects after it. With the table store registered it
/// does nothing: that archive keeps its events, positions included, in the database.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_IndexesThroughTheRegisteredCoordinator_AndDoesNothingWithTheTableStoreAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_ReadsAtMostTheConfiguredBatchPerCycle_AndOnceCaughtUpTheOriginPlacesEveryEventAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Step_WithoutOptionsRegistered_ReadsTheDefaultBatchAsync</tests>
public sealed partial class ArchivedPositionIndexStep : IMaintenanceStep {
  /// <summary>
  /// The most objects one cycle reads when <see cref="ArchivedPositionIndexOptions.BatchSize"/> is not configured. Each
  /// object holds at most the store's chunk size of events, so an archive written before the index existed is indexed over
  /// several cycles rather than in one long run of storage reads.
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
  public async Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.GetService<IArchiveStore>() is not PostgresObjectArchiveStore coordinator) {
      return;
    }
    var batchSize = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value.ArchivedPositionIndex.BatchSize ?? BATCH_SIZE;
    var indexed = await coordinator.IndexArchivedPositionsAsync(batchSize, cancellationToken).ConfigureAwait(false);
    if (indexed > 0) {
      LogIndexed(_logger, indexed);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Recorded the event positions of {Objects} archived object(s) written before the archive kept them, so their origin can still place them (#2701)")]
  static partial void LogIndexed(ILogger logger, int objects);
}
