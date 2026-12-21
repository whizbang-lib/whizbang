// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Whizbang.Core.Serialization;

namespace Whizbang.Hosting.AspNet;

/// <summary>
/// Configures ASP.NET Core HTTP JSON serialization options with Whizbang's combined AOT-compatible
/// <see cref="JsonContextRegistry"/> resolver and value-object converters so Minimal APIs serialize
/// Whizbang messages, IDs, and perspectives cleanly without manual <c>JsonSerializerContext</c> setup.
/// </summary>
/// <tests>tests/Whizbang.Hosting.AspNet.Tests/ServiceCollectionExtensionsTests.cs:AddWhizbangAspNet_ConfiguresHttpJsonOptions_WithCombinedWhizbangContextsAsync</tests>
internal sealed class WhizbangHttpJsonOptionsSetup : IConfigureOptions<JsonOptions> {
  public void Configure(JsonOptions options) {
    var combined = JsonContextRegistry.CreateCombinedOptions();
    if (combined.TypeInfoResolver is { } resolver
        && !options.SerializerOptions.TypeInfoResolverChain.Contains(resolver)) {
      options.SerializerOptions.TypeInfoResolverChain.Insert(0, resolver);
    }

    foreach (var converter in combined.Converters.Where(c =>
        !options.SerializerOptions.Converters.Any(existing => existing.GetType() == c.GetType()))) {
      options.SerializerOptions.Converters.Add(converter);
    }
  }
}
