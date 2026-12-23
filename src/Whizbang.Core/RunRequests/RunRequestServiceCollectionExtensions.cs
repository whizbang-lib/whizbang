// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// RED stub (#3290): the behavior lands in the GREEN commit.
#pragma warning disable WHIZ500, S2326, CA1822, S2325, RCS1163, RCS1213, S1144, IDE0060, S1172, CA1823, IDE0052, S4136, CS0067, RCS1175, IDE0051, S3241, CA1801, CS1591, S1186

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.RunRequests;

/// <summary>Registers on-demand runs (#3290). Not yet implemented.</summary>
public static class RunRequestServiceCollectionExtensions {
  /// <summary>Registers on-demand runs.</summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  public static IServiceCollection AddWhizbangRunRequests(this IServiceCollection services) {
    services.TryAddSingleton(sp => new RunRequestExecutor(Options.Create(new RunRequestOptions())));
    services.TryAddSingleton(sp => new RunRequestIntake(sp));
    return services;
  }

  /// <summary>Registers a named pass an operator can run now.</summary>
  /// <param name="services">The service collection.</param>
  /// <param name="kind">Its kind.</param>
  /// <param name="name">Its name.</param>
  /// <param name="run">The pass.</param>
  /// <param name="acceptsOrigin">Whether it can be limited to one origin service.</param>
  /// <returns>The service collection.</returns>
  public static IServiceCollection AddRunNowAction(this IServiceCollection services, string kind, string name,
      Func<RunNowActionContext, Task<RunNowActionResult>> run, bool acceptsOrigin = false) => services;

  /// <summary>Registers the application's run request authorizer.</summary>
  /// <typeparam name="TAuthorizer">The authorizer.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  public static IServiceCollection AddRunRequestAuthorizer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>(
      this IServiceCollection services) where TAuthorizer : class, IRunRequestAuthorizer => services;
}
