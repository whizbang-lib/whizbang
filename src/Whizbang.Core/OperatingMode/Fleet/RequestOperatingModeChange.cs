// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>
/// A message of the operating-mode control plane (#2713): the fleet-wide request and the events every service emits.
/// Carried on <see cref="OperatingModeControlTopic"/>, which is exempt from the messaging Hold except on a broker the
/// environment fence says belongs to another environment. The exemption is decided on the payload's own type, so only
/// these types pass it.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#control-topic-exemption</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeControlTopicTests.cs</tests>
public interface IOperatingModeControlMessage : IControlPlaneMessage;

/// <summary>Which services a fleet request is for.</summary>
/// <param name="Services">The service names it is for; null for every service.</param>
/// <docs>operations/operating-mode/system-commands-and-events#request-operating-mode-change</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs:Scope_NamedServices_IncludesOnlyThoseServices_AllServicesEveryOneAsync</tests>
public sealed record OperatingModeScope(IReadOnlyList<string>? Services) {
  /// <summary>Every service in the fleet.</summary>
  public static OperatingModeScope AllServices { get; } = new((IReadOnlyList<string>?)null);

  /// <summary>Only the named services.</summary>
  /// <param name="services">The service names; at least one.</param>
  /// <returns>The scope.</returns>
  public static OperatingModeScope Only(params string[] services) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.Length == 0) {
      throw new ArgumentException("Name at least one service, or use AllServices.", nameof(services));
    }
    return new OperatingModeScope(services);
  }

  /// <summary>Whether <paramref name="service"/> is in this scope (names compare without regard to case).</summary>
  /// <param name="service">A service name.</param>
  /// <returns>Whether the request is for it.</returns>
  public bool Includes(string service) =>
    Services?.Contains(service, StringComparer.OrdinalIgnoreCase) != false;
}

/// <summary>
/// Changes the operating mode of every service in <paramref name="Scope"/> (#2713). Send it with
/// <see cref="IOperatingModeController.RequestFleetAsync(string, OperatingModeScope, string, string, DateTimeOffset?, CancellationToken)"/>;
/// Whizbang carries it on its control topic, which every service subscribes to with no application wiring. Each
/// receiving service authorizes it (<see cref="IOperatingModeChangeAuthorizer"/>) and applies it under the same
/// precedence as a runtime request: it may tighten anything and may release only what a runtime or fleet request
/// imposed, never configuration or the environment fence.
/// </summary>
/// <param name="TargetMode">The mode requested; Normal releases what an earlier runtime or fleet request imposed.</param>
/// <param name="Scope">Which services it is for.</param>
/// <param name="Reason">Why; recorded by every receiving service.</param>
/// <param name="Actor">Who asked; recorded by every receiving service.</param>
/// <param name="RequestId">The request's id: a request delivered twice is applied once.</param>
/// <param name="FleetSequence">
/// The fencing token: a service ignores a request whose sequence is not higher than the last one it applied, so a late
/// or replayed request never undoes a newer one.
/// </param>
/// <param name="ExpiresAt">When set, the request releases itself at that time.</param>
/// <docs>operations/operating-mode/system-commands-and-events#request-operating-mode-change</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs</tests>
[PinnedId("6f1d3a52-8c47-4e09-b2d1-7a5e9c0f3b84")]
public sealed record RequestOperatingModeChange(
    string TargetMode,
    OperatingModeScope Scope,
    string Reason,
    string Actor,
    Guid RequestId,
    long FleetSequence,
    DateTimeOffset? ExpiresAt) : ICommand, IOperatingModeControlMessage;
