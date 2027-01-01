// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Health;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The operating state on managed-resource health (#2712): <see cref="ComponentState.PausedByDesign"/> while the
/// effective mode is not Normal, with the mode, the source that imposes it and its reason in the detail, so an isolated
/// copy says what it is on every dashboard. Under the default lenient policy that is Degraded for readiness: the
/// instance stays in rotation and the state stays visible.
/// </summary>
/// <param name="state">The operating state.</param>
/// <docs>operations/operating-mode/observability#health</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeObservabilityTests.cs:Isolated_ReportsPausedByDesign_WithTheModeAndReasonAsync</tests>
public sealed class OperatingModeHealthSource(IOperatingState state) : IWhizbangHealthSource {
  private readonly IOperatingState _state = state ?? throw new ArgumentNullException(nameof(state));

  /// <summary>The component id.</summary>
  public const string COMPONENT_NAME = "operating-mode";

  /// <inheritdoc />
  public string Component => COMPONENT_NAME;

  /// <inheritdoc />
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    var current = _state.Current;
    return ValueTask.FromResult(string.Equals(current.Mode, OperatingModes.NORMAL, StringComparison.Ordinal)
      ? new ComponentHealth(ComponentState.Operational, "Normal")
      : new ComponentHealth(ComponentState.PausedByDesign,
        "operating mode " + current.Mode + " (" + current.ImposedBy + "): " + current.Reason));
  }
}
