// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>
/// Decides whether a service applies a fleet request (#2713). Every receiving service asks it, so a compromised or
/// misconfigured sender cannot loosen the fleet. Register the application's own with
/// <see cref="OperatingModeFleetServiceCollectionExtensions.AddOperatingModeChangeAuthorizer{TAuthorizer}"/>; the default
/// (<see cref="DefaultOperatingModeChangeAuthorizer"/>) allows every tightening and rejects every loosening.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#authorization</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs:DefaultAuthorizer_AllowsTightening_RejectsLooseningAsync</tests>
public interface IOperatingModeChangeAuthorizer {
  /// <summary>Decides whether to apply <see cref="OperatingModeChangeContext.Request"/>.</summary>
  /// <param name="context">The request and what applying it would do.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Allow, or a rejection with its reason.</returns>
  ValueTask<OperatingModeAuthorization> AuthorizeAsync(OperatingModeChangeContext context, CancellationToken cancellationToken);
}

/// <summary>A fleet request and what applying it would do to this service.</summary>
/// <param name="Request">The request.</param>
/// <param name="Current">The effective state now.</param>
/// <param name="Proposed">The effective state if it is applied.</param>
/// <docs>operations/operating-mode/system-commands-and-events#authorization</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs:DefaultAuthorizer_AllowsTightening_RejectsLooseningAsync</tests>
public sealed record OperatingModeChangeContext(
    RequestOperatingModeChange Request, OperatingStateSnapshot Current, OperatingStateSnapshot Proposed) {
  /// <summary>Whether applying it loosens no capability: it only tightens, or changes nothing.</summary>
  public bool IsTightening => !Current.IsLoosenedBy(Proposed);
}

/// <summary>An authorizer's answer.</summary>
/// <param name="Allowed">Whether the request is applied.</param>
/// <param name="Reason">Why it is rejected; null when allowed.</param>
/// <docs>operations/operating-mode/system-commands-and-events#authorization</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs:DefaultAuthorizer_AllowsTightening_RejectsLooseningAsync</tests>
public readonly record struct OperatingModeAuthorization(bool Allowed, string? Reason) {
  /// <summary>Apply it.</summary>
  /// <returns>The answer.</returns>
  public static OperatingModeAuthorization Allow() => new(true, null);

  /// <summary>Refuse it.</summary>
  /// <param name="reason">Why; reported in <see cref="OperatingModeChangeRejected"/>.</param>
  /// <returns>The answer.</returns>
  public static OperatingModeAuthorization Reject(string reason) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    return new(false, reason);
  }
}

/// <summary>
/// The authorizer a service uses when the application registers none: every tightening is applied, every loosening is
/// rejected. Isolating is always safe, and the person who notices an incident first may hold no operator role; loosening
/// is where harm comes from, so it takes a decision the application makes.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#authorization</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs:DefaultAuthorizer_AllowsTightening_RejectsLooseningAsync</tests>
public sealed class DefaultOperatingModeChangeAuthorizer : IOperatingModeChangeAuthorizer {
  /// <inheritdoc />
  public ValueTask<OperatingModeAuthorization> AuthorizeAsync(OperatingModeChangeContext context, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(context);
    return ValueTask.FromResult(context.IsTightening
      ? OperatingModeAuthorization.Allow()
      : OperatingModeAuthorization.Reject(
        "the default authorizer rejects every loosening; register an IOperatingModeChangeAuthorizer to decide who may loosen"));
  }
}
