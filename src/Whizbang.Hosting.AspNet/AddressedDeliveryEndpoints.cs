// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT
#pragma warning disable // RED (#2847): stubbed until the GREEN commit

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Addressing;

namespace Whizbang.Hosting.AspNet;

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
  UseStringEnumConverter = true)]
[JsonSerializable(typeof(AddressedDeliveryReport))]
[JsonSerializable(typeof(AddressedDeliveryRetirement))]
internal sealed partial class AddressedDeliveryJsonContext : JsonSerializerContext;

/// <summary>
/// The operator's endpoints for addressed delivery (#2847): <c>GET {prefix}</c> is the "who would receive each type"
/// report (the directory's state, every entry it holds, and per type the services Addressed delivery would deliver it
/// to); <c>POST {prefix}/retire/{service}</c> retires a service gone for good from this service's directory (D3).
/// </summary>
/// <docs>messaging/addressed-delivery#who-would-receive-each-type</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/AddressedDeliveryEndpointsTests.cs</tests>
public static class AddressedDeliveryEndpoints {
  /// <summary>
  /// Maps the endpoints under <paramref name="prefix"/> (default <c>/whizbang/addressed-delivery</c>). The report route
  /// is exempt from the availability gate, as the other read-only diagnostics are. Returns the route group so the host
  /// can chain <c>.RequireAuthorization()</c>.
  /// </summary>
  /// <param name="endpoints">The host's endpoints.</param>
  /// <param name="prefix">The route prefix.</param>
  /// <returns>The route group.</returns>
  public static RouteGroupBuilder MapWhizbangAddressedDeliveryEndpoints(
      this IEndpointRouteBuilder endpoints, string prefix = "/whizbang/addressed-delivery") {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(prefix);
    endpoints.ServiceProvider.GetService<WhizbangAvailabilityExemptions>()?.Add(prefix);
    var group = endpoints.MapGroup(prefix);
    group.MapGet("/", _handleReportAsync);
#pragma warning disable ASP0018 // The handler is a RequestDelegate and reads the route value itself: binding it as a parameter is reflection (not AOT-safe).
    group.MapPost("/retire/{service}", _handleRetireAsync);
#pragma warning restore ASP0018
    return group;
  }

  private static async Task _handleReportAsync(HttpContext http) {
    var report = http.RequestServices.GetRequiredService<IConsumerDirectory>().Report();
    http.Response.ContentType = "application/json";
    await JsonSerializer.SerializeAsync(http.Response.Body, report, AddressedDeliveryJsonContext.Default.AddressedDeliveryReport,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static Task _handleRetireAsync(HttpContext http) {
    http.Response.StatusCode = StatusCodes.Status501NotImplemented;
    return Task.CompletedTask;
  }
}
