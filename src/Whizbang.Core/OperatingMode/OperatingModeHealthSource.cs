// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Health;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The operating state on managed-resource health (#2712): <see cref="ComponentState.PausedByDesign"/> while the
/// effective mode is not Normal, with the mode, the source that imposes it and its reason in the detail, so an isolated
/// copy says what it is on every dashboard. Under the default lenient policy that is Degraded for readiness: the
/// instance stays in rotation and the state stays visible. Disconnected (#2988) is <see cref="ComponentState.Faulted"/>,
/// which takes the instance out of rotation and never fails liveness; a datastore lost for less than the fault window is
/// <see cref="ComponentState.Degraded"/>.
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
    var detail = "operating mode " + current.Mode + " (" + current.ImposedBy + "): " + current.Reason;
    return ValueTask.FromResult(current switch {
      { Mode: OperatingModes.DISCONNECTED } => new ComponentHealth(ComponentState.Faulted, detail),
      { DatastoreReachable: false } => new ComponentHealth(ComponentState.Degraded,
        "the datastore cannot be reached; no message is pulled until it answers. " + detail),
      { Mode: OperatingModes.NORMAL } => new ComponentHealth(ComponentState.Operational, "Normal"),
      _ => new ComponentHealth(ComponentState.PausedByDesign, detail),
    });
  }
}
