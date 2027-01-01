// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The operating mode on telemetry (#2712). Every Whizbang span carries <see cref="MODE_ATTRIBUTE"/> as the
/// effective mode when the span starts. <see cref="ResourceAttributes"/> and <see cref="LogScope"/> give the same facts
/// for a host's OpenTelemetry resource and for a log scope the host opens.
/// </summary>
/// <docs>operations/operating-mode/observability#telemetry-tag</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeObservabilityTests.cs:EffectiveMode_IsOnTheResourceAndEveryLogScope_AndUpdatesOnTransitionAsync</tests>
public static class OperatingModeTelemetry {
  /// <summary>The span and resource attribute carrying the effective mode.</summary>
  public const string MODE_ATTRIBUTE = "whizbang.operating_mode";

  /// <summary>The resource attribute carrying the environment id.</summary>
  public const string ENVIRONMENT_ATTRIBUTE = "whizbang.environment_id";

  /// <summary>The log-scope key carrying the effective mode.</summary>
  public const string MODE_SCOPE_KEY = "OperatingMode";

  /// <summary>The log-scope key carrying why the effective mode holds.</summary>
  public const string REASON_SCOPE_KEY = "OperatingModeReason";

  /// <summary>
  /// The resource attributes for <paramref name="state"/> now: the effective mode, and the environment id when one is
  /// set. Read them when the resource is built; spans carry the mode as it is when each starts.
  /// </summary>
  /// <param name="state">The operating state.</param>
  /// <returns>The attributes.</returns>
  public static IReadOnlyList<KeyValuePair<string, object>> ResourceAttributes(IOperatingState state) {
    ArgumentNullException.ThrowIfNull(state);
    var attributes = new List<KeyValuePair<string, object>> { new(MODE_ATTRIBUTE, state.Mode) };
    if (state is OperatingStateEngine { EnvironmentId: { } environmentId }) {
      attributes.Add(new KeyValuePair<string, object>(ENVIRONMENT_ATTRIBUTE, environmentId));
    }
    return attributes;
  }

  /// <summary>A log scope with the effective mode and its reason now: <c>logger.BeginScope(LogScope(state))</c>.</summary>
  /// <param name="state">The operating state.</param>
  /// <returns>The scope state.</returns>
  public static IReadOnlyList<KeyValuePair<string, object?>> LogScope(IOperatingState state) {
    ArgumentNullException.ThrowIfNull(state);
    return [new(MODE_SCOPE_KEY, state.Mode), new(REASON_SCOPE_KEY, state.Reason)];
  }
}
