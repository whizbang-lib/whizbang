// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using HotChocolate;
using HotChocolate.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Workers;
using Whizbang.NativeAot.GraphQL.Tests.Generated;
using Whizbang.Transports.HotChocolate;

namespace Whizbang.NativeAot.GraphQL.Tests;

/// <summary>
/// The executor every test runs against, built the way a consumer service builds it: Whizbang's dispatcher and
/// receptors, then a GraphQL schema with the application's generated types, Whizbang's lens conventions, the transport's
/// own query fields and the generated Whizbang mutations. Built once; schema creation is the first thing each test
/// exercises.
/// </summary>
internal static class NativeGraphQL {
  private static readonly Lazy<Task<IRequestExecutor>> _executor = new(_buildAsync);

  /// <summary>The executor, building it on first use.</summary>
  internal static Task<IRequestExecutor> ExecutorAsync() => _executor.Value;

  /// <summary>Runs <paramref name="document"/> and returns the result as JSON.</summary>
  internal static async Task<JsonElement> ExecuteAsync(string document) {
    var executor = await ExecutorAsync();
    var result = await executor.ExecuteAsync(document);
    using var json = JsonDocument.Parse(result.ToJson(false));
    return json.RootElement.Clone();
  }

  /// <summary>The <c>message</c> of the exception the first error carries, or null when there is none.</summary>
  internal static string? FirstExceptionMessage(JsonElement result) =>
    result.TryGetProperty("errors", out var errors)
      && errors.GetArrayLength() > 0
      && errors[0].TryGetProperty("extensions", out var extensions)
      && extensions.TryGetProperty("exception", out var exception)
      && exception.TryGetProperty("message", out var message)
        ? message.GetString()
        : null;

  private static async Task<IRequestExecutor> _buildAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangMessageSecurity(options => options.ExemptMessageTypes.Add(typeof(PlaceOrderCommand)));
    services.AddWhizbang();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    services
      .AddGraphQL().WithoutRequestTimeLimit()
      // The expected-failure tests assert the exception a field fails with, so its message reaches the result.
      .ModifyRequestOptions(options => options.IncludeExceptionDetails = true)
      .AddNativeGraphQLTypes()
      .AddWhizbangLenses()
      .AddWhizbangStartupStatus()
      .AddWhizbangApplyStacks()
      .AddWhizbangMutations();

    var provider = services.BuildServiceProvider();
    provider.GetService<ISchemaReadyGate>()?.MarkReady();
    return await provider.GetRequiredService<IRequestExecutorProvider>().GetExecutorAsync();
  }
}
