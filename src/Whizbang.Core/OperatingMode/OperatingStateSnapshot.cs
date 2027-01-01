// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>Where a restriction of the operating state comes from (#2712).</summary>
/// <docs>operations/operating-mode/changing-the-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStatePrecedenceTests.cs</tests>
public enum OperatingStateSource {
  /// <summary>
  /// <c>Whizbang:OperatingMode</c>: the floor. A restore brings the source environment's rows back, so no other source
  /// may loosen what configuration sets.
  /// </summary>
  Configuration = 0,

  /// <summary>A runtime request (<see cref="IOperatingModeController.RequestAsync"/>), persisted and shared by every instance.</summary>
  Runtime = 1,

  /// <summary>The environment fence: a restored or moved database, or a broker another environment owns.</summary>
  Fence = 2,

  /// <summary>
  /// A fleet-wide request over the bus (#2713), persisted and shared like a runtime request. It may tighten anything and
  /// release only what a runtime or fleet request imposed.
  /// </summary>
  Fleet = 3,

  /// <summary>
  /// This instance's own datastore connection (#2988): imposed while the datastore cannot be reached, lifted when it
  /// answers. Never persisted and never shared; another instance may still reach it.
  /// </summary>
  Datastore = 4,
}

/// <summary>One source's restriction: the mode it imposes and why.</summary>
/// <param name="Source">The source.</param>
/// <param name="Mode">The mode it imposes (canonical).</param>
/// <param name="Reason">Why.</param>
/// <param name="Actor">Who asked; the source's own name when nobody did.</param>
/// <param name="Since">When it was imposed.</param>
/// <docs>operations/operating-mode/changing-the-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStatePrecedenceTests.cs</tests>
public sealed record OperatingStateImposition(
    OperatingStateSource Source, string Mode, string Reason, string Actor, DateTimeOffset Since);

/// <summary>
/// The effective operating state at one moment (#2712): every source's restriction, the fence's verdict, and the
/// outcome of each capability, which is the most restrictive outcome any source imposes. Immutable.
/// </summary>
/// <remarks>
/// <para>These rules sit over the matrix and no configuration loosens them:</para>
/// <list type="bullet">
/// <item>Until the state is resolved (the fence has run and the persisted runtime state is read), the messaging
/// capabilities and schedules are held, when a fence or store is registered.</item>
/// <item>On a protected namespace (another environment's, or any listed namespace once the fence has found a restored
/// copy), every messaging capability is held, in every mode.</item>
/// <item>While this instance cannot reach its datastore, consuming is held in every mode (#2988): a message taken then
/// could be lost, because nothing can be stored.</item>
/// <item>In Isolated (or a custom mode based on it), a messaging capability the matrix allows is held unless the
/// broker is fenced: bound to this database in its place, or to a restored copy's own provisional binding.</item>
/// </list>
/// </remarks>
/// <docs>operations/operating-mode/modes-and-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStatePrecedenceTests.cs</tests>
public sealed class OperatingStateSnapshot {
  private readonly OperatingModeMatrix _matrix;
  private readonly bool _needsResolution;
  private readonly bool _isolating;

