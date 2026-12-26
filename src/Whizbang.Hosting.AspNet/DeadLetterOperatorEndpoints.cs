// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;

namespace Whizbang.Hosting.AspNet;

/// <summary>
/// Source-genned JsonSerializerContext for the operator API responses. Keeps the
/// endpoint AOT-compatible without forcing reflection-based serialization.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IReadOnlyList<DeadLetterEntry>))]
[JsonSerializable(typeof(List<DeadLetterEntry>))]
[JsonSerializable(typeof(DeadLetterEntry))]
[JsonSerializable(typeof(DeadLetterOperatorEndpoints.ScanNowResponse))]
[JsonSerializable(typeof(IReadOnlyList<HeldCohort>))]
[JsonSerializable(typeof(HeldCohort))]
[JsonSerializable(typeof(DeadLetterOperatorEndpoints.CohortReleaseResult))]
[JsonSerializable(typeof(DeadLetterOperatorEndpoints.CohortGiveUpResult))]
internal partial class DeadLetterOperatorJsonContext : JsonSerializerContext;

/// <summary>
/// Opt-in operator HTTP endpoints for the Whizbang internal DLQ. Wraps the SQL functions
/// from migrations 050 + 051 so operators can drive recovery without raw psql access.
/// </summary>
/// <remarks>
/// <para>
/// Mount via:
/// <code>
/// app.MapWhizbangDeadLetterEndpoints();              // default path "/whizbang/dlq"
/// app.MapWhizbangDeadLetterEndpoints("/admin/dlq");  // custom path
/// </code>
/// </para>
/// <para>
/// Endpoints (all unauthenticated by default — wrap in <c>.RequireAuthorization()</c> or
/// equivalent before exposing publicly):
/// </para>
/// <list type="bullet">
///   <item><description><c>GET  /whizbang/dlq/due?max=200</c> — list rows ready for recovery</description></item>
///   <item><description><c>POST /whizbang/dlq/{id}/retry</c> — schedule the row for immediate retry</description></item>
///   <item><description><c>POST /whizbang/dlq/{id}/hold</c> — mark HoldForReview (no auto-retry)</description></item>
///   <item><description><c>POST /whizbang/dlq/{id}/give-up</c> — mark PermanentlyFailed</description></item>
///   <item><description><c>POST /whizbang/dlq/scan-now?generation={gen}</c> — manual replay sweep</description></item>
///   <item><description><c>POST /whizbang/dlq/cohorts/{fingerprint}/give-up?note=...</c>: settle a held cohort (#3077)</description></item>
/// </list>
/// </remarks>
/// <docs>operations/dead-letter-queue/operator-api</docs>
public static class DeadLetterOperatorEndpoints {
  private const string JSON_CONTENT_TYPE = "application/json";


  /// <summary>
  /// Maps the operator endpoints under the configured prefix (default <c>/whizbang/dlq</c>).
  /// Returns the <see cref="RouteGroupBuilder"/> so callers can chain
  /// <c>.RequireAuthorization()</c> / <c>.RequireHost()</c> etc.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "ASP0018:Unused route parameter", Justification = "The handlers are RequestDelegates so the map stays ahead-of-time compatible; the cohort-release handler reads the fingerprint from the route values.")]
  public static RouteGroupBuilder MapWhizbangDeadLetterEndpoints(
      this IEndpointRouteBuilder endpoints,
      string prefix = "/whizbang/dlq") {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(prefix);
    var group = endpoints.MapGroup(prefix);

    group.MapGet("/due", _handleDueAsync);
    group.MapPost("/{id:guid}/retry", _handleRetryAsync);
    group.MapPost("/{id:guid}/hold", _handleHoldAsync);
    group.MapPost("/{id:guid}/give-up", _handleGiveUpAsync);
    group.MapPost("/scan-now", _handleScanNowAsync);
    group.MapGet("/cohorts", _handleCohortsAsync);
    group.MapPost("/cohorts/{fingerprint}/release", _handleCohortReleaseAsync);
    group.MapPost("/cohorts/{fingerprint}/give-up", _handleCohortGiveUpAsync);

    return group;
  }

