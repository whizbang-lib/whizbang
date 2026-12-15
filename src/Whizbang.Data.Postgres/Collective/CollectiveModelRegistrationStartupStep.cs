// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The <c>CollectiveModels</c> startup step (#3028, owner decision 2026-12-15): when a host starts, each perspective
/// model its <c>[CollectiveApplyFor]</c> handlers name is registered in <c>wh_collective_models</c>, from the generated
/// collective registry, before any apply of it. An eviction records an absence only for a registered model, so a model no
/// collective covers writes none and the absences of records that never wake stay bounded. A model that gains its first
/// handler in a release is registered when that release starts.
/// </summary>
/// <remarks>
/// <para>
/// Idempotent: a model registered before keeps its key, which names its stamps. A registered model the host folds (its
/// perspectives name it) and declares no handler for is retired: its absences stay until the stamp prune takes them, and
/// its evictions record no new one. A handler declared again brings it back with its key. A model the host does not fold
/// is left as it is, so a service sharing the schema never retires another's.
/// </para>
/// <para>
/// Runs on every instance after <c>Migrate</c>, blocking, so no eviction of this build runs before its models are
/// registered. One statement (<c>wh_register_collective_models</c>); a host with neither collective handlers nor
/// perspectives reaches no database.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationStartupStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectiveModelRegistrationTests.cs</tests>
public sealed class CollectiveModelRegistrationStartupStep : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "CollectiveModels";

  private readonly IServiceProvider _services;

  /// <summary>Creates the step; both drivers register it through this.</summary>
  /// <param name="services">The host's services: its collective registry, its perspective registry, and the database,
  /// reached through <see cref="PostgresArchiveConnection"/>.</param>
  public CollectiveModelRegistrationStartupStep(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    _services = services;
  }

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() {
    Name = STEP_NAME,
    DependsOn = [FrameworkStartupSteps.MIGRATE],
    Blocking = true,
  };

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    // Each model a handler names, by CLR name (the key its stamps and absences use).
    string[] declared = [.. _services.GetCollectiveApplyEntries()
      .Select(static e => TypeNameFormatter.FormatClrTypeName(e.ModelType))
      .Distinct(StringComparer.Ordinal)
      .Order(StringComparer.Ordinal)];
    // Each model the host's perspectives fold, as the perspective registry names it (nested types dotted).
    string[] served = [.. (_services.GetService<IPerspectiveRunnerRegistry>()?.GetRegisteredPerspectives() ?? [])
      .Select(static p => p.ModelType.Replace("global::", string.Empty, StringComparison.Ordinal))
      .Distinct(StringComparer.Ordinal)
      .Order(StringComparer.Ordinal)];
    if (declared.Length == 0 && served.Length == 0) {
      return new StartupStepReport(StartupStepOutcome.Completed, "no collective handlers or perspectives");
    }

    var database = _services.GetRequiredService<PostgresArchiveConnection>();
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT registered, retired FROM {PgIdentifier.Qualify(database.Schema, "wh_register_collective_models")}($1, $2)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = declared });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = served });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new StartupStepReport(StartupStepOutcome.Completed, string.Format(CultureInfo.InvariantCulture,
      "{0} collective model(s) declared: {1} registered, {2} retired", declared.Length, reader.GetInt32(0), reader.GetInt32(1)));
  }
}