  /// <summary>Composes a snapshot.</summary>
  /// <param name="matrix">The mode-to-capability matrix.</param>
  /// <param name="impositions">Every source's restriction; configuration is always present.</param>
  /// <param name="isResolved">Whether the fence has run and the persisted state has been read.</param>
  /// <param name="needsResolution">Whether anything (a fence, a store) must run before the state is resolved.</param>
  /// <param name="fence">The fence's verdict; null when no fence is registered or it has not run.</param>
  /// <param name="brokerProtected">Whether the broker is a namespace protected against this instance.</param>
  /// <param name="sequence">The persisted runtime state's sequence this snapshot reflects; 0 when none.</param>
  /// <param name="since">When the effective mode last changed.</param>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "An immutable value composed in one place (the engine); each parameter is one fact of the state, and a builder would only move the list.")]
  public OperatingStateSnapshot(
      OperatingModeMatrix matrix,
      IReadOnlyList<OperatingStateImposition> impositions,
      bool isResolved,
      bool needsResolution,
      EnvironmentFenceResult? fence,
      bool brokerProtected,
      long sequence,
      DateTimeOffset since) {
    ArgumentNullException.ThrowIfNull(matrix);
    ArgumentNullException.ThrowIfNull(impositions);
    _matrix = matrix;
    Impositions = impositions;
    IsResolved = isResolved;
    _needsResolution = needsResolution;
    Fence = fence;
    BrokerProtected = brokerProtected;
    Sequence = sequence;
    Since = since;
    var winner = impositions
      .OrderByDescending(i => matrix.RankOf(i.Mode))
      .ThenByDescending(i => _sourcePrecedence(i.Source))
      .FirstOrDefault();
    Mode = winner?.Mode ?? OperatingModes.NORMAL;
    _isolating = impositions.Any(i => matrix.RankOf(i.Mode) >= OperatingModes.RankOf(OperatingModes.ISOLATED));
    Reason = winner?.Reason ?? "nothing is configured";
    ImposedBy = winner?.Source ?? OperatingStateSource.Configuration;
  }

  /// <summary>The effective mode: the most restrictive mode any source imposes.</summary>
  public string Mode { get; }

  /// <summary>Why the effective mode holds: the reason of the source that imposes it.</summary>
  public string Reason { get; }

  /// <summary>The source that imposes the effective mode.</summary>
  public OperatingStateSource ImposedBy { get; }

  /// <summary>When the effective mode last changed.</summary>
  public DateTimeOffset Since { get; }

  /// <summary>Every source's restriction.</summary>
  public IReadOnlyList<OperatingStateImposition> Impositions { get; }

  /// <summary>Whether the fence has run and the persisted state has been read.</summary>
  public bool IsResolved { get; }

  /// <summary>The fence's verdict; null when no fence is registered or it has not run.</summary>
  public EnvironmentFenceResult? Fence { get; }

  /// <summary>Whether this instance reaches its datastore (#2988), as its last probe found; true when nothing watches it.</summary>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateDatastoreTests.cs</tests>
  public bool DatastoreReachable { get; init; } = true;

  /// <summary>Whether the broker is one of the protected namespaces.</summary>
  public bool BrokerProtected { get; }

  /// <summary>The persisted runtime state's sequence this snapshot reflects; 0 when none.</summary>
  public long Sequence { get; }

  /// <summary>
  /// Whether the broker belongs to another environment as far as this instance can tell (#2713): a protected namespace,
  /// a broker carrying another environment's marker, or a restored copy on a broker that is not its own.
  /// </summary>
  public bool BrokerForeign =>
    BrokerProtected
    || Fence?.Verdict == EnvironmentFenceVerdict.ForeignBroker
    || Fence is { Verdict: EnvironmentFenceVerdict.RestoredCopy, BrokerFenced: false };

  /// <summary>
  /// Whether the operating-mode control topic may be used (#2713): the state is resolved and the broker is not
  /// <see cref="BrokerForeign"/>. The control topic is exempt from the messaging Hold, so an isolated fleet can still be
  /// moved; on a broker another environment owns nothing is consumed, the control topic included, so a copy's state
  /// comes only from its own environment.
  /// </summary>
  public bool ControlPlaneAllowed => (IsResolved || !_needsResolution) && !BrokerForeign;

  /// <summary>Whether the broker is fenced: bound to this environment by the fence and not protected.</summary>
  public bool BrokerFenced => Fence?.BrokerFenced == true && !BrokerProtected;

