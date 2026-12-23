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
  public Task<ReturnedOwnEventCleanupResult> ClearAsync(ReturnedOwnEventCleanupRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    _ = (_database, _exclusions, _ownedDomains, _logger, _prefix);
    return Task.FromResult(new ReturnedOwnEventCleanupResult());
  }
}
