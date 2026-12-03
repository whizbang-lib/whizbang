// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// Work a package adds to the periodic maintenance cycle.
/// </summary>
/// <remarks>
/// <para>
/// A step runs after the built-in housekeeping, inside the same cycle: only once the schema is ready,
/// only when the service has settled (or the deferral limit forces the cycle), and on the cycle's
/// configured interval. That is the reason to be a step rather than a timer of one's own — work that
/// reads or repairs stored state belongs where the framework already decided it is safe to do so.
/// </para>
/// <para>
/// Steps run one after another, each in the cycle's service scope. A step that throws is logged and
/// the cycle moves on to the next, so one broken step never stops the others; cancellation is
/// shutdown and propagates.
/// </para>
/// <para>
/// Each run is given the <see cref="MaintenanceRunContext"/> of its pass (#2752): what triggered it, how the idle gate
/// admitted it, when it started and this instance's role, with the cycle's scope and cancellation. Register a step with
/// <see cref="MaintenanceStepServiceCollectionExtensions.AddMaintenanceStep{TStep}(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/maintenance-steps#maintenance-steps</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStepTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs</tests>
public interface IMaintenanceStep {
  /// <summary>A short name for logs.</summary>
  string Name { get; }

  /// <summary>Runs the step once, in the pass <paramref name="context"/> describes.</summary>
  /// <param name="context">
  /// The pass: its trigger, admission, start time and role, the cycle's scoped service provider
  /// (<see cref="MaintenanceRunContext.Services"/>) and the shutdown token (<see cref="MaintenanceRunContext.CancellationToken"/>).
  /// </param>
  /// <returns>The step's run.</returns>
  Task RunAsync(MaintenanceRunContext context);
}
