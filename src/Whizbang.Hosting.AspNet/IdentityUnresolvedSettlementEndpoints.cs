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

/// <summary>Source-generated JSON for the identity settlement operator API, so the endpoint stays AOT-compatible.</summary>
[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IdentityUnresolvedSettlementEndpoints.SettleBody))]
[JsonSerializable(typeof(IdentityUnresolvedSettlementResult))]
[JsonSerializable(typeof(IdentityUnresolvedSettlementEndpoints.SettlementProblem))]
internal partial class IdentityUnresolvedSettlementJsonContext : JsonSerializerContext;

/// <summary>
/// Opt-in operator HTTP endpoint that settles the identity-unresolved rows of an origin that will never name its children's
/// ids, such as a retired service (#3070 follow-up), beside the exclusion, redelivery and dead-letter operator endpoints. It
/// calls <see cref="IIdentityUnresolvedSettlement"/>.
/// </summary>
/// <remarks>
/// <para>
/// Mount it on the service that holds the rows:
/// <code>
/// app.MapWhizbangIdentityUnresolvedSettlementEndpoints()          // default path "/whizbang/integrity/identity-unresolved"
///    .RequireAuthorization("operators");
/// </code>
/// </para>
/// <para>
/// <c>POST {prefix}/settle</c> takes <c>{ "originServiceId", "reason", "requestedBy", "maxRows"?, "cursor"? }</c> (a cursor:
/// <c>streamId</c>, <c>tenantScope</c>, <c>eventType</c>, as the previous answer's <c>nextCursor</c>) and answers <c>200</c>
/// with <c>{ "settled", "remaining", "nextCursor"? }</c>, or <c>400</c> for a request that names no origin, no reason, no
/// one who asked, or a bound outside 1 to 10,000. The endpoint is unauthenticated unless the host requires authorization on
/// the returned group, which it should before exposing it.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/IdentityUnresolvedSettlementEndpointsTests.cs</tests>
public static class IdentityUnresolvedSettlementEndpoints {
  private const string JSON_CONTENT_TYPE = "application/json";

  /// <summary>
  /// Maps the settlement endpoint under <paramref name="prefix"/> (default <c>/whizbang/integrity/identity-unresolved</c>).
  /// Returns the route group so the host can chain <c>.RequireAuthorization()</c>.
  /// </summary>
  /// <param name="endpoints">The host's endpoints.</param>
  /// <param name="prefix">The route prefix.</param>
  /// <returns>The route group.</returns>
  public static RouteGroupBuilder MapWhizbangIdentityUnresolvedSettlementEndpoints(
      this IEndpointRouteBuilder endpoints, string prefix = "/whizbang/integrity/identity-unresolved") {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(prefix);
    var group = endpoints.MapGroup(prefix);
    group.MapPost("/settle", _handleSettleAsync);
    return group;
  }

  private static async Task _handleSettleAsync(HttpContext http) {
    SettleBody? body;
    try {
      body = await JsonSerializer.DeserializeAsync(http.Request.Body, IdentityUnresolvedSettlementJsonContext.Default.SettleBody,
        http.RequestAborted).ConfigureAwait(false);
    } catch (JsonException ex) {
      await _problemAsync(http, StatusCodes.Status400BadRequest, "The body is not a settlement request: " + ex.Message).ConfigureAwait(false);
      return;
    }
    var settlement = http.RequestServices.GetRequiredService<IIdentityUnresolvedSettlement>();
    IdentityUnresolvedSettlementResult result;
    try {
      result = await settlement.SettleAsync(new IdentityUnresolvedSettlementRequest {
        OriginServiceId = body?.OriginServiceId ?? Guid.Empty,
        Reason = body?.Reason ?? "",
        RequestedBy = body?.RequestedBy ?? "",
        MaxRows = body?.MaxRows ?? IdentityUnresolvedSettlementRequest.DEFAULT_MAX_ROWS,
        Cursor = body?.Cursor is { } c ? new IdentityUnresolvedSettlementCursor(c.StreamId, c.TenantScope ?? "", c.EventType ?? "") : null,
      }, http.RequestAborted).ConfigureAwait(false);
    } catch (ArgumentException ex) {
      await _problemAsync(http, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
      return;
    }
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(http.Response.Body, result, IdentityUnresolvedSettlementJsonContext.Default.IdentityUnresolvedSettlementResult,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static async Task _problemAsync(HttpContext http, int status, string detail) {
    http.Response.StatusCode = status;
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(http.Response.Body, new SettlementProblem(detail),
      IdentityUnresolvedSettlementJsonContext.Default.SettlementProblem, http.RequestAborted).ConfigureAwait(false);
  }

  /// <summary>The body of <c>POST {prefix}/settle</c>; see <see cref="IdentityUnresolvedSettlementRequest"/> for each field.</summary>
  public sealed class SettleBody {
    /// <summary>The origin: required.</summary>
    public Guid? OriginServiceId { get; init; }

    /// <summary>Why: required.</summary>
    public string? Reason { get; init; }

    /// <summary>Who asked: required.</summary>
    public string? RequestedBy { get; init; }

    /// <summary>The most rows this call settles.</summary>
    public int? MaxRows { get; init; }

    /// <summary>Where to resume: the previous answer's <c>nextCursor</c>.</summary>
    public CursorBody? Cursor { get; init; }
  }

  /// <summary>A cursor in a request body; see <see cref="IdentityUnresolvedSettlementCursor"/>.</summary>
  public sealed class CursorBody {
    /// <summary>The last settled row's stream.</summary>
    public Guid StreamId { get; init; }

    /// <summary>The last settled row's tenant scope.</summary>
    public string? TenantScope { get; init; }

    /// <summary>The last settled row's event type.</summary>
    public string? EventType { get; init; }
  }

  /// <summary>Why a request was refused.</summary>
  /// <param name="Detail">The reason.</param>
  public sealed record SettlementProblem(string Detail);
}
