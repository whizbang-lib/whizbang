// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The maintenance step that repairs digest buckets a restore before migration 1255 counted twice (#3072); see
/// <see cref="DoubledDigestBucketRepair"/>.
/// </summary>
/// <remarks>
/// Each cycle carries the walk that finds them on from the cursor the upgrade left, a slice of
/// <see cref="DoubledDigestBucketRepairOptions.ScanStreamsPerCycle"/> streams, and repairs at most
/// <see cref="DoubledDigestBucketRepairOptions.MaxRepairsPerCycle"/> marked buckets. Then the removed-row work
/// (<see cref="RemovedRowGiveBack"/>, #3074) walks the groups something was removed from until their removed rows reach
/// <see cref="DoubledDigestBucketRepairOptions.RemovedRowCheckRowsPerCycle"/> (#3237) or it has run for
/// <see cref="DoubledDigestBucketRepairOptions.RemovedRowCheckMaxDuration"/> (#3312), and gives back and rebuilds at most
/// <see cref="DoubledDigestBucketRepairOptions.GroupsPerCycle"/> groups each. Once both walks are done and nothing is marked, recorded or queued, a cycle costs a few
/// keyed reads and empty statements.
/// </remarks>
/// <param name="dbContextType">The DbContext whose schema the digests live in.</param>
/// <param name="logger">Optional logger.</param>
/// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs</tests>
public sealed class DoubledDigestBucketRepairMaintenanceStep(
    Type dbContextType, ILogger<DoubledDigestBucketRepairMaintenanceStep>? logger = null) : IMaintenanceStep {

  private readonly Type _dbContextType = dbContextType ?? throw new ArgumentNullException(nameof(dbContextType));

  /// <inheritdoc />
  public string Name => "doubled-digest-bucket-repair";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    var context = (DbContext)services.GetRequiredService(_dbContextType);
    var quotedSchema = PgIdentifier.Quote(EFCoreWorkCoordinator<DbContext>.ResolveSchema(context.Model, typeof(OutboxRecord), null));
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value.DoubledDigestBucketRepair
      ?? new DoubledDigestBucketRepairOptions();

    await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    try {
      var connection = (NpgsqlConnection)context.Database.GetDbConnection();
      var metrics = services.GetService<StreamIntegrityMetrics>();
      _ = await DoubledDigestBucketRepair.RunAsync(
        connection, quotedSchema, options.ScanStreamsPerCycle, options.MaxRepairsPerCycle, logger, metrics, cancellationToken)
        .ConfigureAwait(false);
      // #3074: the events the bucket repair recorded are given back where their cut put them, a group the database cannot
      // decide is rebuilt from its archive, and every group whose removed counts have no event behind them is reported.
      // #3237: the walk is paced by the removed rows it checks, the give-back and the rebuild by groups.
      // #3312: and by time, on the host's clock.
      _ = await RemovedRowGiveBack.RunAsync(
        connection, quotedSchema, options, services.GetService<TimeProvider>() ?? TimeProvider.System, logger, metrics, cancellationToken)
        .ConfigureAwait(false);
    } finally {
      await context.Database.CloseConnectionAsync().ConfigureAwait(false);
    }
  }
}
