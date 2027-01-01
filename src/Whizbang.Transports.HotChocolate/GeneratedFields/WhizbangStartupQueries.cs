// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Transports.HotChocolate;

// upstream-workaround: ChilliCream/graphql-platform#10375
// HotChocolate's source generator writes some names as HotChocolate.X rather than global::HotChocolate.X
// (ChilliCream/graphql-platform#10375), which inside Whizbang.Transports.* would resolve to this package's own
// Whizbang.Transports.HotChocolate namespace. The generated classes live outside it for that reason.
namespace Whizbang.GraphQLFields;

/// <summary>
/// The <c>whizbangStartup</c> query field: the same two-section <see cref="StartupStatusReport"/>
/// every surface serves, contributed to the query type so <c>[Authorize]</c> and the existing
/// Whizbang GraphQL security integration apply to it exactly as to any other field. HotChocolate's source generator
/// writes its resolver and registration, so nothing is bound by reflection and the field runs under native AOT
/// (#3142); <see cref="HotChocolateStartupStatusExtensions.AddWhizbangStartupStatus"/> is the only way to add it.
/// </summary>
/// <remarks>
/// A GraphQL schema whose build touches Whizbang lens types may not be buildable during
/// <c>Migrate</c> at all, which is why the minimal-API surface is the primary one and this field
/// is a convenience. A diagnostic reachable only through the subsystem under diagnosis is not a
/// diagnostic.
/// </remarks>
/// <docs>operations/startup/startup-status</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/StartupStatusQueryTests.cs</tests>
[QueryType]
internal static partial class WhizbangStartupQueries {
  /// <summary>The startup status of this instance plus the fleet, as the status surface projects it.</summary>
  public static Task<StartupStatusReport> GetWhizbangStartupAsync(IResolverContext context, CancellationToken cancellationToken) {
    var services = context.Services;
    var options = services.GetService<WhizbangStartupStatusGraphOptions>();
    return StartupStatusReporter.BuildAsync(
      services.GetService<IStartupPipelineState>(),
      services.GetService<IStartupReadySignal>(),
      services.GetService<IServiceInstanceProvider>(),
      services.GetService<IStartupFleetStatusSource>(),
      options?.IncludeReasons ?? false,
      cancellationToken);
  }
}
