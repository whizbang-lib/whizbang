// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Registers what both Postgres drivers need to compare recorded collective applies with today's code and defaults and to
/// decide them again (#3028 addendum A.5, A.6): the per-process memory of compared applies, the recapture, and the startup
/// drift report, and the one-time settling of applies recorded before stamping (D5). Called by each driver's collective registration, so a host that registers collectives has them.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs:TheDriverRegistration_ServesTheRecapture_AndTheDriftReportAsync</tests>
public static class CollectiveRecaptureServiceCollectionExtensions {
  /// <summary>Registers the recapture, the legacy settling pass, the fingerprint memory, the drift report step and the step that carries open passes forward, each only when absent.</summary>
  /// <param name="services">The host's services.</param>
  /// <param name="handPassed">A handler table a consumer passed by hand to an obsolete registration, or none.</param>
  /// <returns>The services.</returns>
  public static IServiceCollection AddCollectiveRecapture(
      this IServiceCollection services, IReadOnlyList<CollectiveApplyEntry>? handPassed = null) {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddSingleton(static sp =>
      new CollectiveFingerprintChecks((sp.GetService<CollectiveDefaults>() ?? CollectiveDefaults.BuiltIn()).FingerprintCheckCapacity));
    services.TryAddScoped<ICollectiveRecapture>(sp => new CollectiveRecapture(
      sp, sp.GetRequiredService<PostgresArchiveConnection>(), sp.GetCollectiveApplyEntries(handPassed)));
    services.TryAddScoped<ICollectiveLegacySettling>(static sp =>
      new CollectiveLegacySettling(sp, sp.GetRequiredService<PostgresArchiveConnection>()));
    services.TryAddEnumerable(ServiceDescriptor.Scoped<IMaintenanceStep, CollectiveDriftReportStep>(CollectiveDriftReportStep.FromServices));
    services.TryAddEnumerable(ServiceDescriptor.Scoped<IMaintenanceStep, CollectiveOpenPassesStep>());
    return services;
  }
}
