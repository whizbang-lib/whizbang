// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.Workers;

/// <summary>Runs a maintenance step outside the cycle.</summary>
/// <docs>fundamentals/workers/maintenance-steps#running-a-step-directly</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceStepRegistrationTests.cs</tests>
public static class MaintenanceStepExtensions {
  /// <summary>
  /// Runs <paramref name="step"/> once, directly, with a <see cref="MaintenanceRunTrigger.Direct"/> and
  /// <see cref="MaintenanceRunAdmission.Ungated"/> context: from a test, a tool or an operator's command.
  /// </summary>
  /// <remarks>
  /// Nothing the cycle decides is decided here: the idle gate is not asked and the maintainer duty is not checked, only
  /// reported in <see cref="MaintenanceRunContext.Role"/>. The start time is read from the <see cref="TimeProvider"/>
  /// registered in <paramref name="services"/>, or the system clock.
  /// </remarks>
  /// <param name="step">The step.</param>
  /// <param name="services">The provider the step resolves its services from.</param>
  /// <param name="cancellationToken">Cancels the step.</param>
  /// <returns>The step's run.</returns>
  /// <docs>fundamentals/workers/maintenance-steps#running-a-step-directly</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceStepRegistrationTests.cs:ADirectRun_GetsADirectUngatedContext_OnTheHostsClockAsync</tests>
  public static Task RunAsync(this IMaintenanceStep step, IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(step);
    ArgumentNullException.ThrowIfNull(services);
    return step.RunAsync(new MaintenanceRunContext {
      Services = services,
      Trigger = MaintenanceRunTrigger.Direct,
      Admission = MaintenanceRunAdmission.Ungated,
      StartedAt = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(),
      Role = MaintenanceRunContext.RoleOf(services),
      StepCount = 1,
      CancellationToken = cancellationToken,
    });
  }
}
