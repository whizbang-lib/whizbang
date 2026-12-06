// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Workers;

namespace Whizbang.Core.Archival;

/// <summary>
/// The maintenance step that keeps an archive's replicas whole (#2870): each cycle runs one budgeted repair
/// (<see cref="IArchiveReplicaCoordinator.RepairReplicasAsync"/>), which copies the objects a configured location lacks
/// from a verified copy elsewhere, re-copies one that failed its check, backfills a replica added after archiving ran,
/// and marks it in sync once it holds every object. It runs in the maintenance cycle, so under the maintainer duty when
/// role assignment manages it. With no coordinator, or no replicas, it does nothing.
/// </summary>
/// <param name="coordinator">The archive coordinator, or <see langword="null"/> for none.</param>
/// <docs>fundamentals/events/archive-store#repairing-replicas</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/ArchiveReplicaContractTests.cs:RepairStep_RunsOneBudgetedRepairPerCycle_AndWithoutACoordinatorDoesNothingAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs</tests>
public sealed class ArchiveReplicaRepairStep(IArchiveReplicaCoordinator? coordinator) : IMaintenanceStep {
  private readonly IArchiveReplicaCoordinator? _coordinator = coordinator;

  /// <inheritdoc />
  public string Name => "archive-replica-repair";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    if (_coordinator is null) {
      return;
    }
    _ = await _coordinator.RepairReplicasAsync(cancellationToken).ConfigureAwait(false);
  }
}
