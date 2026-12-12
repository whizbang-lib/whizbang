// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>How far a perspective table's key migration to <c>(id, deleted_id)</c> has come (#3063).</summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
public enum PerspectiveLifeKeyStage : short {
  /// <summary>Nothing done yet.</summary>
  Pending = 0,

  /// <summary><c>deleted_id</c> and <c>deleted_at</c> are on the table, with their checks not yet validated.</summary>
  ColumnsAdded = 1,

  /// <summary>The unique index on <c>(id, deleted_id)</c> is built and valid.</summary>
  IndexBuilt = 2,

  /// <summary>The checks are validated against every row.</summary>
  Validated = 3,

  /// <summary>The primary key is <c>(id, deleted_id)</c>: a stream can hold a live record and deleted ones.</summary>
  Swapped = 4,
}

/// <summary>
/// The stepped key migration of a perspective table (#3063): the names it uses and the step it runs. See
/// <see cref="PerspectiveLifeKeyMigrationStep"/>.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
public static class PerspectiveLifeKeyMigration {
  /// <summary>The unique index on <c>(id, deleted_id)</c> the step builds and the primary key is swapped onto.</summary>
  /// <param name="table">The perspective table, unqualified.</param>
  /// <returns>The index name, within PostgreSQL's identifier limit.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:AnInterruptedIndexBuild_IsDroppedAndBuiltAgainAsync</tests>
  public static string IndexName(string table) => throw new NotImplementedException();
}

/// <summary>
/// The maintenance step that migrates perspective tables an earlier release created to the <c>(id, deleted_id)</c> key
/// (#3063), one bounded step per table per cycle.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs</tests>
public sealed partial class PerspectiveLifeKeyMigrationStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each table's progress.</param>
  public PerspectiveLifeKeyMigrationStep(ILogger<PerspectiveLifeKeyMigrationStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static PerspectiveLifeKeyMigrationStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PerspectiveLifeKeyMigrationStep(
      services.GetService<ILogger<PerspectiveLifeKeyMigrationStep>>() ?? NullLogger<PerspectiveLifeKeyMigrationStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "perspective-life-keys";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) => throw new NotImplementedException(_logger.ToString());

  /// <summary>
  /// Runs the next bounded step of <paramref name="table"/>'s key migration and says where it stands: add the columns
  /// and their checks, build the unique index concurrently (dropping an invalid one an interrupted build left), validate
  /// the checks, then, once no instance of an earlier release is live, swap the primary key onto the index.
  /// </summary>
  /// <param name="services">The services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="table">The perspective table, unqualified.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The stage the table has reached.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:AnEarlierReleasesTable_IsSteppedToTheLivesKey_WhileThatReleaseKeepsWritingAsync</tests>
  public static Task<PerspectiveLifeKeyStage> StepTableAsync(IServiceProvider services, string table, CancellationToken cancellationToken) =>
    throw new NotImplementedException();
}

/// <summary>
/// The maintenance step that opens the perspective lives gate (#3063): it latches <c>wh_settings</c>
/// <c>perspective_lives</c> once at least one instance is live and every live instance's heartbeat says it keeps
/// perspective lives. Until then a write that moves a record between lives is held, because an earlier release would
/// update a deleted record as if it were live; and no table's primary key is swapped.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:BeforeTheGateOpens_ADelete_IsHeld_AndLandsOnceItOpensAsync</tests>
public sealed partial class PerspectiveLivesGateStep : IMaintenanceStep {
  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs the cycle that opens the gate.</param>
  public PerspectiveLivesGateStep(ILogger<PerspectiveLivesGateStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <inheritdoc />
  public string Name => "perspective-lives-gate";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) => throw new NotImplementedException(_logger.ToString());

  /// <summary>Asks the gate to open and says what it answered.</summary>
  /// <param name="services">The services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the gate answered.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:BeforeTheGateOpens_ADelete_IsHeld_AndLandsOnceItOpensAsync</tests>
  public Task<string> OpenAsync(IServiceProvider services, CancellationToken cancellationToken) => throw new NotImplementedException(_logger.ToString());
}

/// <summary>
/// The one-time backfill of a model's pre-upgrade deletion marker (#3063): for each table whose model declares
/// <c>[SoftDeleteMarker]</c> and has not been backfilled, every live record whose marker says deleted is moved aside as a
/// deleted record, keyed by the last event it applied and dated at that event's business time, and the table is recorded
/// as backfilled.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
public static class PerspectiveSoftDeleteBackfill {
  /// <summary>Backfills every declared marker not yet backfilled.</summary>
  /// <param name="services">The services; the database is reached through <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The number of records moved aside.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
  public static Task<long> RunAsync(IServiceProvider services, CancellationToken cancellationToken) => throw new NotImplementedException();
}
