// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lineage;
using Whizbang.GraphQLFields;

namespace Whizbang.Transports.HotChocolate;

/// <summary>Registers the apply-stack query fields. Opt-in — one explicit call.</summary>
/// <docs>operations/observability/apply-stacks#serving-the-view</docs>
public static class HotChocolateApplyStackExtensions {
  /// <summary>
  /// Adds the <c>whizbangApplyStacks</c> and <c>whizbangApplyStackStreams</c> query fields to the
  /// schema. Publishing event-type topology is the host's decision, so nothing contributes these
  /// fields implicitly.
  /// </summary>
  /// <param name="builder">The HotChocolate request executor builder.</param>
  /// <remarks>
  /// HotChocolate builds each field's GraphQL output type from the result type's public properties, read by reflection,
  /// so the properties of every type the fields can return are declared here: a trimmed or native publish keeps them, and
  /// the schema does not fail with an object type that defines no field (#3142).
  /// </remarks>
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApplyStackReport))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApplyPathSignature))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApplyStackFlowGraph))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApplyStackFlowNode))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApplyStackFlowEdge))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApplyStackStreamsReport))]
  public static IRequestExecutorBuilder AddWhizbangApplyStacks(this IRequestExecutorBuilder builder) {
    ArgumentNullException.ThrowIfNull(builder);
    return GeneratedQueryFields.Add(builder, nameof(WhizbangApplyStackQueries), WhizbangApplyStackQueries.Initialize);
  }
}
