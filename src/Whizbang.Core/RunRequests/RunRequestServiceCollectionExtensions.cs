// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Core.RunRequests;

/// <summary>
/// Registers on-demand runs (#3290). <c>AddWhizbang</c> registers them with the worker pipeline and each Postgres driver
/// registers the request store and the commands' receptor, so a host never registers anything itself.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs</tests>
public static class RunRequestServiceCollectionExtensions {
  /// <summary>
  /// Registers the run request intake and executor, the tick step that claims requests on the duty holder, the default
  /// authorizer, the options (<see cref="RunRequestOptions.SECTION"/>) and the framework's integrity and worker actions.
  /// Idempotent.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  /// <docs>operations/infrastructure/run-on-demand#configuration</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs:AddWhizbangRunRequests_RegistersEverythingOnce_AndBindsItsOptionsAsync</tests>
  public static IServiceCollection AddWhizbangRunRequests(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.Any(d => d.ServiceType == typeof(RunRequestExecutor))) {
      return services;
    }
    services.AddOptions<RunRequestOptions>();
    services.AddSingleton<IConfigureOptions<RunRequestOptions>>(sp => {
      var configuration = sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new ConfigureOptions<RunRequestOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(configuration.GetSection(RunRequestOptions.SECTION), options);
#pragma warning restore IL2026
        }
      });
    });
    services.TryAddSingleton(sp => new RunRequestExecutor(
      sp.GetRequiredService<IOptions<RunRequestOptions>>(),
      sp.GetService<ILogger<RunRequestExecutor>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<RunRequestExecutor>.Instance));
    services.TryAddSingleton(sp => new RunRequestIntake(sp,
      sp.GetService<ILogger<RunRequestIntake>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<RunRequestIntake>.Instance));
    services.TryAddSingleton<IRunRequestAuthorizer, DefaultRunRequestAuthorizer>();
    services.AddMaintenanceTickStep<RunRequestTickStep>();
    _addIntegrityActions(services);
    _addWorkerActions(services);
    return services;
  }

  /// <summary>
  /// Registers a named pass an operator can run now (#3290). Registered next to the worker it runs; a second registration
  /// of the same kind and name is ignored, so a library and an application may both add it.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="kind">Its kind (<see cref="RunRequestKinds"/>).</param>
  /// <param name="name">Its name.</param>
  /// <param name="run">The pass.</param>
  /// <param name="acceptsOrigin">Whether it can be limited to one origin service.</param>
  /// <returns>The service collection.</returns>
  /// <docs>operations/infrastructure/run-on-demand#kinds-and-names</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionRegistrationTests.cs</tests>
  public static IServiceCollection AddRunNowAction(this IServiceCollection services, string kind, string name,
      Func<RunNowActionContext, Task<RunNowActionResult>> run, bool acceptsOrigin = false) {
    ArgumentNullException.ThrowIfNull(services);
    var action = new RunNowAction(kind, name, run, acceptsOrigin);
    var registered = services.Any(d => d.ServiceType == typeof(IRunNowAction) && d.ImplementationInstance is IRunNowAction a
      && string.Equals(a.Kind, kind, StringComparison.Ordinal) && string.Equals(a.Name, name, StringComparison.Ordinal));
    if (!registered) {
      services.AddSingleton<IRunNowAction>(action);
    }
    return services;
  }

  /// <summary>Registers the application's run request authorizer in place of the default (#3290).</summary>
  /// <typeparam name="TAuthorizer">The authorizer.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  /// <docs>operations/infrastructure/run-on-demand#authorization</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunRequestRegistrationTests.cs:AddRunRequestAuthorizer_ReplacesTheDefaultAsync</tests>
  public static IServiceCollection AddRunRequestAuthorizer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>(
      this IServiceCollection services) where TAuthorizer : class, IRunRequestAuthorizer {
    ArgumentNullException.ThrowIfNull(services);
    services.RemoveAll<IRunRequestAuthorizer>();
    services.AddSingleton<IRunRequestAuthorizer, TAuthorizer>();
    return services;
  }

  private static StreamIntegrityOptions _integrity(IServiceProvider services) =>
    services.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value;

  private static void _addIntegrityActions(IServiceCollection services) {
    const string INTEGRITY = RunRequestKinds.INTEGRITY;
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.CHECKPOINT, async c => {
      await c.Services.GetRequiredService<IntegrityCheckpointWorker>().RunCheckpointOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    });
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.DEEP_AUDIT, async c => {
      await c.Services.GetRequiredService<IntegrityAuditWorker>()
        .RunOnRequestAsync(fullHistoryCompare: false, c.Request.OriginServiceId, c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    }, acceptsOrigin: true);
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.FULL_HISTORY_COMPARE, async c => {
      if (!_integrity(c.Services).FullHistoryCompare.Enabled) {
        return RunNowActionResult.Skipped("the full-history compare is off (Whizbang:StreamIntegrity:FullHistoryCompare:Enabled)");
      }
      await c.Services.GetRequiredService<IntegrityAuditWorker>()
        .RunOnRequestAsync(fullHistoryCompare: true, c.Request.OriginServiceId, c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    }, acceptsOrigin: true);
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.SEAL_RECHECK, async c => {
      if (!_integrity(c.Services).SealRecheck.Enabled) {
        return RunNowActionResult.Skipped("the sealed-history re-check is off (Whizbang:StreamIntegrity:SealRecheck:Enabled)");
      }
      await c.Services.GetRequiredService<IntegrityAuditWorker>()
        .RunCheckOnceAsync(IntegrityCheck.SealRecheck, c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    });
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.LEDGER_RECHECK, async c => {
      var options = _integrity(c.Services);
      if (!options.LedgerRecheckEnabled || !options.AuditEnabled) {
        return RunNowActionResult.Skipped("the ledger re-check is off (Whizbang:StreamIntegrity:LedgerRecheckEnabled, AuditEnabled)");
      }
      await c.Services.GetRequiredService<IntegrityLedgerRecheckWorker>().RecheckOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    });
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.REPAIR_DRAIN, async c => {
      if (_integrity(c.Services).RepairMode != IntegrityRepairMode.AutoRepairCapped) {
        return RunNowActionResult.Skipped("the repair drain runs only in AutoRepairCapped (Whizbang:StreamIntegrity:RepairMode)");
      }
      await c.Services.GetRequiredService<RepairDrainWorker>().DrainOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    });
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.INTEGRITY_DELIVERY, async c => {
      var ended = await c.Services.GetRequiredService<IntegrityDeliveryWorker>().DrainOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran($"{ended} deliveries ended");
    });
    services.AddRunNowAction(INTEGRITY, RunNowActionNames.ORIGIN_REATTRIBUTION, async c => {
      var batches = await c.Services.GetRequiredService<OriginReattributionWorker>().RunPassAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran($"{batches} batches applied");
    });
  }

  private static void _addWorkerActions(IServiceCollection services) {
    const string WORKER = RunRequestKinds.WORKER;
    services.AddRunNowAction(WORKER, RunNowActionNames.DEAD_LETTER_RECOVERY, async c => {
      await c.Services.GetRequiredService<DeadLetterRecoveryWorker>().ScanOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    });
    services.AddRunNowAction(WORKER, RunNowActionNames.TRANSPORT_DEAD_LETTER_DRAIN, async c => {
      await c.Services.GetRequiredService<TransportDeadLetterDrainWorker>().DrainOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran();
    });
    services.AddRunNowAction(WORKER, RunNowActionNames.SUBSCRIPTION_BACKFILL, async c => {
      var running = await c.Services.GetRequiredService<SubscriptionBackfillWorker>().RunOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran($"a backfill is running: {running}");
    });
    services.AddRunNowAction(WORKER, RunNowActionNames.BACKLOG_AGE_READING, async c => {
      await c.Services.GetRequiredService<BacklogAgeWorker>().PeekOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran("this instance's reading");
    });
    services.AddRunNowAction(WORKER, RunNowActionNames.SEQUENCE_HOLD_READING, async c => {
      await c.Services.GetRequiredService<SequenceHoldWorker>().SampleOnceAsync(c.CancellationToken).ConfigureAwait(false);
      return RunNowActionResult.Ran("this instance's reading");
    });
    services.AddRunNowAction(WORKER, RunNowActionNames.TABLE_REWRITE, _performTableRewriteAsync);
  }

  /// <summary>
  /// Performs the recorded table rewrites now (#3290), as the startup step does after a deploy, but only inside the
  /// maintenance window: a blocking rewrite takes locks a live service should not meet unannounced.
  /// </summary>
  private static async Task<RunNowActionResult> _performTableRewriteAsync(RunNowActionContext context) {
    var options = context.Services.GetRequiredService<IOptions<RunRequestOptions>>().Value;
    if (options.MaintenanceWindowStart is null) {
      return RunNowActionResult.Refused(
        $"a table rewrite runs only inside the maintenance window, and none is configured ({RunRequestOptions.SECTION}:{nameof(RunRequestOptions.MaintenanceWindowStart)})");
    }
    if (!options.IsInsideMaintenanceWindow(context.Now)) {
      return RunNowActionResult.Refused(
        $"a table rewrite runs only inside the maintenance window, which opens daily at {options.MaintenanceWindowStart:hh\\:mm} UTC for {options.MaintenanceWindowDuration}");
    }
    if (context.Services.GetServices<IStartupStep>().FirstOrDefault(s => s.Descriptor.Name == FrameworkStartupSteps.REWRITE) is not { } step) {
      return RunNowActionResult.Skipped("no table rewrite step is registered in this host");
    }
    var report = await step.ExecuteAsync(context.CancellationToken).ConfigureAwait(false);
    return report.Outcome switch {
      StartupStepOutcome.Completed => RunNowActionResult.Ran(report.Reason),
      StartupStepOutcome.Skipped => RunNowActionResult.Skipped(report.Reason ?? "the table rewrite step skipped"),
      _ => throw new InvalidOperationException($"the table rewrite failed: {report.Reason}"),
    };
  }
}
