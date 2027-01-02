// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Text;
using Microsoft.AspNetCore.Http;
using Whizbang.Core.Workers;

namespace Whizbang.Hosting.AspNet;

/// <summary>
/// ASP.NET Core middleware that returns 503 Service Unavailable until <see cref="ISchemaReadyGate"/>
/// signals that database migrations have completed — <b>except</b> for a configurable set of exempt
/// paths (the health/probe endpoints), which always pass through. This lets a host that binds its
/// port before migrations finish (non-blocking schema init) keep answering its liveness/readiness
/// probes while still rejecting real API traffic until the schema is ready. Once ready, the middleware
/// is a pass-through. Place it early in the pipeline (before routing) to reject requests fast.
/// </summary>
/// <docs>resilience/database-availability-middleware</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Tests/DatabaseAvailabilityMiddlewareTests.cs</tests>
/// <remarks>
/// Creates the middleware. <paramref name="exemptPaths"/> is the set of path prefixes that always
/// pass through even before the schema is ready (<see langword="null"/> uses
/// <see cref="DefaultExemptPaths"/>); <paramref name="mode"/> selects whether every non-exempt
/// request is gated or only mutating ones (see <see cref="AvailabilityGateMode"/>);
/// <paramref name="dynamicExemptions"/> carries exemptions surfaces register for themselves at
/// mapping time (the startup status endpoint must not share a failure domain with what it reports on).
/// </remarks>
public class DatabaseAvailabilityMiddleware(
    RequestDelegate next, ISchemaReadyGate schemaReadyGate, IReadOnlyList<string>? exemptPaths,
    AvailabilityGateMode mode,
    WhizbangAvailabilityExemptions? dynamicExemptions,
    Whizbang.Core.OperatingMode.IOperatingState? operatingState) {
  /// <summary>Creates the middleware without the operating state: it gates on the schema alone.</summary>
  /// <param name="next">The next middleware.</param>
  /// <param name="schemaReadyGate">The schema-ready gate.</param>
  /// <param name="exemptPaths">Path prefixes that always pass through; null uses <see cref="DefaultExemptPaths"/>.</param>
  /// <param name="mode">Whether every non-exempt request is gated or only mutating ones.</param>
  /// <param name="dynamicExemptions">Exemptions surfaces register for themselves.</param>
  public DatabaseAvailabilityMiddleware(
      RequestDelegate next, ISchemaReadyGate schemaReadyGate, IReadOnlyList<string>? exemptPaths = null,
      AvailabilityGateMode mode = AvailabilityGateMode.AllNonExempt,
      WhizbangAvailabilityExemptions? dynamicExemptions = null)
    : this(next, schemaReadyGate, exemptPaths, mode, dynamicExemptions, null) {
  }

  /// <summary>The header a refused mutation carries: the effective operating mode (#2712).</summary>
  public const string OPERATING_MODE_HEADER = "X-Whizbang-Operating-Mode";
  /// <summary>
  /// Default exempt path prefixes: the standard liveness (<c>/alive</c>), readiness (<c>/health</c>)
  /// and version (<c>/version</c>) endpoints. A request whose path starts with one of these is never
  /// gated, so probes keep working while the schema initializes.
  /// </summary>
  public static readonly IReadOnlyList<string> DefaultExemptPaths = ["/alive", "/health", "/version"];

  private static readonly byte[] _responseBody = Encoding.UTF8.GetBytes(
    """{"error":"Service temporarily unavailable","reason":"schema_initializing"}""");

  private readonly RequestDelegate _next = next;
  private readonly ISchemaReadyGate _schemaReadyGate = schemaReadyGate;
  private readonly PathString[] _exemptPaths = [.. (exemptPaths ?? DefaultExemptPaths).Select(static p => new PathString(p))];
  private readonly WhizbangAvailabilityExemptions? _dynamicExemptions = dynamicExemptions;
  private readonly AvailabilityGateMode _mode = mode;
  private readonly Whizbang.Core.OperatingMode.IOperatingState? _operatingState = operatingState;

  /// <summary>
  /// Returns 503 with a JSON error body and Retry-After header when the schema gate has not yet
  /// signaled ready, or the instance is disconnected from its datastore (#2988), and the request is gated (not exempt
  /// and, in <see cref="AvailabilityGateMode.MutationsOnly"/> mode, a mutating request); otherwise delegates to the next
  /// middleware.
  /// </summary>
  public async Task InvokeAsync(HttpContext context) {
    if (!_schemaReadyGate.IsReady && !_isExempt(context.Request.Path) && _isGated(context.Request.Method)) {
      context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
      context.Response.Headers.RetryAfter = "30";
      context.Response.ContentType = "application/json";
      await context.Response.Body.WriteAsync(_responseBody, context.RequestAborted);
      return;
    }

    // #2988: while the instance is disconnected from its datastore, a request the gate covers is refused with the reason.
    // Under the default mode that is every mutation; a read then fails on the datastore itself, so a health endpoint the
    // gate does not know by path is never answered 503 here, which could restart the host.
    if (_operatingState is { Mode: Whizbang.Core.OperatingMode.OperatingModes.DISCONNECTED }
        && !_isExempt(context.Request.Path) && _isGated(context.Request.Method)) {
      context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
      context.Response.Headers[OPERATING_MODE_HEADER] = Whizbang.Core.OperatingMode.OperatingModes.DISCONNECTED;
      context.Response.Headers.RetryAfter = "30";
      context.Response.ContentType = "application/json";
      await context.Response.Body.WriteAsync(_disconnectedBody, context.RequestAborted);
      return;
    }

    // #2712: while the operating state does not accept new commands (ReadOnly), a mutation is answered 503 with the
    // mode; reads still serve, and exempt paths always pass.
    if (_operatingState is { } state && !_isExempt(context.Request.Path) && _isMutation(context.Request.Method)
        && !state.Can(Whizbang.Core.OperatingMode.OperatingCapabilities.COMMANDS_ACCEPT)) {
      context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
      context.Response.Headers[OPERATING_MODE_HEADER] = state.Mode;
      context.Response.ContentType = "application/json";
      await context.Response.Body.WriteAsync(_operatingModeBody, context.RequestAborted);
      return;
    }

    await _next(context);
  }

  private static readonly byte[] _disconnectedBody = Encoding.UTF8.GetBytes(
    """{"error":"Service temporarily unavailable","reason":"datastore_disconnected"}""");

  private static readonly byte[] _operatingModeBody = Encoding.UTF8.GetBytes(
    """{"error":"Service not accepting changes","reason":"operating_mode"}""");

  private static bool _isMutation(string method) =>
    !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method));

  private bool _isGated(string method) => _mode switch {
    AvailabilityGateMode.MutationsOnly => _isMutation(method),
    _ => true
  };

  private bool _isExempt(PathString path) {
    return _exemptPaths.Any(exempt => path.StartsWithSegments(exempt, StringComparison.OrdinalIgnoreCase))
      || _dynamicExemptions?.IsExempt(path) == true;
  }
}
