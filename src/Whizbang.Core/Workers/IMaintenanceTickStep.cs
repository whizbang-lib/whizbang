// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// Light work a package runs on every maintenance tick, on the instance holding the maintainer duty, ahead of the
/// housekeeping idle gate (#3217).
/// </summary>
/// <remarks>
/// <para>
/// An <see cref="IMaintenanceStep"/> runs only in a pass the idle gate admits. On a service that is never idle a pass is
/// forced only once the deferrals have lasted <c>Whizbang:Housekeeping:MaxDeferral</c> (an hour by default), so work that
/// must keep moving while the service is busy, and is cheap and bounded enough to run beside the traffic, is a tick step
/// instead: it runs on every tick, whether or not the gate admits the pass that follows.
/// </para>
/// <para>
/// A tick step must bound what one tick reads and writes, and leave the heavy part of its work (applying, rewinding,
/// rewriting) to gated work. It runs on the tick's heavy maintenance lane slot, so it must not run work that borrows a
/// heavy slot itself, which would wait for the slot the tick holds (#3344). Steps run one after another in the tick's
/// scope; one that throws is logged by name and counted like a failed task, and the next one runs; cancellation is
/// shutdown and propagates. Register one with
/// <see cref="MaintenanceStepServiceCollectionExtensions.AddMaintenanceTickStep{TStep}(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/maintenance-steps#maintenance-steps</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTickStepTests.cs</tests>
public interface IMaintenanceTickStep {
  /// <summary>A short name for logs; a failure is counted under it.</summary>
  string Name { get; }

  /// <summary>Runs the step once, on the tick <paramref name="context"/> describes.</summary>
  /// <param name="context">The tick: its scoped service provider, start time, interval and the shutdown token.</param>
  /// <returns>The step's run.</returns>
  Task RunTickAsync(MaintenanceTickContext context);
}

/// <summary>One maintenance tick, as a <see cref="IMaintenanceTickStep"/> is given it (#3217).</summary>
/// <docs>fundamentals/workers/maintenance-steps#maintenance-steps</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTickStepTests.cs</tests>
public sealed record MaintenanceTickContext {
  /// <summary>The tick's scoped service provider.</summary>
  public required IServiceProvider Services { get; init; }

  /// <summary>When the tick started, on the host's <see cref="TimeProvider"/>.</summary>
  public required DateTimeOffset StartedAt { get; init; }

  /// <summary>The configured wait between ticks (<c>Whizbang:Workers:Maintenance:IntervalMinutes</c>).</summary>
  public TimeSpan Interval { get; init; }

  /// <summary>Cancels the step; set at shutdown.</summary>
  public CancellationToken CancellationToken { get; init; }
}
