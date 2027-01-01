// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.RunControl;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The application's operating state, owned by Whizbang (#2712): read it to decide whether an effect may happen. Code
/// checks a capability (<see cref="Can"/>, <see cref="Outcome"/>), never the mode name.
/// </summary>
/// <docs>operations/operating-mode/operating-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs</tests>
public interface IOperatingState {
  /// <summary>The current effective state.</summary>
  OperatingStateSnapshot Current { get; }

  /// <summary>The effective mode.</summary>
  string Mode => Current.Mode;

  /// <summary>Why the effective mode holds.</summary>
  string Reason => Current.Reason;

  /// <summary>When the effective mode last changed.</summary>
  DateTimeOffset Since => Current.Since;

  /// <summary>
  /// The run permit's state (#2045): the operating state and the run permit are one picture, so a reader sees both a
  /// pause and a mode from here.
  /// </summary>
  RunState RunState { get; }

  /// <summary>True when <paramref name="capability"/>'s outcome is Allow.</summary>
  /// <param name="capability">A capability name.</param>
  /// <returns>Whether it is allowed now.</returns>
  bool Can(string capability) => Current.Can(capability);

  /// <summary>The outcome of <paramref name="capability"/> now.</summary>
  /// <param name="capability">A capability name.</param>
  /// <returns>The outcome.</returns>
  CapabilityOutcome Outcome(string capability) => Current.Outcome(capability);

  /// <summary>Every source's restriction: what imposes the effective state.</summary>
  IReadOnlyList<OperatingStateImposition> Sources => Current.Impositions;

  /// <summary>
  /// Whether an effect on <paramref name="target"/> may happen under <paramref name="capability"/>: true for Allow,
  /// and for Allowlist when every restricting mode's allowlist accepts the target.
  /// </summary>
  /// <param name="capability">A capability name.</param>
  /// <param name="target">What the effect reaches: an address, a host, a domain.</param>
  /// <returns>Whether it may happen.</returns>
  bool Allows(string capability, string target) => Current.Allows(capability, target);

  /// <summary>Raised after every transition, with the new state.</summary>
  event Action<OperatingStateSnapshot>? Changed;

  /// <summary>
  /// Streams the state on every transition that changes what a reader sees, until <paramref name="cancellationToken"/>
  /// ends it. A transition that lands while the reader is busy is not lost: the next item is the state as it is then.
  /// </summary>
  /// <param name="cancellationToken">Ends the stream.</param>
  /// <returns>The state after each transition.</returns>
  IAsyncEnumerable<OperatingStateSnapshot> WatchAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Resolves the state once (reads the persisted runtime state and runs the environment fence), when anything needs
  /// resolving. Single-flight; a failure is not latched, so the next call tries again.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The resolved state.</returns>
  /// <exception cref="EnvironmentFenceException">The fence refused the start (<see cref="RestoreResponse.RefuseStart"/>).</exception>
  Task<OperatingStateSnapshot> EnsureResolvedAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Completes when <paramref name="capability"/> is allowed: at once when it is, otherwise on the transition that
  /// allows it. Resolves the state first. The signal for a worker that waits instead of polling.
  /// </summary>
  /// <param name="capability">A capability name.</param>
  /// <param name="cancellationToken">Ends the wait.</param>
  /// <returns>The state that allows it.</returns>
  Task<OperatingStateSnapshot> WhenAllowedAsync(string capability, CancellationToken cancellationToken = default);
}

/// <summary>
/// Changes the runtime source of the operating state (#2712). A runtime request tightens at once; it is refused when it
/// would loosen anything (past configuration, the fence, or an earlier runtime request). Only the release of a request
/// lifts its restriction, and nothing at runtime lifts what configuration or the environment fence imposes.
/// </summary>
/// <docs>operations/operating-mode/changing-the-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStatePrecedenceTests.cs</tests>
public interface IOperatingModeController {
  /// <summary>
  /// Requests <paramref name="mode"/> as the runtime source's mode, persisted and shared with every instance. Refused
  /// (<see cref="OperatingModeDiagnostics.LoosenRefused"/>) when it would loosen any capability's effective outcome.
  /// </summary>
  /// <param name="mode">The mode to request.</param>
  /// <param name="reason">Why; required, recorded in the history.</param>
  /// <param name="actor">Who; required, recorded in the history.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was accepted, its request id, and the effective state after it.</returns>
  /// <exception cref="ArgumentException">The mode is unknown or reserved.</exception>
  Task<OperatingModeRequestResult> RequestAsync(string mode, string reason, string actor, CancellationToken cancellationToken = default);

  /// <summary>
  /// Releases the runtime request <paramref name="requestId"/>, lifting its restriction. Refused when it is not the
  /// request in force, or when a participant vetoes the loosening.
  /// </summary>
  /// <param name="requestId">The id <see cref="RequestAsync"/> returned.</param>
  /// <param name="reason">Why; required.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was released, and the effective state after it.</returns>
  Task<OperatingModeRequestResult> ReleaseAsync(Guid requestId, string reason, string actor, CancellationToken cancellationToken = default);

