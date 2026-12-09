// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Health;

/// <summary>
/// A health hook for one Whizbang-managed resource (the event-store/DB, transport, offload store,
/// worker pipeline, schema initializer, signal bus, temporal engine, …). Each provider implements
/// this to report <em>its own</em> raw state — only it can tell whether it is genuinely broken. The
/// framework (<see cref="WhizbangHealthAggregator"/>) overlays lifecycle + policy to produce the
/// effective liveness/readiness answer, so consumers never hand-roll a naive check against
/// Whizbang's internal tables.
/// </summary>
/// <docs>resilience/managed-resource-health</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthDiTests.cs:AddWhizbangManagedHealth_AggregatesRegisteredSourcesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/TransportHealthWiringTests.cs:RegisteredTransport_Disconnected_WhileMigrating_PausedByDesignAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/OffloadHealthWiringTests.cs:RegisteredStore_Unreachable_WhileRunning_FaultedAsync</tests>
public interface IWhizbangHealthSource {
  /// <summary>
  /// Stable component id used to key per-component policy overrides, e.g. <c>"event-store"</c>,
  /// <c>"transport"</c>, <c>"offload"</c>, <c>"workers"</c>, <c>"schema"</c>.
  /// </summary>
  string Component { get; }

  /// <summary>Reports this resource's current state. Must not throw for an intentional state.</summary>
  ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken);

  /// <summary>
  /// The worst state this source can report. The aggregator never reports the component worse than this, a source that
  /// does not answer included. Default <see cref="ComponentState.Faulted"/>: a source that declares nothing can report
  /// anything.
  /// </summary>
  /// <remarks>
  /// A source whose contract is "never Faulted" (a role nobody holds, this instance's partition share) declares
  /// <see cref="ComponentState.Degraded"/>, so a slow database read cannot turn it into a second, louder failure beside
  /// the database's own component (#2960).
  /// </remarks>
  /// <docs>resilience/managed-resource-health</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:ASourceWithADegradedCeiling_IsNeverFaulted_EvenPastTheWindowAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WhizbangHealthAggregatorFaultWindowTests.cs:ASourcesOwnAnswer_IsHeldToItsCeilingAsync</tests>
  ComponentState WorstState => ComponentState.Faulted;
}