  /// <summary>The outcome of <paramref name="capability"/>.</summary>
  /// <param name="capability">A capability name.</param>
  /// <returns>The most restrictive outcome any source imposes, with the resolution and broker rules applied.</returns>
  public CapabilityOutcome Outcome(string capability) {
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    var outcome = CapabilityOutcome.Allow;
    foreach (var imposition in Impositions) {
      outcome = CapabilityOutcomes.MostRestrictive(outcome, _matrix.Outcome(imposition.Mode, capability));
    }
    if (_needsResolution && !IsResolved && OperatingCapabilities.WaitsForResolution(capability)) {
      outcome = CapabilityOutcomes.MostRestrictive(outcome, CapabilityOutcome.Hold);
    }
    if (OperatingCapabilities.IsMessaging(capability) && (BrokerProtected || (_isolating && !BrokerFenced))) {
      outcome = CapabilityOutcomes.MostRestrictive(outcome, CapabilityOutcome.Hold);
    }
    if (!DatastoreReachable && string.Equals(capability, OperatingCapabilities.MESSAGING_CONSUME, StringComparison.OrdinalIgnoreCase)) {
      outcome = CapabilityOutcomes.MostRestrictive(outcome, CapabilityOutcome.Hold);
    }
    return outcome;
  }

  /// <summary>
  /// Whether an effect on <paramref name="target"/> may happen under <paramref name="capability"/>: true for Allow;
  /// for Allowlist, true when every source whose mode allowlists the capability accepts the target; false otherwise.
  /// </summary>
  /// <param name="capability">A capability name.</param>
  /// <param name="target">What the effect reaches: an address, a host, a domain.</param>
  /// <returns>Whether it may happen.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs:Allowlist_AcceptsListedTargetsAndDomains_InheritsFromTheBaseModeAsync</tests>
  public bool Allows(string capability, string target) {
    ArgumentNullException.ThrowIfNull(target);
    return Outcome(capability) switch {
      CapabilityOutcome.Allow => true,
      CapabilityOutcome.Allowlist => Impositions
        .Where(i => _matrix.Outcome(i.Mode, capability) == CapabilityOutcome.Allowlist)
        .All(i => _matrix.AllowlistAccepts(i.Mode, capability, target)),
      _ => false,
    };
  }

  /// <summary>True when <paramref name="capability"/>'s outcome is <see cref="CapabilityOutcome.Allow"/>.</summary>
  /// <param name="capability">A capability name.</param>
  /// <returns>Whether it is allowed.</returns>
  public bool Can(string capability) => Outcome(capability) == CapabilityOutcome.Allow;

  /// <summary>
  /// Whether moving from this snapshot to <paramref name="next"/> loosens any capability: a loosening is told to
  /// participants first, who may veto it.
  /// </summary>
  /// <param name="next">The next snapshot.</param>
  /// <returns>Whether any capability becomes less restrictive.</returns>
  public bool IsLoosenedBy(OperatingStateSnapshot next) {
    ArgumentNullException.ThrowIfNull(next);
    return _capabilities(next).Any(c => next.Outcome(c) < Outcome(c));
  }

  /// <summary>
  /// Whether moving to <paramref name="next"/> changes any capability's outcome, the effective mode, or whether the
  /// datastore is reachable.
  /// </summary>
  /// <param name="next">The next snapshot.</param>
  /// <returns>Whether anything a reader can see changes.</returns>
  public bool Differs(OperatingStateSnapshot next) {
    ArgumentNullException.ThrowIfNull(next);
    return !string.Equals(Mode, next.Mode, StringComparison.Ordinal)
      || DatastoreReachable != next.DatastoreReachable
      || _capabilities(next).Any(c => next.Outcome(c) != Outcome(c));
  }

  /// <summary>Every capability the matrix knows, with its outcome.</summary>
  /// <returns>Capability name to outcome.</returns>
  public IReadOnlyDictionary<string, CapabilityOutcome> Outcomes() =>
    _matrix.GetCapabilities().ToDictionary(c => c, Outcome, StringComparer.OrdinalIgnoreCase);

  private IEnumerable<string> _capabilities(OperatingStateSnapshot next) =>
    _matrix.GetCapabilities().Union(next._matrix.GetCapabilities(), StringComparer.OrdinalIgnoreCase);

  private static int _sourcePrecedence(OperatingStateSource source) => source switch {
    OperatingStateSource.Datastore => 4,
    OperatingStateSource.Fence => 3,
    OperatingStateSource.Configuration => 2,
    OperatingStateSource.Fleet => 1,
    _ => 0,
  };
}
