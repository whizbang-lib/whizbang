// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate.Execution;
using HotChocolate.Execution.Options;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.HotChocolate.Tests.Unit;

/// <summary>The request limit a GraphQL host of a test runs with, read from the executor it builds.</summary>
[Category("Unit")]
public class GraphQLTestHostTests {
  [Test]
  public async Task WithoutRequestTimeLimit_ReachesTheExecutorAsync() {
    await using var provider = new ServiceCollection().AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query").Field("ok").Resolve(true))
      .Services.BuildServiceProvider();

    var executor = await provider.GetRequestExecutorAsync();

    await Assert.That(executor.Schema.Services.GetRequiredService<RequestExecutorOptions>().ExecutionTimeout)
      .IsEqualTo(TimeSpan.FromDays(1));
  }
}
