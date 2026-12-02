// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Whizbang.Core;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Testing.OperatingMode;

/// <summary>
/// A guard test's view of a service's container (#2714): every outbound client must be gated, mapped or allowlisted.
/// Build the container the way the application does, declare its outbound types, and assert there are no findings, so
/// the next integration cannot skip the operating state without failing the build.
/// </summary>
/// <example>
/// <code>
/// var findings = OperatingModeGuard.FindUngatedClients(services, guard => {
///   guard.OutboundTypes&lt;IMailClient&gt;();
///   guard.Allow&lt;ITelemetryExporter&gt;("own collector inside the environment");
/// });
/// await Assert.That(findings).IsEmpty();
/// </code>
/// </example>
/// <docs>operations/operating-mode/app-hooks#guard-test</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/OperatingMode/OperatingModeGuardTests.cs</tests>
public static class OperatingModeGuard {
  /// <summary>
  /// The outbound clients <paramref name="services"/> registers without a gate: each declared outbound type that is not
  /// behind <c>AddExternalEffect</c> or allowlisted; every <see cref="HttpClient"/> or <see cref="HttpMessageHandler"/>
  /// registered directly rather than through <c>IHttpClientFactory</c> (which the operating state's filter gates); and
  /// an <c>IHttpClientFactory</c> without that filter. Each finding names the service type.
  /// </summary>
  /// <param name="services">The service collection, built as the application builds it.</param>
  /// <param name="configure">Declares the outbound types and the reviewed allowlist.</param>
  /// <returns>The findings; empty when every outbound client is gated, mapped or allowlisted.</returns>
  public static IReadOnlyList<string> FindUngatedClients(IServiceCollection services, Action<OperatingModeGuardBuilder> configure) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configure);
    var guard = new OperatingModeGuardBuilder();
    configure(guard);
    var gated = services.Select(d => d.ImplementationInstance).OfType<ExternalEffectRegistration>().Select(r => r.ServiceType).ToHashSet();
    var findings = new List<string>();
    foreach (var outbound in guard.Outbound.Where(t => !gated.Contains(t) && !guard.Allowed.ContainsKey(t))) {
      findings.Add(TypeNameFormatter.ForLog(outbound) + " is an outbound client that is neither gated (AddExternalEffect), mapped nor allowlisted");
    }
    foreach (var direct in services.Where(d => _isDirectHttp(d) && !guard.Allowed.ContainsKey(d.ServiceType)).Select(d => d.ServiceType).Distinct()) {
      findings.Add(TypeNameFormatter.ForLog(direct)
        + " is registered directly, so no request it sends passes the operating state; create it through IHttpClientFactory");
    }
    if (services.Any(d => d.ServiceType == typeof(IHttpClientFactory))
        && !services.Any(d => d.ServiceType == typeof(IHttpMessageHandlerBuilderFilter)
          && d.ImplementationType == typeof(OperatingModeHttpMessageHandlerBuilderFilter))) {
      findings.Add("IHttpClientFactory is registered without the operating state's filter; call AddWhizbangOperatingState");
    }
    return findings;
  }

  private static bool _isDirectHttp(ServiceDescriptor descriptor) =>
    descriptor.ServiceType == typeof(HttpClient) || typeof(HttpMessageHandler).IsAssignableFrom(descriptor.ServiceType);
}

/// <summary>What a guard test declares: the outbound types to check, and the reviewed allowlist.</summary>
/// <docs>operations/operating-mode/app-hooks#guard-test</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/OperatingMode/OperatingModeGuardTests.cs</tests>
public sealed class OperatingModeGuardBuilder {
  internal List<Type> Outbound { get; } = [];
  internal Dictionary<Type, string> Allowed { get; } = [];

  /// <summary>Declares <typeparamref name="T"/> an outbound client: it must be gated or allowlisted.</summary>
  /// <typeparam name="T">The client's service type.</typeparam>
  /// <returns>The same builder.</returns>
  public OperatingModeGuardBuilder OutboundTypes<T>() {
    Outbound.Add(typeof(T));
    return this;
  }

  /// <summary>Allowlists <typeparamref name="T"/>: reviewed, and allowed to leave in every mode.</summary>
  /// <typeparam name="T">The client's service type.</typeparam>
  /// <param name="reason">Why it may leave; required, so the review is on record.</param>
  /// <returns>The same builder.</returns>
  public OperatingModeGuardBuilder Allow<T>(string reason) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    Allowed[typeof(T)] = reason;
    return this;
  }
}
