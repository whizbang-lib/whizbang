// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Hosting.AspNet;

/// <summary>
/// The endpoint a storage provider posts its changes to (#3241), for a service whose source is one its provider calls. It
/// carries each request to <see cref="StorageChangeWebhooks"/> and the answer back, and decides nothing itself: the source
/// checks who calls and chooses every status.
/// </summary>
/// <remarks>
/// It is not exempt from the availability gate, as the status surfaces are: while the schema is not ready, or the operating
/// mode accepts no commands, the gate answers 503 and the provider delivers later. A host whose fallback authorization policy
/// refuses callers it does not know adds <c>AllowAnonymous()</c> to the returned builder, since the source does the check.
/// </remarks>
/// <docs>fundamentals/storage/azure-blob-change-events#the-webhook-source</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/StorageChangeEndpointsTests.cs</tests>
public static class StorageChangeEndpoints {
  /// <summary>Maps the endpoint, for <c>POST</c> (deliveries) and <c>OPTIONS</c> (a handshake).</summary>
  /// <param name="endpoints">The route builder.</param>
  /// <param name="pattern">The route; <c>/whizbang/storage-changes</c> by default.</param>
  /// <returns>The endpoint's convention builder.</returns>
  /// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/StorageChangeEndpointsTests.cs</tests>
  public static IEndpointConventionBuilder MapWhizbangStorageChanges(
      this IEndpointRouteBuilder endpoints, string pattern = "/whizbang/storage-changes") {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(pattern);
    var mapped = endpoints.MapMethods(pattern, [HttpMethods.Post, HttpMethods.Options], _handleAsync);
    endpoints.ServiceProvider.GetRequiredService<StorageChangeWebhooks>().MarkMapped();
    return mapped;
  }

  private static async Task _handleAsync(HttpContext http) {
    var headers = http.Request.Headers;
    var answer = await http.RequestServices.GetRequiredService<StorageChangeWebhooks>().HandleAsync(
      new StorageChangeWebhookRequest(http.Request.Method, name => headers[name].FirstOrDefault(), http.Request.Body),
      http.RequestAborted).ConfigureAwait(false);
    http.Response.StatusCode = answer.StatusCode;
    foreach (var (name, value) in answer.Headers) {
      http.Response.Headers[name] = value;
    }
    if (answer.Json is { } json) {
      http.Response.ContentType = "application/json";
      await http.Response.WriteAsync(json, http.RequestAborted).ConfigureAwait(false);
    }
  }
}
