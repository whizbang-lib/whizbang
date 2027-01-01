// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Carries the open recapture and legacy settling passes forward (#3028 addendum A.6, D5): each cycle moves every open pass
/// on by at most <see cref="CollectiveDefaults.MaxBatchesPerCycle"/> pages of <see cref="CollectiveDefaults.RecaptureBatchSize"/>
/// records, and closes a recapture whose rewinds have run. A pass an operator started, and one a crash interrupted, so
/// completes without anyone asking again. A cycle with no open pass reads one small table each and does nothing else.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs:AnInterruptedPass_IsResumedAndClosedByTheMaintenanceStep_ACycleAtATimeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveLegacySettlingTests.cs:AnInterruptedPass_IsResumedByTheMaintenanceStep_ACycleAtATimeAsync</tests>
public sealed class CollectiveOpenPassesStep : IMaintenanceStep {
  /// <inheritdoc/>
  public string Name => "collective-open-passes";

  /// <inheritdoc/>
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    var services = context.Services;
    var database = PostgresArchiveConnection.For(services);
    _ = await new CollectiveRecapture(services, database, services.GetCollectiveApplyEntries())
      .ContinueOpenPassesAsync(context.CancellationToken).ConfigureAwait(false);
    _ = await new CollectiveLegacySettling(services, database).ContinueOpenPassesAsync(context.CancellationToken).ConfigureAwait(false);
  }
}
