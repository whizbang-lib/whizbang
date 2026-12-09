// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Health;

/// <summary>
/// Configures how Whizbang maps managed-resource states to health, per component. The
/// <see cref="Default"/> policy applies to every component unless overridden in <see cref="Components"/>.
/// Default of defaults is <see cref="HealthPolicy.Lenient"/> — intentional states are Degraded-but-serving, so a
/// service stays ready and serving during a long startup migration.
/// </summary>
/// <docs>resilience/managed-resource-health</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthAggregatorTests.cs:StrictOverride_HoldsThatComponentOutOfRotationAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthAggregatorTests.cs:StrictOverride_DoesNotAffectOtherComponentsAsync</tests>
public sealed class WhizbangHealthOptions {
  /// <summary>Policy applied to any component without an explicit override. Defaults to <see cref="HealthPolicy.Lenient"/>.</summary>
  public HealthPolicy Default { get; set; } = HealthPolicy.Lenient;

  /// <summary>
  /// How long a single health source may take before the probe stops waiting for it and reports it as not answering.
  /// Default 2 seconds. A source that does not answer is Degraded until <see cref="FaultAfter"/> has passed, then Faulted.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A probe must always answer. Sources report on dependencies, and a dependency probe can block
  /// indefinitely: a network call inside a library that does not observe cancellation will not
  /// return and will not throw. Without a bound, one such source takes the entire health response
  /// with it, and the policy that says liveness is always healthy never gets to run.
  /// </para>
  /// <para>
  /// The consequence is worse for liveness than readiness. A readiness probe that hangs holds a pod
  /// out of rotation; a liveness probe that hangs makes kubelet kill a process that is running
  /// perfectly well, then do it again after every restart.
  /// </para>
  /// <para>
  /// Keep this comfortably under the probe's own timeout. A source that cannot answer in two
  /// seconds is not healthy, and saying so (as Degraded, inside the fault window) is more useful than
  /// waiting longer to find out. The source is handed a token canceled at this deadline.
  /// </para>
  /// </remarks>
  /// <docs>resilience/managed-resource-health#slow-sources</docs>
  public TimeSpan SourceTimeout { get; set; } = TimeSpan.FromSeconds(2);

  /// <summary>
  /// How long an observed dependency failure is reported as Degraded before it is reported as Faulted: a source that does
  /// not answer, throws or is canceled, and a connectivity probe that fails. Measured on the clock from the first failure
  /// since the last success; one success resets it. Default 30 seconds. Bindable as <c>Whizbang:Health:FaultAfter</c>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Every instance of a service shares its database, so when the database is slow every instance sees it at the same
  /// moment. Faulting readiness on the first failure took the whole fleet out of rotation together, which moves no
  /// traffic anywhere. Inside the window the failure is visible (Degraded, HTTP 200) and the instance stays in rotation; a
  /// dependency that stays down past it is Faulted and turns the instance not-ready, so a real outage is never masked.
  /// </para>
  /// <para>
  /// Measured in time, not in a count of failed probes: liveness, readiness and any other mapping share one aggregator,
  /// so a count would advance at whatever rate probes arrive. A Faulted state that is this instance's own (a halted
  /// lifecycle, a failed blocking startup step) is not windowed. <see cref="TimeSpan.Zero"/> reports the first failure as
  /// Faulted; a negative value is rejected. The orchestrator's own failure threshold adds to the window.
  /// </para>
  /// </remarks>
  /// <docs>resilience/managed-resource-health#slow-sources</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:FaultAfter_DefaultsTo30SecondsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:ASourceThatHasNotAnsweredForTheFaultWindow_IsFaultedAsync</tests>
  public TimeSpan FaultAfter { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// Per-component policy overrides keyed by <see cref="IWhizbangHealthSource.Component"/> — e.g. keep
  /// <c>"offload"</c> Strict while everything else is Lenient.
  /// </summary>
  public IDictionary<string, HealthPolicy> Components { get; } =
    new Dictionary<string, HealthPolicy>(StringComparer.Ordinal);

  /// <summary>The effective policy for a component: its override if present, otherwise <see cref="Default"/>.</summary>
  public HealthPolicy PolicyFor(string component) {
    ArgumentNullException.ThrowIfNull(component);
    return Components.TryGetValue(component, out var policy) ? policy : Default;
  }
}
