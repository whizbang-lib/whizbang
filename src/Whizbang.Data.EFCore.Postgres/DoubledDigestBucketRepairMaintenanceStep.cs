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
/// <see cref="DoubledDigestBucketRepairOptions.MaxRepairsPerCycle"/> marked buckets. Once the walk is done and nothing is
/// marked, a cycle costs a keyed read and two empty statements.
/// </remarks>
/// <param name="dbContextType">The DbContext whose schema the digests live in.</param>
/// <param name="logger">Optional logger.</param>
/// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs</tests>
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
      _ = await DoubledDigestBucketRepair.RunAsync(
        (NpgsqlConnection)context.Database.GetDbConnection(), quotedSchema, options.ScanStreamsPerCycle, options.MaxRepairsPerCycle,
        logger, services.GetService<StreamIntegrityMetrics>(), cancellationToken).ConfigureAwait(false);
    } finally {
      await context.Database.CloseConnectionAsync().ConfigureAwait(false);
    }
  }
}