  /// <summary>
  /// Binds the database and broker to where the instance runs now (audited), lifting the fence's restriction. The one way
  /// out of a restored-copy or foreign-broker verdict.
  /// </summary>
  /// <param name="reason">Why; required.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The effective state after the rebind.</returns>
  /// <exception cref="InvalidOperationException">No environment fence is registered.</exception>
  Task<OperatingStateSnapshot> RebindEnvironmentAsync(string reason, string actor, CancellationToken cancellationToken = default);

  /// <summary>
  /// Requests <paramref name="mode"/> for every service in <paramref name="scope"/> (#2713): publishes
  /// <see cref="Fleet.RequestOperatingModeChange"/> on the control topic every service subscribes to, under a fleet
  /// sequence newer than any this service has seen. Each receiving service (this one included) authorizes and applies
  /// it under the same precedence as a runtime request. With no transport registered it is applied to this service
  /// alone.
  /// </summary>
  /// <param name="mode">The mode to request; Normal releases what an earlier runtime or fleet request imposed.</param>
  /// <param name="scope">Which services it is for.</param>
  /// <param name="reason">Why; required, recorded by every receiving service.</param>
  /// <param name="actor">Who; required, recorded by every receiving service.</param>
  /// <param name="expiresAt">When set, the request releases itself at that time.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The request's id and sequence, and whether it was published or applied here alone.</returns>
  /// <exception cref="ArgumentException">The mode is unknown or reserved.</exception>
  Task<Fleet.OperatingModeFleetRequestResult> RequestFleetAsync(
      string mode, Fleet.OperatingModeScope scope, string reason, string actor, DateTimeOffset? expiresAt,
      CancellationToken cancellationToken = default);

  /// <summary>
  /// Requests <paramref name="mode"/> for every service in <paramref name="scope"/>, with no expiry (#2713); see
  /// <see cref="RequestFleetAsync(string, Fleet.OperatingModeScope, string, string, DateTimeOffset?, CancellationToken)"/>.
  /// </summary>
  /// <param name="mode">The mode to request.</param>
  /// <param name="scope">Which services it is for.</param>
  /// <param name="reason">Why; required.</param>
  /// <param name="actor">Who; required.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The request's id and sequence, and whether it was published or applied here alone.</returns>
  Task<Fleet.OperatingModeFleetRequestResult> RequestFleetAsync(
      string mode, Fleet.OperatingModeScope scope, string reason, string actor, CancellationToken cancellationToken = default) =>
    RequestFleetAsync(mode, scope, reason, actor, null, cancellationToken);
}

/// <summary>The answer to a runtime mode request or release.</summary>
/// <param name="Accepted">Whether it took effect.</param>
/// <param name="RequestId">The request's id (the one a release names); <see cref="Guid.Empty"/> when refused.</param>
/// <param name="RequestedMode">The mode requested (canonical); Normal for a release.</param>
/// <param name="Effective">The effective state afterward.</param>
/// <param name="Rejection">Why it was refused; null when accepted.</param>
/// <docs>operations/operating-mode/changing-the-mode#runtime-api</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStatePrecedenceTests.cs</tests>
public sealed record OperatingModeRequestResult(bool Accepted, Guid RequestId, string RequestedMode, OperatingStateSnapshot Effective, string? Rejection);

/// <summary>One transition of the operating state, as participants see it.</summary>
/// <param name="From">The state before.</param>
/// <param name="To">The state after.</param>
/// <param name="Source">The source whose change caused it.</param>
/// <param name="IsLoosening">Whether any capability becomes less restrictive.</param>
/// <docs>operations/operating-mode/framework-behavior</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs</tests>
public sealed record OperatingStateTransition(OperatingStateSnapshot From, OperatingStateSnapshot To, OperatingStateSource Source, bool IsLoosening);

/// <summary>A participant's answer to a coming transition.</summary>
/// <param name="Proceed">Whether the participant lets it go ahead.</param>
/// <param name="Reason">Why it vetoes; null when it proceeds.</param>
/// <docs>operations/operating-mode/framework-behavior</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs:Participant_IsCalledInTheDocumentedOrder_AndAVetoBlocksTheLooseningAsync</tests>
public readonly record struct OperatingModeVote(bool Proceed, string? Reason) {
  /// <summary>Let it go ahead.</summary>
  public static OperatingModeVote Go { get; } = new(true, null);

  /// <summary>Veto it. Honored only for a loosening: a tightening always happens.</summary>
  /// <param name="reason">Why.</param>
  /// <returns>The veto.</returns>
  public static OperatingModeVote Veto(string reason) => new(false, reason);
}

