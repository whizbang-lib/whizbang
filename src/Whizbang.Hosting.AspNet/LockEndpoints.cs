// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Locks;

namespace Whizbang.Hosting.AspNet;

/// <summary>What the read-only lock endpoint answers: the holdings and the waiters, of one lock or of all.</summary>
/// <param name="Holdings">Every holding, with its key's waiter count and oldest waiter.</param>
/// <param name="Waiters">Every waiter, in request order.</param>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/LockEndpointsTests.cs</tests>
public sealed record LocksReport(IReadOnlyList<LockHolding> Holdings, IReadOnlyList<LockWaiterInfo> Waiters);

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
  UseStringEnumConverter = true)]
[JsonSerializable(typeof(LocksReport))]
internal sealed partial class LocksJsonContext : JsonSerializerContext;

/// <summary>
/// The named locks as a read-only endpoint (#1390): <c>GET /whizbang/locks</c> answers every holding and every waiter
/// from <see cref="ILockAdmin"/>, and <c>?lock=name</c> narrows both to one lock. Opt-in, and exempt from the availability
/// gate like the other status surfaces. It names operations, instances and keys, so map it behind the authorization the
/// application chooses. Releasing and canceling stay on <see cref="ILockAdmin"/>, which records who and why.
/// </summary>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/LockEndpointsTests.cs</tests>
public static class LockEndpoints {
  /// <summary>Maps the read-only lock endpoint.</summary>
  /// <param name="endpoints">The route builder.</param>
  /// <param name="pattern">The route; <c>/whizbang/locks</c> by default.</param>
  /// <returns>The endpoint's convention builder, for authorization and the rest.</returns>
  public static IEndpointConventionBuilder MapWhizbangLocks(this IEndpointRouteBuilder endpoints, string pattern = "/whizbang/locks") {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(pattern);
    endpoints.ServiceProvider.GetService<WhizbangAvailabilityExemptions>()?.Add(pattern);
    return endpoints.MapGet(pattern, _handleAsync);
  }

  private static async Task _handleAsync(HttpContext http) {
    var admin = http.RequestServices.GetRequiredService<ILockAdmin>();
    var lockName = http.Request.Query["lock"].FirstOrDefault() is { Length: > 0 } name ? name : null;
    var holdings = await admin.ListHoldingsAsync(lockName, http.RequestAborted).ConfigureAwait(false);
    var waiters = await admin.ListWaitersAsync(new LockFilter(LockName: lockName), http.RequestAborted).ConfigureAwait(false);
    http.Response.ContentType = "application/json";
    await JsonSerializer.SerializeAsync(http.Response.Body, new LocksReport(holdings, waiters), LocksJsonContext.Default.LocksReport,
      http.RequestAborted).ConfigureAwait(false);
  }
}
