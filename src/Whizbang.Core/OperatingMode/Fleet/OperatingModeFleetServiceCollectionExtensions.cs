// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>DI wiring for fleet-wide operating-mode changes (#2713).</summary>
/// <docs>operations/operating-mode/system-commands-and-events#authorization</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/Fleet/OperatingModeFleetRegistrationTests.cs</tests>
public static class OperatingModeFleetServiceCollectionExtensions {
  /// <summary>
  /// Registers the application's authorizer for fleet requests in place of the default (which allows tightening and
  /// rejects loosening). Every receiving service asks it.
  /// </summary>
  /// <typeparam name="TAuthorizer">The authorizer.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  public static IServiceCollection AddOperatingModeChangeAuthorizer<
      [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>(this IServiceCollection services)
      where TAuthorizer : class, IOperatingModeChangeAuthorizer {
    ArgumentNullException.ThrowIfNull(services);
    services.AddWhizbangOperatingState();
    services.Replace(ServiceDescriptor.Singleton<IOperatingModeChangeAuthorizer, TAuthorizer>());
    return services;
  }
}