/// <summary>
/// Reacts to the operating state's transitions (#2712). Register with
/// <see cref="OperatingModeServiceCollectionExtensions.AddOperatingModeParticipant{TParticipant}"/>.
/// </summary>
/// <remarks>
/// On a tightening Whizbang closes its own gates first (the new state is visible and its workers have acted), then
/// tells participants. On a loosening participants are told first (and may veto it), and Whizbang opens its gates last.
/// </remarks>
/// <docs>operations/operating-mode/framework-behavior</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs</tests>
public interface IOperatingModeParticipant {
  /// <summary>Called before a loosening takes effect (may veto) and after a tightening has (the vote is ignored).</summary>
  /// <param name="transition">The transition.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The participant's vote.</returns>
  ValueTask<OperatingModeVote> OnTransitioningAsync(OperatingStateTransition transition, CancellationToken cancellationToken);

  /// <summary>Called once the transition has taken effect.</summary>
  /// <param name="transition">The transition.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the participant has acted.</returns>
  ValueTask OnTransitionedAsync(OperatingStateTransition transition, CancellationToken cancellationToken);
}

/// <summary>
/// A Whizbang gate that acts on a transition: closed before application participants hear of a tightening, opened after
/// they have prepared for a loosening. Whizbang's own workers implement it.
/// </summary>
/// <docs>operations/operating-mode/framework-behavior</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs:Tightening_ClosesWhizbangGatesBeforeParticipants_Loosening_OpensThemAfterAsync</tests>
public interface IOperatingModeGate {
  /// <summary>Acts on the new state: close or open the gate.</summary>
  /// <param name="state">The new state.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the gate has acted.</returns>
  Task ApplyAsync(OperatingStateSnapshot state, CancellationToken cancellationToken);
}

/// <summary>The persisted runtime source, shared by every instance of the service.</summary>
/// <param name="Mode">The mode the runtime source imposes.</param>
/// <param name="Reason">Why.</param>
/// <param name="Actor">Who.</param>
/// <param name="Sequence">The row's sequence: each request increments it, and an instance applies only a newer one.</param>
/// <param name="ChangedAt">When.</param>
/// <param name="BindingId">The environment binding it was requested under; a row from another binding is ignored.</param>
/// <param name="RequestId">The request in force; a release names it.</param>
/// <docs>operations/operating-mode/changing-the-mode#runtime-api</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs</tests>
public sealed record PersistedOperatingState(
    string Mode, string Reason, string Actor, long Sequence, DateTimeOffset ChangedAt, Guid? BindingId, Guid RequestId) {
  /// <summary>Which source wrote it: a runtime request on this service, or a fleet request (#2713).</summary>
  public OperatingStateSource Source { get; init; } = OperatingStateSource.Runtime;

  /// <summary>
  /// The highest fleet sequence this service has applied (#2713): the fencing token a fleet request must exceed. Kept
  /// whatever a runtime request writes over the row.
  /// </summary>
  public long FleetSequence { get; init; }

  /// <summary>The last fleet request applied (#2713); a delivery of it again is a duplicate.</summary>
  public Guid? FleetRequestId { get; init; }

  /// <summary>When the request in force releases itself (#2713); null when it does not.</summary>
  public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>
/// Where the runtime source is persisted (a single row) with its append-only history. The Postgres drivers register one;
/// without one a runtime request applies to this instance only.
/// </summary>
/// <docs>operations/operating-mode/changing-the-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs</tests>
public interface IOperatingStateStore {
  /// <summary>The persisted runtime state, or null when none was ever requested.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The state, or null.</returns>
  Task<PersistedOperatingState?> ReadAsync(CancellationToken cancellationToken);

  /// <summary>
  /// Persists a request (or a release, as Normal), appends its history row and announces it to every instance, in one
  /// transaction.
  /// </summary>
  /// <param name="mode">The requested mode; Normal for a release.</param>
  /// <param name="requestId">The request's id.</param>
  /// <param name="reason">Why.</param>
  /// <param name="actor">Who.</param>
  /// <param name="bindingId">The current environment binding, or null when no fence runs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The row as persisted, with its new sequence.</returns>
  Task<PersistedOperatingState> WriteAsync(string mode, Guid requestId, string reason, string actor, Guid? bindingId, CancellationToken cancellationToken);

  /// <summary>Appends a history row for a transition no request caused (a fence verdict, a rebind).</summary>
  /// <param name="source">The source.</param>
  /// <param name="fromMode">The effective mode before.</param>
  /// <param name="toMode">The effective mode after.</param>
  /// <param name="reason">Why.</param>
  /// <param name="actor">Who.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the row is written.</returns>
  Task RecordAsync(OperatingStateSource source, string fromMode, string toMode, string reason, string actor, CancellationToken cancellationToken);

  /// <summary>
  /// Persists a fleet request (#2713) as the runtime row (source Fleet), appends its history row and announces it, in
  /// one transaction, only when its fleet sequence is higher than the row's: the database decides between two instances
  /// that received the same request, or a late one.
  /// </summary>
  /// <param name="request">The request.</param>
  /// <param name="mode">Its mode, canonical.</param>
  /// <param name="bindingId">The current environment binding, or null when no fence runs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The row as persisted, or null when a request at least as new was applied first.</returns>
  Task<PersistedOperatingState?> WriteFleetAsync(
      Fleet.RequestOperatingModeChange request, string mode, Guid? bindingId, CancellationToken cancellationToken);
}
