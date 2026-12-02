// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Whizbang.Core.Workers;

/// <summary>Registers maintenance steps.</summary>
/// <docs>fundamentals/workers/maintenance-steps#registering-a-step</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceStepRegistrationTests.cs</tests>
public static class MaintenanceStepServiceCollectionExtensions {
  /// <summary>
  /// Adds <typeparamref name="TStep"/> to the periodic maintenance cycle (#2752). Adding the same step type twice
  /// registers it once.
  /// </summary>
  /// <remarks>
  /// The step is registered scoped and resolved from the cycle's scope on each pass, so it may take scoped services. It
  /// runs after the framework's own housekeeping, in registration order with the other steps, on every pass the cycle
  /// runs: <c>AddWhizbang()</c> already registers the cycle, so nothing else is wired.
  /// </remarks>
  /// <typeparam name="TStep">The step.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection, for chaining.</returns>
  /// <docs>fundamentals/workers/maintenance-steps#registering-a-step</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceStepRegistrationTests.cs:AddMaintenanceStep_RegistersTheStepScoped_AndOnceHoweverOftenItIsCalledAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceStepRegistrationTests.cs:AfterAddWhizbang_AnAddedStep_IsRunByTheRegisteredCycle_WithNoOtherWiringAsync</tests>
  public static IServiceCollection AddMaintenanceStep<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStep>(
      this IServiceCollection services)
      where TStep : class, IMaintenanceStep {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddEnumerable(ServiceDescriptor.Scoped<IMaintenanceStep, TStep>());
    return services;
  }
}
