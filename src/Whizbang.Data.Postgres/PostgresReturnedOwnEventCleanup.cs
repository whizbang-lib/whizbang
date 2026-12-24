// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

namespace Whizbang.Data.Postgres;

/// <summary>
/// <see cref="IReturnedOwnEventCleanup"/> over the service's own Postgres store (#3246), for both drivers. The own types are
/// the stored type names (read a type at a time from the type-led index, as the misattributed-origin correction reads them)
/// whose namespace this service owns (<see cref="ReturnedOwnEvents.IsOwnType"/>); the cleanup is an
/// <see cref="IIntegrityExclusions"/> request selecting the received events of those types: a dry run unless asked to
/// apply, and otherwise queued for <see cref="IntegrityExclusionStep"/>, so it goes through the exclusion path's bounded
/// batches, audit log and reversal. The selection never picks an event of this service's own lane.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReturnedOwnEventCleanupApiTests.cs</tests>
public sealed partial class PostgresReturnedOwnEventCleanup : IReturnedOwnEventCleanup {
  private readonly PostgresArchiveConnection _database;
  private readonly IIntegrityExclusions _exclusions;
  private readonly IReadOnlyCollection<string> _ownedDomains;
  private readonly ILogger _logger;
  private readonly string _prefix;

  /// <summary>Creates the cleanup over the service's store.</summary>
  /// <param name="database">How to reach the store.</param>
  /// <param name="exclusions">The exclusion path the cleanup goes through.</param>
  /// <param name="ownedDomains">This service's owned domains (<see cref="RoutingOptions.OwnedDomains"/>).</param>
  /// <param name="logger">Logs each cleanup.</param>
  /// <exception cref="ArgumentNullException">Thrown when any argument is null.</exception>
  public PostgresReturnedOwnEventCleanup(PostgresArchiveConnection database, IIntegrityExclusions exclusions,
      IReadOnlyCollection<string> ownedDomains, ILogger logger) {
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(exclusions);
    ArgumentNullException.ThrowIfNull(ownedDomains);
    ArgumentNullException.ThrowIfNull(logger);
    _database = database;
    _exclusions = exclusions;
    _ownedDomains = ownedDomains;
    _logger = logger;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>Builds the cleanup from a host's services, as both drivers register it.</summary>
  /// <param name="services">The host's services; the store connection and the exclusions are required, the owned domains
  /// come from <see cref="RoutingOptions"/>.</param>
  /// <returns>The cleanup.</returns>
  /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is null.</exception>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReturnedOwnEventCleanupApiTests.cs:ThePostgresDriver_RegistersTheCleanupAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReturnedOwnEventCleanupApiTests.cs:FromServices_ReadsTheHostsOwnedDomains_AndLogsToTheHostsLoggerAsync</tests>
  public static PostgresReturnedOwnEventCleanup FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PostgresReturnedOwnEventCleanup(
      services.GetRequiredService<PostgresArchiveConnection>(),
      services.GetRequiredService<IIntegrityExclusions>(),
      services.GetService<IOptions<RoutingOptions>>()?.Value.OwnedDomains ?? new HashSet<string>(),
      services.GetService<ILogger<PostgresReturnedOwnEventCleanup>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public async Task<ReturnedOwnEventCleanupResult> ClearAsync(ReturnedOwnEventCleanupRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    PostgresIntegrityExclusions.RequireWhoAndWhy(request.Reason, request.RequestedBy);
    var ownTypes = await _ownTypesAsync(cancellationToken).ConfigureAwait(false);
    if (ownTypes.Count == 0) {
      // Nothing to select by: a selection with no types would name every type, never none.
      LogNothingToSelect(_logger, request.RequestedBy, _ownedDomains.Count);
      return new ReturnedOwnEventCleanupResult();
    }
    var result = await _exclusions.ExcludeAsync(new IntegrityExclusionRequest {
      Reason = request.Reason,
      RequestedBy = request.RequestedBy,
      DryRun = !request.Apply,
      Selection = new IntegrityExclusionSelection { OriginServiceId = request.OriginServiceId, EventTypes = ownTypes },
    }, cancellationToken).ConfigureAwait(false);
    if (request.Apply) {
      LogQueued(_logger, request.OriginServiceId, ownTypes.Count, request.RequestedBy, request.Reason, result.RequestId);
    } else {
      var wouldExclude = result.Outcomes.Where(o => o.Outcome == "marked").Sum(o => o.Count);
      LogReported(_logger, wouldExclude, request.OriginServiceId, ownTypes.Count, request.RequestedBy, result.Capped);
    }
    return new ReturnedOwnEventCleanupResult {
      OwnTypes = ownTypes,
      Applied = request.Apply,
      RequestId = result.RequestId,
      Capped = result.Capped,
      Outcomes = result.Outcomes,
    };
  }

  // The stored type names whose namespace this service owns, in order. The store's types are read a type at a time from
  // the type-led index, so the read costs the number of types whatever the store's size.
  private async Task<List<string>> _ownTypesAsync(CancellationToken cancellationToken) {
    if (_ownedDomains.Count == 0) {
      return [];
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var stored = await MisattributedOriginCorrectionStep.LocalLaneTypesAsync(connection, _prefix, cancellationToken).ConfigureAwait(false);
    return [.. stored.Where(t => ReturnedOwnEvents.IsOwnType(t, _ownedDomains)).Order(StringComparer.Ordinal)];
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Returned own event cleanup queued as integrity exclusion request {RequestId} (origin {OriginServiceId}, {TypeCount} " +
              "own type(s)), asked by '{RequestedBy}': {Reason}. The maintenance step excludes this service's own events stored " +
              "as received from another service in bounded batches; unexclude by the request id to reverse it (#3246)")]
  static partial void LogQueued(ILogger logger, Guid? originServiceId, int typeCount, string requestedBy, string reason, Guid? requestId);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Returned own event cleanup report (origin {OriginServiceId}, {TypeCount} own type(s)), asked by '{RequestedBy}': " +
              "{Count} event(s) of this service's own types stored as received from another service would be excluded " +
              "(capped: {Capped}); nothing was changed. Apply it to exclude them (#3246)")]
  static partial void LogReported(ILogger logger, int count, Guid? originServiceId, int typeCount, string requestedBy, bool capped);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Returned own event cleanup asked by '{RequestedBy}' selected nothing: this service owns {DomainCount} domain(s) " +
              "and the store holds none of their types (#3246)")]
  static partial void LogNothingToSelect(ILogger logger, string requestedBy, int domainCount);
}
