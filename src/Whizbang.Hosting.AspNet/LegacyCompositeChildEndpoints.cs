// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;

namespace Whizbang.Hosting.AspNet;

/// <summary>Source-generated JSON for the legacy composite child operator API, so the endpoints stay AOT-compatible.</summary>
[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(LegacyCompositeChildEndpoints.ClearBody))]
[JsonSerializable(typeof(LegacyCompositeChildReport))]
[JsonSerializable(typeof(LegacyDuplicateCleanupResult))]
[JsonSerializable(typeof(LegacyCompositeChildEndpoints.LegacyChildProblem))]
internal partial class LegacyCompositeChildJsonContext : JsonSerializerContext;

/// <summary>
/// Opt-in operator HTTP endpoints over a store's legacy composite children (#3184), beside the exclusion, settlement and
/// redelivery operator endpoints. They call <see cref="ILegacyCompositeChildren"/>; an applied cleanup is done by the
/// integrity exclusion maintenance step.
/// </summary>
/// <remarks>
/// <para>
/// Mount them on the service that holds the children:
/// <code>
/// app.MapWhizbangLegacyCompositeChildEndpoints()                    // default path "/whizbang/integrity/legacy-children"
///    .RequireAuthorization("operators");
/// </code>
/// </para>
/// <list type="bullet">
///   <item><description><c>GET {prefix}?origin={id}</c> answers the identification: per origin, tenant, type and state
///   (<c>Placed</c>, <c>Excluded</c>, <c>EligibleDuplicate</c>, <c>Waiting</c>), the count and a sample of ids, and
///   whether a read stopped at its bound. <c>400</c> for an origin that is no service id.</description></item>
///   <item><description><c>POST {prefix}/clear</c> takes <c>{ "requestedBy", "reason"?, "originServiceId"?, "apply"? }</c>.
///   Without <c>apply</c> it is a report: <c>200</c> with what would be excluded. With <c>"apply": true</c>, <c>202</c> with
///   the queued exclusion request's id, which reverses it. <c>400</c> for a refused or unreadable request.</description></item>
/// </list>
/// <para>
/// The endpoints are unauthenticated unless the host requires authorization on the returned group, which it should before
/// exposing them.
/// </para>
/// </remarks>
/// <docs>resilience/legacy-composite-children#the-operator-endpoints</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/LegacyCompositeChildEndpointsTests.cs</tests>
public static class LegacyCompositeChildEndpoints {
  private const string JSON_CONTENT_TYPE = "application/json";

  /// <summary>
  /// Maps the legacy composite child endpoints under <paramref name="prefix"/> (default
  /// <c>/whizbang/integrity/legacy-children</c>). Returns the route group so the host can chain <c>.RequireAuthorization()</c>.
  /// </summary>
  /// <param name="endpoints">The host's endpoints.</param>
  /// <param name="prefix">The route prefix.</param>
  /// <returns>The route group.</returns>
  public static RouteGroupBuilder MapWhizbangLegacyCompositeChildEndpoints(
      this IEndpointRouteBuilder endpoints, string prefix = "/whizbang/integrity/legacy-children") {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(prefix);
    var group = endpoints.MapGroup(prefix);
    group.MapGet("/", _handleIdentifyAsync);
    group.MapPost("/clear", _handleClearAsync);
    return group;
  }

  private static async Task _handleIdentifyAsync(HttpContext http) {
    Guid? origin = null;
    if (http.Request.Query.TryGetValue("origin", out var raw)) {
      if (!Guid.TryParse(raw, out var parsed)) {
        await _problemAsync(http, StatusCodes.Status400BadRequest, "origin is not a service id").ConfigureAwait(false);
        return;
      }
      origin = parsed;
    }
    var report = await http.RequestServices.GetRequiredService<ILegacyCompositeChildren>()
      .IdentifyAsync(origin, http.RequestAborted).ConfigureAwait(false);
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(http.Response.Body, report, LegacyCompositeChildJsonContext.Default.LegacyCompositeChildReport,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static async Task _handleClearAsync(HttpContext http) {
    ClearBody? body;
    try {
      body = await JsonSerializer.DeserializeAsync(http.Request.Body, LegacyCompositeChildJsonContext.Default.ClearBody, http.RequestAborted)
        .ConfigureAwait(false);
    } catch (JsonException ex) {
      await _problemAsync(http, StatusCodes.Status400BadRequest, "The body is not a cleanup request: " + ex.Message).ConfigureAwait(false);
      return;
    }
    LegacyDuplicateCleanupResult result;
    try {
      result = await http.RequestServices.GetRequiredService<ILegacyCompositeChildren>().ClearDuplicatesAsync(
        new LegacyDuplicateCleanupRequest {
          RequestedBy = body?.RequestedBy ?? "",
          Reason = body?.Reason ?? LegacyDuplicateCleanupRequest.DEFAULT_REASON,
          OriginServiceId = body?.OriginServiceId,
          Apply = body?.Apply ?? false,
        }, http.RequestAborted).ConfigureAwait(false);
    } catch (ArgumentException ex) {
      await _problemAsync(http, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
      return;
    }
    http.Response.StatusCode = result.Applied ? StatusCodes.Status202Accepted : StatusCodes.Status200OK;
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(http.Response.Body, result, LegacyCompositeChildJsonContext.Default.LegacyDuplicateCleanupResult,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static async Task _problemAsync(HttpContext http, int status, string detail) {
    http.Response.StatusCode = status;
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(http.Response.Body, new LegacyChildProblem(detail),
      LegacyCompositeChildJsonContext.Default.LegacyChildProblem, http.RequestAborted).ConfigureAwait(false);
  }

  /// <summary>The body of <c>POST {prefix}/clear</c>; see <see cref="LegacyDuplicateCleanupRequest"/> for each field.</summary>
  public sealed class ClearBody {
    /// <summary>Who asked: required.</summary>
    public string? RequestedBy { get; init; }

    /// <summary>Why; the documented reason when omitted.</summary>
    public string? Reason { get; init; }

    /// <summary>Only this origin's duplicates.</summary>
    public Guid? OriginServiceId { get; init; }

    /// <summary>Exclude them; omitted or false reports only.</summary>
    public bool? Apply { get; init; }
  }

  /// <summary>Why a request was refused.</summary>
  /// <param name="Detail">The reason.</param>
  public sealed record LegacyChildProblem(string Detail);
}
