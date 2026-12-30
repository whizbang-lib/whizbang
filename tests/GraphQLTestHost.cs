// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate.Execution.Configuration;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// What every GraphQL host a test builds calls right after <c>AddGraphQL</c>. A source scan
/// (<c>GraphQLTestHostSourceGuardTests</c>) finds a host that does not.
/// </summary>
internal static class GraphQLTestHost {
  /// <summary>
  /// Lifts Hot Chocolate's 30 second limit on a request. A first request builds the schema and the Entity Framework
  /// model, which can take longer on a loaded build server, and a test must not pass or fail by how fast it ran. The
  /// limit is a day, not infinite: Hot Chocolate raises anything below 100 milliseconds, an infinite span included, to
  /// 100 milliseconds.
  /// </summary>
  public static IRequestExecutorBuilder WithoutRequestTimeLimit(this IRequestExecutorBuilder builder) =>
    builder.ModifyRequestOptions(options => options.ExecutionTimeout = TimeSpan.FromDays(1));
}
