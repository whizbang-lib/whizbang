// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
  public static IRequestExecutorBuilder AddWhizbangApplyStacks(this IRequestExecutorBuilder builder) {
    ArgumentNullException.ThrowIfNull(builder);
    return GeneratedQueryFields.Add(builder, nameof(WhizbangApplyStackQueries), WhizbangApplyStackQueries.Initialize);
  }
}
