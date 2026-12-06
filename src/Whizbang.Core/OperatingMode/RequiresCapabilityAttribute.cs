// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Attributes;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// Declares that a receptor's whole job is an external effect that needs <paramref name="capability"/> (#2714). The
/// source generator records it (no reflection), and every receptor invocation path applies the capability's outcome
/// before the receptor runs: Allow runs it; Suppress (and an Allowlist, which an attribute cannot judge without a
/// target) skips it, completing the message with a dry-run ledger row; Substitute runs the capability's substitute
/// instead; Hold parks an inbox message on the capability's lock (no attempt spent, no dead letter) until the
/// capability stops resolving to Hold, and later messages of its stream park behind it; Deny (and a Hold where nothing
/// can park, such as a direct dispatch or a host with no database driver) fails the attempt, so the message is retried
/// under the retry policy.
/// </summary>
/// <param name="capability">The capability the receptor's effect needs.</param>
/// <docs>operations/operating-mode/app-hooks#requires-capability</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/RequiresCapabilityTests.cs</tests>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class RequiresCapabilityAttribute(string capability) : Attribute {
  /// <summary>The capability the receptor's effect needs.</summary>
  public string Capability { get; } = capability;
}

/// <summary>
/// The receptors that carry <see cref="RequiresCapabilityAttribute"/>, as the source generator records them at module
/// initialization (#2714): read by the receptor interceptor, never found by reflection.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#requires-capability</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/RequiresCapabilityTests.cs:RequiresCapability_IsRecordedByTheGenerator_NoReflectionAsync</tests>
public static class RequiredCapabilities {
  private static readonly ConcurrentDictionary<Type, string> _byReceptor = new();

  /// <summary>Records that <paramref name="receptorType"/> needs <paramref name="capability"/>. Generated code calls it.</summary>
  /// <param name="receptorType">The receptor.</param>
  /// <param name="capability">The capability.</param>
  public static void Register(Type receptorType, string capability) {
    ArgumentNullException.ThrowIfNull(receptorType);
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    _byReceptor[receptorType] = capability;
  }

  /// <summary>Every capability a recorded receptor needs (#2714): what the operating mode's locks are kept for.</summary>
  public static IReadOnlyCollection<string> GetAll() => [.. _byReceptor.Values.Distinct(StringComparer.OrdinalIgnoreCase)];

  /// <summary>The capability <paramref name="receptorType"/> needs, or null when it declares none.</summary>
  /// <param name="receptorType">The receptor.</param>
  /// <returns>The capability, or null.</returns>
  public static string? Of(Type receptorType) {
    ArgumentNullException.ThrowIfNull(receptorType);
    return _byReceptor.GetValueOrDefault(receptorType);
  }
}

/// <summary>
/// Applies <see cref="RequiresCapabilityAttribute"/> on every receptor invocation path (#2714), as a receptor
/// interceptor: a receptor that declares no capability is allowed at once.
/// </summary>
/// <param name="gate">The external-effect gate, which decides and records.</param>
/// <param name="substitutes">The application's substitutes, run in place of a receptor under Substitute.</param>
/// <docs>operations/operating-mode/app-hooks#requires-capability</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/RequiresCapabilityTests.cs</tests>
public sealed class RequiresCapabilityInterceptor(ExternalEffectGate gate, IEnumerable<IExternalEffectSubstitute> substitutes) : IReceptorInterceptor {
  private readonly ExternalEffectGate _gate = gate ?? throw new ArgumentNullException(nameof(gate));
  private readonly IReadOnlyList<IExternalEffectSubstitute> _substitutes = [.. substitutes ?? throw new ArgumentNullException(nameof(substitutes))];

  /// <inheritdoc />
  public ValueTask<InterceptorResult> CanInvokeAsync(
      Type receptorType, IMessageEnvelope envelope, IScopeContext? context, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(receptorType);
    if (RequiredCapabilities.Of(receptorType) is not { } capability) {
      return ValueTask.FromResult(InterceptorResult.Allowed);
    }
    var target = TypeNameFormatter.ForLog(receptorType);
    ExternalEffectResult decision;
    try {
      decision = _gate.Decide(capability, string.Empty);
    } catch (CapabilityHeldException held) {
      // Inbox delivery parks the message on the capability's lock until it returns; any other path fails its attempt.
      return ValueTask.FromResult(InterceptorResult.Deny(DeniedAction.Throw, held.Message) with { HeldCapability = capability });
    } catch (CapabilityDeniedException denied) {
      return ValueTask.FromResult(InterceptorResult.Deny(DeniedAction.Throw, denied.Message));
    }
    return decision switch {
      ExternalEffectResult.Ran => ValueTask.FromResult(InterceptorResult.Allowed),
      ExternalEffectResult.Substituted when _substitutes.FirstOrDefault(s =>
        string.Equals(s.Capability, capability, StringComparison.OrdinalIgnoreCase)) is { } substitute =>
        _substituteAsync(substitute, capability, target, cancellationToken),
      _ => _suppressed(capability, target),
    };
  }

  private ValueTask<InterceptorResult> _suppressed(string capability, string target) {
    _gate.RecordSuppressed(capability, target);
    return ValueTask.FromResult(InterceptorResult.Deny(DeniedAction.DropQuiet, capability + " is suppressed in the current operating mode"));
  }

  private async ValueTask<InterceptorResult> _substituteAsync(
      IExternalEffectSubstitute substitute, string capability, string target, CancellationToken cancellationToken) {
    _ = await substitute.RunAsync(target, cancellationToken).ConfigureAwait(false);
    _gate.RecordSubstituted(capability);
    return InterceptorResult.Deny(DeniedAction.DropQuiet, capability + " is substituted in the current operating mode");
  }
}
