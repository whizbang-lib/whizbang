// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Hosting.AspNet;

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OperatingStateReport))]
internal sealed partial class OperatingStateJsonContext : JsonSerializerContext;

/// <summary>
/// The operating state as a read-only endpoint (#2712): <c>GET /whizbang/operating-state</c> answers the effective
/// mode, its reason and since, every source and every capability's outcome, for a banner or a gateway. Opt-in, and
/// exempt from the availability gate like the other status surfaces. It names the service's integrations, so map it
/// behind the authorization the application chooses.
/// </summary>
/// <docs>operations/operating-mode/observability#endpoint</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/OperatingStateEndpointsTests.cs:OperatingStateEndpoint_ReturnsModeReasonSinceSourcesAndCapabilitiesAsync</tests>
public static class OperatingStateEndpoints {
  /// <summary>Maps the read-only operating-state endpoint.</summary>
  /// <param name="endpoints">The route builder.</param>
  /// <param name="pattern">The route; <c>/whizbang/operating-state</c> by default.</param>
  /// <returns>The endpoint's convention builder, for authorization and the rest.</returns>
  public static IEndpointConventionBuilder MapWhizbangOperatingState(
      this IEndpointRouteBuilder endpoints, string pattern = "/whizbang/operating-state") {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(pattern);
    endpoints.ServiceProvider.GetService<WhizbangAvailabilityExemptions>()?.Add(pattern);
    return endpoints.MapGet(pattern, _handleAsync);
  }

  private static async Task _handleAsync(HttpContext http) {
    var state = http.RequestServices.GetRequiredService<IOperatingState>();
    http.Response.ContentType = "application/json";
    await JsonSerializer.SerializeAsync(
      http.Response.Body, OperatingStateReport.Of(state.Current), OperatingStateJsonContext.Default.OperatingStateReport,
      http.RequestAborted).ConfigureAwait(false);
  }
}
