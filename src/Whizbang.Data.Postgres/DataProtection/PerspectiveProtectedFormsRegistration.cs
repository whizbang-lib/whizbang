// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.RunControl;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Registers the stored-form record of protected perspective members (#3186) for both Postgres drivers: the forms over the
/// driver's <see cref="PostgresArchiveConnection"/>, the startup step that reconciles them before the instance serves, the
/// worker that reconciles them again on an interval, and the rebuilder's settlement. A rebuild a change needs is queued on
/// the service's background rebuild queue, the one a rebuild command's blue-green rebuild is handed to. The interval and
/// the retry delay are <see cref="ProtectedStorageChangeOptions"/>, read from configuration (#3298); a value that is not a
/// positive time span fails start, naming the setting.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/PerspectiveProtectedFormsTests.cs:Registration_WiresTheStepTheWorkerAndTheSettlement_ToOneFormsAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/DapperProtectedFormsRegistrationTests.cs</tests>
internal static class PerspectiveProtectedFormsRegistration {
  /// <summary>
  /// Registers the timings, the forms, the step, the worker and the settlement; a host's own registration of the forms or
  /// of the timings wins.
  /// </summary>
  /// <param name="services">The driver's service collection.</param>
  internal static void Register(IServiceCollection services) {
    services.TryAddSingleton(static sp => Options.Create(ProtectedStorageChangeOptions.Read(sp.GetService<IConfiguration>())));
    services.TryAddSingleton(static sp => new PerspectiveProtectedForms(SetupOf(sp)));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IPerspectiveRewriteSettlement, PerspectiveProtectedForms>(
      static sp => sp.GetRequiredService<PerspectiveProtectedForms>()));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupStep, PerspectiveProtectedFormsStartupStep>(
      static sp => new PerspectiveProtectedFormsStartupStep(sp.GetRequiredService<PerspectiveProtectedForms>)));
    // Hosted once however often this runs: the stage wrapper is added with TryAddEnumerable.
    services.AddWhizbangWorker(StartupStage.AcceptingCommands, static sp => new PerspectiveProtectedFormsWorker(
      ct => sp.GetRequiredService<PerspectiveProtectedForms>().ReconcileAsync(ct),
      _timingsOf(sp).CheckInterval,
      sp.GetService<TimeProvider>() ?? TimeProvider.System,
      sp.GetRequiredService<ILogger<PerspectiveProtectedFormsWorker>>(),
      sp.GetService<WhizbangRunPermit>()));
  }

  /// <summary>
  /// What the registered forms are built over: the driver's database and schema, this instance, the service's leases, the
  /// perspectives it runs, its background rebuild queue, and the configured retry delay.
  /// </summary>
  /// <param name="sp">The service provider.</param>
  /// <returns>The setup.</returns>
  internal static PerspectiveProtectedForms.Setup SetupOf(IServiceProvider sp) {
    var connection = sp.GetRequiredService<PostgresArchiveConnection>();
    return new PerspectiveProtectedForms.Setup(
      connection.Open,
      connection.Schema,
      sp.GetRequiredService<IServiceInstanceProvider>().InstanceId,
      sp.GetRequiredService<ProtectedPayloadLeases>(),
      PerspectivesOf(sp.GetRequiredService<IServiceScopeFactory>()),
      EnqueueOn(sp),
      _timingsOf(sp).RetryAfter,
      sp.GetService<ILogger<PerspectiveProtectedForms>>());
  }

  // The timings, validated again here so one a host registered in code is held to the same rule as configuration's.
  private static ProtectedStorageChangeOptions _timingsOf(IServiceProvider sp) =>
    sp.GetRequiredService<IOptions<ProtectedStorageChangeOptions>>().Value.Validate();

  /// <summary>
  /// The perspectives this service runs, each with its table and model, read when asked: the ones its perspective
  /// registry runs, or every registered one when it has none.
  /// </summary>
  internal static Func<IReadOnlyList<(string Perspective, string Table, Type Model)>> PerspectivesOf(IServiceScopeFactory scopes) =>
    () => {
      using var scope = scopes.CreateScope();
      return [.. SubjectErasureCascade.Targets(scope.ServiceProvider.GetService<IPerspectiveRunnerRegistry>())
        .Select(static t => (Perspective: t.PerspectiveName, t.Table, t.Model))];
    };

  /// <summary>
  /// Queues a rebuild on the service's background rebuild queue, the one a rebuild command's blue-green rebuild is handed
  /// to, resolved when a rebuild is queued since the driver registers it in either order; false when there is none.
  /// </summary>
  internal static Func<OperationRequest, CancellationToken, Task<bool>> EnqueueOn(IServiceProvider services) =>
    (request, ct) => services.GetService<RebuildBackgroundQueue>() is { } queue
      ? queue.EnqueueAsync(request, ct)
      : Task.FromResult(false);
}
