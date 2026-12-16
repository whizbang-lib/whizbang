// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lineage;
using Whizbang.Transports.HotChocolate;

// upstream-workaround: ChilliCream/graphql-platform#10375
// HotChocolate's source generator writes some names as HotChocolate.X rather than global::HotChocolate.X
// (ChilliCream/graphql-platform#10375), which inside Whizbang.Transports.* would resolve to this package's own
// Whizbang.Transports.HotChocolate namespace. The generated classes live outside it for that reason.
namespace Whizbang.GraphQLFields;

/// <summary>
/// The <c>whizbangApplyStacks</c> and <c>whizbangApplyStackStreams</c> query fields: the same
/// <see cref="ApplyStackReport"/> / <see cref="ApplyStackStreamsReport"/> every surface serves,
/// contributed to the query type so <c>[Authorize]</c> and the existing Whizbang GraphQL
/// security integration apply to them exactly as to any other field. HotChocolate's source generator writes their
/// resolvers and registration, so nothing is bound by reflection and the fields run under native AOT (#3142);
/// <see cref="HotChocolateApplyStackExtensions.AddWhizbangApplyStacks"/> is the only way to add them.
/// </summary>
/// <remarks>
/// The projection lives in <see cref="ApplyStackReporter"/>, shared with the minimal-API and
/// FastEndpoints surfaces, so the transports cannot drift apart in what they disclose: event-type
/// topology and counts, never payloads.
/// </remarks>
/// <docs>operations/observability/apply-stacks#serving-the-view</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/ApplyStackQueryTests.cs</tests>
[QueryType]
internal static partial class WhizbangApplyStackQueries {
  /// <summary>The path signatures matching the filters, plus the anchored flow view when an anchor is given.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A GraphQL resolver. HotChocolate binds each parameter as a field argument, so this list is the field's published schema; grouping them would change the query shape clients write.")]
  public static Task<ApplyStackReport> GetWhizbangApplyStacksAsync(
      IResolverContext context,
      string? perspective = null,
      string? scope = null,
      int max = 200,
      string? anchor = null,
      int radius = 3,
      int branches = 10,
      CancellationToken cancellationToken = default) {
    return ApplyStackReporter.BuildAsync(
      context.Services.GetService<IApplyStackQuery>(),
      new ApplyStackQueryOptions { PerspectiveName = perspective, ScopeJson = scope, MaxSignatures = max },
      anchor,
      radius,
      branches,
      cancellationToken);
  }

  /// <summary>The stream ids whose collapsed path equals <paramref name="steps"/> exactly: the drill-in.</summary>
  public static Task<ApplyStackStreamsReport> GetWhizbangApplyStackStreamsAsync(
      IResolverContext context,
      string[] steps,
      string? perspective = null,
      string? scope = null,
      int limit = 100,
      CancellationToken cancellationToken = default) {
    return ApplyStackReporter.BuildStreamsAsync(
      context.Services.GetService<IApplyStackQuery>(),
      steps,
      new ApplyStackQueryOptions { PerspectiveName = perspective, ScopeJson = scope },
      limit,
      cancellationToken);
  }
}