  private static async Task _handleCohortsAsync(HttpContext http) {
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    var cohorts = await svc.ListHeldCohortsAsync(http.RequestAborted).ConfigureAwait(false);
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(
      http.Response.Body, cohorts,
      DeadLetterOperatorJsonContext.Default.IReadOnlyListHeldCohort,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static async Task _handleCohortReleaseAsync(HttpContext http) {
    var fingerprint = http.Request.RouteValues["fingerprint"]?.ToString();
    if (string.IsNullOrWhiteSpace(fingerprint)) {
      http.Response.StatusCode = StatusCodes.Status400BadRequest;
      return;
    }
    var staggerMinutes = 30;
    if (http.Request.Query.TryGetValue("staggerMinutes", out var s) && int.TryParse(s, out var parsed)) {
      staggerMinutes = parsed;
    }
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    // Operator release goes through the SAME staggered-eligibility path as the campaigns:
    // there is no firehose endpoint, by design.
    var released = await svc.ReleaseHeldCohortAsync(
      fingerprint, TimeSpan.FromMinutes(staggerMinutes), http.RequestAborted).ConfigureAwait(false);
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(
      http.Response.Body, new CohortReleaseResult(fingerprint, released),
      DeadLetterOperatorJsonContext.Default.CohortReleaseResult,
      http.RequestAborted).ConfigureAwait(false);
  }

  /// <summary>
  /// Settles every held row of a cohort as permanently failed, with the operator's note (#3077): a cohort that will never
  /// be retried is given up in one call, never by hand-written SQL.
  /// </summary>
  /// <docs>operations/dead-letter-queue/operator-api</docs>
  /// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/DeadLetterOperatorEndpointsTests.cs:PostCohortGiveUp_SettlesTheHeldCohort_AndReportsCountAsync</tests>
  /// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/DeadLetterOperatorEndpointsTests.cs:PostCohortGiveUp_WithNoNote_SaysTheOperatorGaveUpAsync</tests>
  private static async Task _handleCohortGiveUpAsync(HttpContext http) {
    var fingerprint = http.Request.RouteValues["fingerprint"]!.ToString()!;
    var note = http.Request.Query.TryGetValue("note", out var given) && !string.IsNullOrWhiteSpace(given)
      ? given.ToString()
      : "given up by an operator through the operator API";
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    var settled = await svc.GiveUpHeldCohortAsync(fingerprint, note, http.RequestAborted).ConfigureAwait(false);
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(
      http.Response.Body, new CohortGiveUpResult(fingerprint, settled),
      DeadLetterOperatorJsonContext.Default.CohortGiveUpResult,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static async Task _handleDueAsync(HttpContext http) {
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    var max = 200;
    if (http.Request.Query.TryGetValue("max", out var maxStr) && int.TryParse(maxStr, out var parsed)) {
      max = parsed;
    }
    var entries = await svc.FetchDueAsync(maxCount: max, ct: http.RequestAborted).ConfigureAwait(false);
    http.Response.ContentType = JSON_CONTENT_TYPE;
    await JsonSerializer.SerializeAsync(
      http.Response.Body, entries,
      DeadLetterOperatorJsonContext.Default.IReadOnlyListDeadLetterEntry,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static async Task _handleRetryAsync(HttpContext http) {
    if (!_tryGetIdFromRoute(http, out var id)) {
      http.Response.StatusCode = StatusCodes.Status400BadRequest;
      return;
    }
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    await svc.ScheduleNextAttemptAsync(id, DateTimeOffset.UtcNow, http.RequestAborted).ConfigureAwait(false);
    http.Response.StatusCode = StatusCodes.Status204NoContent;
  }

  private static async Task _handleHoldAsync(HttpContext http) {
    if (!_tryGetIdFromRoute(http, out var id)) {
      http.Response.StatusCode = StatusCodes.Status400BadRequest;
      return;
    }
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    // #2860: an operator's hold, recorded as one, so nothing automatic makes the row due again.
    await svc.MarkHeldByOperatorAsync(id, http.RequestAborted).ConfigureAwait(false);
    http.Response.StatusCode = StatusCodes.Status204NoContent;
  }

  private static async Task _handleGiveUpAsync(HttpContext http) {
    if (!_tryGetIdFromRoute(http, out var id)) {
      http.Response.StatusCode = StatusCodes.Status400BadRequest;
      return;
    }
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    await svc.MarkPermanentlyFailedAsync(id, http.RequestAborted).ConfigureAwait(false);
    http.Response.StatusCode = StatusCodes.Status204NoContent;
  }

  private static async Task _handleScanNowAsync(HttpContext http) {
    var svc = http.RequestServices.GetRequiredService<IDeadLetterRecoveryService>();
    string? gen = null;
    if (http.Request.Query.TryGetValue("generation", out var genStr)) {
      gen = genStr.ToString();
    }
    if (string.IsNullOrEmpty(gen)) {
      var provider = http.RequestServices.GetRequiredService<IGenerationProvider>();
      gen = provider.GetGeneration();
    }
    // Operator-initiated replay is deliberate and interactive: no stagger (0), the operator
    // wants the re-offer now — the deploy-time replay is the one that paces itself (#669).
    var scheduled = await svc.ResetForGenerationAsync(gen, 0, http.RequestAborted).ConfigureAwait(false);
    http.Response.ContentType = JSON_CONTENT_TYPE;
    var response = new ScanNowResponse { Generation = gen, Scheduled = scheduled };
    await JsonSerializer.SerializeAsync(
      http.Response.Body, response,
      DeadLetterOperatorJsonContext.Default.ScanNowResponse,
      http.RequestAborted).ConfigureAwait(false);
  }

  private static bool _tryGetIdFromRoute(HttpContext http, out Guid id) {
    id = Guid.Empty;
    if (http.Request.RouteValues.TryGetValue("id", out var raw) && raw is string s && Guid.TryParse(s, out var parsed)) {
      id = parsed;
      return true;
    }
    return false;
  }

  /// <summary>Response DTO for the scan-now endpoint.</summary>
  /// <summary>An operator cohort release receipt.</summary>
  /// <param name="Fingerprint">The released cohort.</param>
  /// <param name="Released">Rows returned to Pending, staggered.</param>
  public sealed record CohortReleaseResult(string Fingerprint, int Released);

  /// <summary>The receipt of a cohort given up (#3077): its fingerprint and how many held rows were settled.</summary>
  /// <param name="Fingerprint">The cohort's error fingerprint.</param>
  /// <param name="Settled">How many held rows were marked permanently failed.</param>
  /// <docs>operations/dead-letter-queue/operator-api</docs>
  public sealed record CohortGiveUpResult(string Fingerprint, int Settled);

  public sealed class ScanNowResponse {
    /// <summary>The generation tag that was passed (or auto-resolved).</summary>
    /// <tests>tests/Whizbang.Packages.Component.Tests/JsonAbsentMemberDefaultTests.cs:EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync</tests>
    public string Generation { get; init => field = value ?? ""; } = "";
    /// <summary>Number of DLQ rows scheduled for immediate retry.</summary>
    public int Scheduled { get; init; }
  }
}
