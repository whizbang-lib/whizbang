// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// The Dapper driver's share of the shared schema initializer: wait for the database, elect one migrator through the
/// shared election (#2561), migrate on that instance under the schema lock, and on every other instance wait for it;
/// then probe that the schema the stores need is there.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddWhizbangPostgres</c> only records this runner; nothing here runs until the host starts, so registration
/// never blocks on the network and the run has the container: the instance identity, the configuration, a logger.
/// </para>
/// <para>
/// The election is <see cref="MigratorElection"/>, the one the EF Core driver's generated initializer runs: the
/// bootstrap closure, the registration, the vote, then the wait for the migrator or the takeover of one that died. A
/// waiter whose migrator finished runs no pass and takes no schema lock; it converges and serves. Nothing about the
/// election is fatal: an instance that could not be staged migrates under the schema lock, as before.
/// </para>
/// </remarks>
/// <param name="connectionString">The database.</param>
/// <param name="options">The connection retry settings the wait uses.</param>
/// <param name="createInitializer">Builds the initializer for one attempt.</param>
/// <param name="logger">Where the wait reports its retries.</param>
/// <param name="services">Where the stage reporter, the elector and the instance identity are registered; null holds no
/// election.</param>
/// <docs>operations/infrastructure/migrations#which-instance-migrates</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSchemaStartupTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperMigratorElectionTests.cs</tests>
internal sealed class DapperSchemaInitializationRunner(
    string connectionString,
    PostgresOptions options,
    Func<PostgresSchemaInitializer> createInitializer,
    ILogger<DapperSchemaInitializationRunner> logger,
    IServiceProvider? services = null) : ISchemaInitializationRunner {

  /// <inheritdoc />
  public async Task RunAsync(CancellationToken cancellationToken) {
    // #2620: refused before anything is read or applied, so a fan-out this host could never apply cannot start.
    if (FanOutRefusal(services) is { } refusal) {
      throw new InvalidOperationException(refusal);
    }
    // #1992: the host's one Assess verdict is this pass's input; a stand-down is refused before anything is applied.
    var assessment = await StartupVerdictBinding.ReadAsync(services, cancellationToken).ConfigureAwait(false);
    var retry = new PostgresConnectionRetry(options, logger);
    await retry.WaitForConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
    if (StartupVerdictBinding.IsCurrent(assessment)) {
      // Current: no schema lock and no pass; this instance registers and the schema converges, as on every start.
      await SchemaInitializationStages.SchemaCurrentAsync(services, cancellationToken).ConfigureAwait(false);
      if (assessment!.OverriddenReason is { } overridden) {
        // #2022: started past an incompatibility verdict. It serves the schema as it is: it registers and records the
        // override on its row, and converges nothing.
        await createInitializer().ServeAsItIsAsync(overridden, cancellationToken).ConfigureAwait(false);
        await _checkStrongIdDocumentGateAsync(cancellationToken).ConfigureAwait(false);
        return;
      }
      await _reportingStages(createInitializer()).ConvergeCurrentAsync(cancellationToken).ConfigureAwait(false);
      await _checkStrongIdDocumentGateAsync(cancellationToken).ConfigureAwait(false);
      return;
    }

    // #2553: W! first. A held application schema (stood down, or served as it is by its own override) is left as it is,
    // and the pass applies the W! migrations alone.
    var initializer = _reportingStages(createInitializer());
    initializer.ApplicationHeld = assessment?.HoldsApplication == true;
    var (schema, bootstrap) = await initializer.ElectionClosureAsync(cancellationToken).ConfigureAwait(false);
    var commandTimeout = SchemaCommandTimeout.Resolve(connectionString);

    // #2561: the duty this instance holds from the election until this method returns, renewed by its keepalive while
    // the pass reports progress (each committed file), and released when this method returns, however it returns.
    await using var duty = MigratorElection.CreateDuty(services, commandTimeout, logger);
    using var progress = StartupProgress.ReportTo(duty.NoteProgress);
    var election = new MigratorElectionRequest(
      () => new NpgsqlConnection(connectionString), schema, SchemaInitializationLockKey.Compute(schema), bootstrap,
      commandTimeout, (_, ct) => initializer.IsCurrentAsync(ct), assessment?.OverriddenReason);
    await MigratorElection.StageAsync(duty, election, services, logger, cancellationToken).ConfigureAwait(false);

    // #2122: a rollback Assess decided on runs on the instance doing the schema work, before the pass, so the pass
    // migrates from this version's point of view. A waiter whose migrator finished has neither to run.
    var migratedElsewhere = await MigratorElection.RunPreLockAsync(
      duty, election,
      async ct => {
        if (assessment?.Rollback is { } rollback) {
          await createInitializer().RollBackSchemaAsync(rollback, ct).ConfigureAwait(false);
        }
      },
      services, logger, cancellationToken).ConfigureAwait(false);

    if (migratedElsewhere) {
      await SchemaInitializationStages.MigrationNotNeededAsync(services, "another instance migrated the schema", cancellationToken)
        .ConfigureAwait(false);
      await initializer.ConvergeMigratedAsync(cancellationToken).ConfigureAwait(false);
    } else {
      // The migrator's pass marks its connection's backend as the duty's, so one long statement does not lose the role.
      initializer.MigratorGrant = duty.Grant;
      await initializer.InitializeSchemaAsync(cancellationToken).ConfigureAwait(false);
      if (assessment?.OverriddenReason is { } applicationAsItIs) {
        await initializer.RecordIncompatibilityOverrideAsync(applicationAsItIs, cancellationToken).ConfigureAwait(false);
      }
    }
    await retry.WaitForSchemaReadyAsync(connectionString, cancellationToken).ConfigureAwait(false);
    await _checkStrongIdDocumentGateAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Asks the schema's strong-id document gate, which sets the form this process writes a strongly-typed id in (#2518),
  /// as the Entity Framework driver's generated start does. Never fatal: a gate that cannot be asked holds the schema,
  /// so the process keeps the form every release reads until the maintenance cycle asks again.
  /// </summary>
  private async Task _checkStrongIdDocumentGateAsync(CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(connectionString);
    try {
      await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
      await StrongIdDocumentGate.CheckAsync(connection, "public", logger, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      StrongIdDocumentGate.HoldUnasked(connection.Database, "public");
      DapperSchemaInitializationRunnerLog.GateUnasked(logger, ex);
    }
  }

  /// <summary>
  /// The initializer, reporting the Migrate stage as its pass begins (#2579) and the Converge stage just before its
  /// managed-object reconcile (#2563), as the EF Core driver does, so a host watching the stages sees the same sequence
  /// on either driver.
  /// </summary>
  /// <summary>
  /// Why this host cannot start (#2620), or null: it declares a perspective fan-out, which reaches its rows through the
  /// perspective associations step and the perspective worker the EF Core Postgres driver provides. The Dapper driver
  /// provides neither, so a fan-out declared here would never change a row.
  /// </summary>
  /// <param name="services">The host's services, if any.</param>
  /// <returns>The refusal, or null.</returns>
  /// <docs>fundamentals/perspectives/multi-stream#how-a-fan-out-applies-live</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperFanOutRefusalTests.cs:ADapperHostThatDeclaresAFanOut_IsRefusedAtSchemaInitialization_BeforeItConnectsAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperFanOutRefusalTests.cs:ADapperHostWithNoFanOut_IsNotRefusedForOneAsync</tests>
  internal static string? FanOutRefusal(IServiceProvider? services) {
    var fanOuts = services?.GetPerspectiveFanOutEntries() ?? [];
    return fanOuts.Count == 0
      ? null
      : "Perspectives fan out to " + string.Join(", ", fanOuts.Select(f => TypeNameFormatter.ForLog(f.ModelType)).Distinct(StringComparer.Ordinal))
        + ", but a fan-out is routed by the perspective associations step and applied by the perspective worker, which the "
        + "EF Core Postgres driver provides (.WithEFCore<TDbContext>().WithDriver.Postgres) and the Dapper driver does not. "
        + "Run these perspectives on the EF Core driver, or remove the fan-outs.";
  }

  private PostgresSchemaInitializer _reportingStages(PostgresSchemaInitializer initializer) {
    initializer.Applying = (steps, ct) => SchemaInitializationStages.ApplyingAsync(services, steps, ct);
    initializer.Converging = ct => SchemaInitializationStages.ConvergingAsync(services, ct);
    // #2596: the Converge work reads the fleet-wide cap, the stage reporter and the clock from the host.
    initializer.Services = services;
    return initializer;
  }
}

/// <summary>Source-generated logging for the Dapper schema initialization runner.</summary>
internal static partial class DapperSchemaInitializationRunnerLog {
  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Could not ask the strong-id document gate; strongly-typed ids in documents are written in the form every "
      + "release reads until the maintenance cycle can")]
  public static partial void GateUnasked(ILogger logger, Exception exception);
}
