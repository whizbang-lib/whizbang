// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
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
/// the service's background rebuild queue, the one a rebuild command's blue-green rebuild is handed to.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/PerspectiveProtectedFormsTests.cs:Registration_WiresTheStepTheWorkerAndTheSettlement_ToOneFormsAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/DapperProtectedFormsRegistrationTests.cs</tests>
internal static class PerspectiveProtectedFormsRegistration {
  /// <summary>Registers the forms, the step, the worker and the settlement; a host's own registration of the forms wins.</summary>
  /// <param name="services">The driver's service collection.</param>
  internal static void Register(IServiceCollection services) {
    services.TryAddSingleton(static sp => {
      var connection = sp.GetRequiredService<PostgresArchiveConnection>();
      return new PerspectiveProtectedForms(new PerspectiveProtectedForms.Setup(
        connection.Open,
        connection.Schema,
        sp.GetRequiredService<IServiceInstanceProvider>().InstanceId,
        sp.GetRequiredService<ProtectedPayloadLeases>(),
        PerspectivesOf(sp.GetRequiredService<IServiceScopeFactory>()),
        EnqueueOn(sp),
        PerspectiveProtectedForms.DEFAULT_RETRY_AFTER,
        sp.GetService<ILogger<PerspectiveProtectedForms>>()));
    });
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IPerspectiveRewriteSettlement, PerspectiveProtectedForms>(
      static sp => sp.GetRequiredService<PerspectiveProtectedForms>()));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupStep, PerspectiveProtectedFormsStartupStep>(
      static sp => new PerspectiveProtectedFormsStartupStep(sp.GetRequiredService<PerspectiveProtectedForms>)));
    // Hosted once however often this runs: the stage wrapper is added with TryAddEnumerable.
    services.AddWhizbangWorker(StartupStage.AcceptingCommands, static sp => new PerspectiveProtectedFormsWorker(
      ct => sp.GetRequiredService<PerspectiveProtectedForms>().ReconcileAsync(ct),
      PerspectiveProtectedForms.DEFAULT_INTERVAL,
      sp.GetService<TimeProvider>() ?? TimeProvider.System,
      sp.GetRequiredService<ILogger<PerspectiveProtectedFormsWorker>>(),
      sp.GetService<WhizbangRunPermit>()));
  }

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
