// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Runs <see cref="ArchiveReplicaBackfillCommand"/> (#2870): pauses or starts the filling of the archive locations the
/// command names, for the whole fleet. On a start, the instance holding the maintainer duty runs one repair at once rather
/// than waiting for its next maintenance cycle; any other instance leaves the repair to it. A service whose archive has no
/// replicas does nothing.
/// </summary>
/// <remarks>
/// A built-in receptor lives in a driver assembly, not in Whizbang.Core, and is registered at runtime by its registrar at
/// the three stages a receptor without <c>[FireAt]</c> uses, so the command runs whether it is dispatched locally or
/// received. Both Postgres drivers register it through <c>AddWhizbangArchiveReplicas</c>.
/// </remarks>
/// <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:BackfillCommand_PausesAndStartsTheNamedReplica_AndAStartRepairsAtOnceAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:BackfillCommand_OnAnInstanceWhoseTurnItIsNot_StartsTheReplica_AndLeavesTheRepairToTheMaintainerAsync</tests>
public sealed partial class ArchiveReplicaBackfillReceptor : IReceptor<ArchiveReplicaBackfillCommand> {
  private readonly IServiceProvider _services;
  private readonly ILogger<ArchiveReplicaBackfillReceptor> _logger;

  /// <summary>Creates the receptor over the container that holds the archive store.</summary>
  /// <param name="services">The root service provider; the archive store is a singleton.</param>
  /// <param name="logger">Where the outcome is written.</param>
  public ArchiveReplicaBackfillReceptor(IServiceProvider services, ILogger<ArchiveReplicaBackfillReceptor> logger) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(logger);
    _services = services;
    _logger = logger;
  }

  /// <inheritdoc />
  public async ValueTask HandleAsync(ArchiveReplicaBackfillCommand message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    if (_services.GetService<IArchiveStore>() is not IArchiveReplicaCoordinator { Replicas.Count: > 0 } coordinator) {
      LogNoReplicas(_logger, message.Action);
      return;
    }
    var pause = message.Action == ArchiveReplicaBackfillAction.Pause;
    var changed = await coordinator.SetReplicaBackfillPausedAsync(pause, message.Matches, cancellationToken).ConfigureAwait(false);
    LogChanged(_logger, message.Action, changed);
    // The repair is the maintainer's duty, as every maintenance step's is: only its holder starts one now, so two
    // instances never copy onto the same location at once. Any other instance leaves it to the holder's next cycle.
    if (!pause && Whizbang.Core.Startup.MaintainerDuty.IsThisInstancesTurn(_services)) {
      _ = await coordinator.RepairReplicasAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
    Message = "Archive replica backfill {Action} skipped: this service's archive has no replicas")]
  private static partial void LogNoReplicas(ILogger logger, ArchiveReplicaBackfillAction action);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Archive replica backfill {Action}: {Changed} location(s) changed")]
  private static partial void LogChanged(ILogger logger, ArchiveReplicaBackfillAction action, int changed);
}

/// <summary>
/// Registers <see cref="ArchiveReplicaBackfillReceptor"/> with the receptor registry at startup, at the three stages a
/// receptor without <c>[FireAt]</c> uses. In-memory registration only; it touches no database.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The registrar never logs. It receives the logger for the receptor it constructs and hands it straight over, so the category names the type that actually writes the entries.")]
internal sealed class ArchiveReplicaBackfillReceptorRegistrar(
    IServiceProvider services,
    ILogger<ArchiveReplicaBackfillReceptor> receptorLogger) : IHostedService {

  public Task StartAsync(CancellationToken cancellationToken) {
    var registry = services.GetService<IReceptorRegistry>();
    // INullDefault, not null: registering into the turnkey null registry throws by design.
    if (registry is null or INullDefault) {
      return Task.CompletedTask;
    }
    var receptor = new ArchiveReplicaBackfillReceptor(services, receptorLogger);
    registry.Register<ArchiveReplicaBackfillCommand>(receptor, LifecycleStage.LocalImmediateInline);
    registry.Register<ArchiveReplicaBackfillCommand>(receptor, LifecycleStage.PreOutboxInline);
    registry.Register<ArchiveReplicaBackfillCommand>(receptor, LifecycleStage.PostInboxInline);
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The archive replicas' registration both Postgres drivers make (#2870): the maintenance step that repairs and backfills
/// the replicas, and the registrar of the backfill command's receptor. A host never registers either itself.
/// </summary>
internal static class ArchiveReplicaRegistration {
  /// <summary>Registers the replica repair step and the backfill command's receptor. Idempotent.</summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  internal static IServiceCollection AddWhizbangArchiveReplicas(this IServiceCollection services) {
    // A factory, not a type: naming the constructor keeps activation free of reflection. The archive store is built only
    // when the selection has replicas, so a service without them never builds it to resolve its maintenance steps.
    services.TryAddEnumerable(ServiceDescriptor.Scoped<IMaintenanceStep, ArchiveReplicaRepairStep>(
      sp => new ArchiveReplicaRepairStep(ArchiveObjectStoreSelection.ResolveReplicas(sp).Count > 0
        ? sp.GetService<IArchiveStore>() as IArchiveReplicaCoordinator
        : null)));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ArchiveReplicaBackfillReceptorRegistrar>(sp =>
      new ArchiveReplicaBackfillReceptorRegistrar(sp, sp.GetRequiredService<ILogger<ArchiveReplicaBackfillReceptor>>())));
    return services;
  }
}
