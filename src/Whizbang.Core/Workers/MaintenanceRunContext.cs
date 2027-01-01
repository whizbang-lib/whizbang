// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Workers;

/// <summary>
/// The maintenance pass a step runs in (#2752): what triggered it, how the idle gate admitted it, when it started,
/// this instance's role, and the cycle's scope and cancellation.
/// </summary>
/// <remarks>
/// <para>
/// One context is made per pass and given to every step of it. A step branches on it rather than rebuilding what the
/// cycle already knows: heavy, optional work can wait for a <see cref="MaintenanceRunAdmission.Settled"/> pass, and work
/// owed once per deploy can run on <see cref="MaintenanceRunTrigger.FirstAfterStart"/>.
/// </para>
/// <para>
/// A test or a tool builds one with an object initializer, or runs a step directly through
/// <see cref="MaintenanceStepExtensions.RunAsync(IMaintenanceStep, IServiceProvider, CancellationToken)"/>, which
/// builds a <see cref="MaintenanceRunTrigger.Direct"/> context.
/// </para>
/// </remarks>
/// <docs>fundamentals/workers/maintenance-steps#the-run-context</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs</tests>
public sealed record MaintenanceRunContext {
  /// <summary>The cycle's scoped service provider: resolve the work coordinator, a database context and so on here.</summary>
  public required IServiceProvider Services { get; init; }

  /// <summary>What started the pass.</summary>
  public required MaintenanceRunTrigger Trigger { get; init; }

  /// <summary>How the idle gate let the pass through.</summary>
  public required MaintenanceRunAdmission Admission { get; init; }

  /// <summary>When the pass started, on the host's <see cref="TimeProvider"/>.</summary>
  public required DateTimeOffset StartedAt { get; init; }

  /// <summary>
  /// The pass's number in this process, from 1; 0 for a <see cref="MaintenanceRunTrigger.Direct"/> run. Starts over when
  /// the process restarts.
  /// </summary>
  public long Pass { get; init; }

  /// <summary>This instance's part in the pass.</summary>
  public MaintenanceRunRole Role { get; init; }

  /// <summary>How many steps run in this pass, this one included.</summary>
  public int StepCount { get; init; }

  /// <summary>The configured wait between passes (<c>Whizbang:Workers:Maintenance:IntervalMinutes</c>); zero for a direct run.</summary>
  public TimeSpan Interval { get; init; }

  /// <summary>Cancels the step; set at shutdown.</summary>
  public CancellationToken CancellationToken { get; init; }

  /// <summary>
  /// This instance's part, read from the duty loop: the holder when role assignment manages the maintainer duty and this
  /// instance holds it, every instance otherwise.
  /// </summary>
  internal static MaintenanceRunRole RoleOf(IServiceProvider services) =>
    services.GetService<DutyHolderWorker>() is { } holder
      && holder.Roles.Contains(StartupDuties.MAINTAINER, StringComparer.Ordinal)
      && holder.Holds(StartupDuties.MAINTAINER)
      ? MaintenanceRunRole.MaintainerDutyHolder
      : MaintenanceRunRole.EveryInstance;
}
