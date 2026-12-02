// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>What became of an external effect the gate was asked to run (#2714).</summary>
/// <docs>operations/operating-mode/app-hooks#external-effect-gate</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs</tests>
public enum ExternalEffectResult {
  /// <summary>The effect ran.</summary>
  Ran = 0,

  /// <summary>The effect was skipped and recorded in the dry-run ledger.</summary>
  Suppressed = 1,

  /// <summary>The application's substitute ran in its place.</summary>
  Substituted = 2,
}

/// <summary>What the gate did with an effect.</summary>
/// <param name="Result">What became of it.</param>
/// <param name="Capability">The capability it needed.</param>
/// <param name="Outcome">The capability's outcome when it was asked.</param>
/// <docs>operations/operating-mode/app-hooks#external-effect-gate</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs</tests>
public record ExternalEffectOutcome(ExternalEffectResult Result, string Capability, CapabilityOutcome Outcome) {
  /// <summary>Whether the effect ran.</summary>
  public bool Ran => Result == ExternalEffectResult.Ran;

  /// <summary>Whether it was suppressed: the caller records the skip in its own model.</summary>
  public bool WasSuppressed => Result == ExternalEffectResult.Suppressed;

  /// <summary>Whether the substitute ran in its place.</summary>
  public bool WasSubstituted => Result == ExternalEffectResult.Substituted;
}

/// <summary>What the gate did with an effect that has a result, and the result.</summary>
/// <typeparam name="T">The effect's result.</typeparam>
/// <param name="Result">What became of it.</param>
/// <param name="Capability">The capability it needed.</param>
/// <param name="Outcome">The capability's outcome when it was asked.</param>
/// <param name="Value">The effect's (or the substitute's) result; default when it was suppressed.</param>
/// <docs>operations/operating-mode/app-hooks#external-effect-gate</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs</tests>
public sealed record ExternalEffectOutcome<T>(ExternalEffectResult Result, string Capability, CapabilityOutcome Outcome, T? Value)
  : ExternalEffectOutcome(Result, Capability, Outcome);

/// <summary>
/// Runs an application's external effect under the operating state (#2714): one call around the effect, so the effect
/// obeys the one state instead of a flag of the application's own.
/// </summary>
/// <remarks>
/// <para>By the capability's outcome:</para>
/// <list type="bullet">
/// <item><c>Allow</c>: the effect runs.</item>
/// <item><c>Allowlist</c>: it runs when the allowlist accepts the target; otherwise it is suppressed.</item>
/// <item><c>Substitute</c>: the application's substitute for the capability runs in its place
/// (<see cref="ExternalEffectServiceCollectionExtensions.AddExternalEffectSubstitute"/>); with none, it is suppressed.</item>
/// <item><c>Suppress</c>: it does not run; a dry-run ledger row is written, the
/// <c>whizbang.operating_mode.suppressed</c> counter counts it, and the caller gets a typed Suppressed result.</item>
/// <item><c>Hold</c>: an inline effect cannot wait, so it throws <see cref="CapabilityHeldException"/>; a caller in a
/// message handler fails its attempt and the message is retried.</item>
/// <item><c>Deny</c>: it throws <see cref="CapabilityDeniedException"/>.</item>
/// </list>
/// <para>The target is a short description for the ledger ("smtp", "payroll-api /employees"), never an address or a
/// payload; for an allowlisted capability it is what the allowlist judges (a host, a domain).</para>
/// </remarks>
/// <docs>operations/operating-mode/app-hooks#external-effect-gate</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs</tests>
public interface IExternalEffectGate {
  /// <summary>Runs <paramref name="effect"/> under <paramref name="capability"/>, or does not.</summary>
  /// <param name="capability">The capability the effect needs.</param>
  /// <param name="target">What it reaches, described for the ledger.</param>
  /// <param name="effect">The effect.</param>
  /// <param name="cancellationToken">Cancellation token, passed to the effect.</param>
  /// <returns>What became of it.</returns>
  /// <exception cref="CapabilityHeldException">The capability is held.</exception>
  /// <exception cref="CapabilityDeniedException">The capability is denied.</exception>
  Task<ExternalEffectOutcome> RunAsync(string capability, string target, Func<CancellationToken, Task> effect, CancellationToken cancellationToken = default);

  /// <summary>Runs <paramref name="effect"/> under <paramref name="capability"/>, or does not, and returns its result.</summary>
  /// <typeparam name="T">The effect's result.</typeparam>
  /// <param name="capability">The capability the effect needs.</param>
  /// <param name="target">What it reaches, described for the ledger.</param>
  /// <param name="effect">The effect.</param>
  /// <param name="cancellationToken">Cancellation token, passed to the effect.</param>
  /// <returns>What became of it, with its result.</returns>
  /// <exception cref="CapabilityHeldException">The capability is held.</exception>
  /// <exception cref="CapabilityDeniedException">The capability is denied.</exception>
  Task<ExternalEffectOutcome<T>> RunAsync<T>(string capability, string target, Func<CancellationToken, Task<T>> effect, CancellationToken cancellationToken = default);

  /// <summary>
  /// Runs a synchronous <paramref name="effect"/> under <paramref name="capability"/>, or does not. A substitute is
  /// asynchronous, so under Substitute a synchronous effect is suppressed.
  /// </summary>
  /// <typeparam name="T">The effect's result.</typeparam>
  /// <param name="capability">The capability the effect needs.</param>
  /// <param name="target">What it reaches, described for the ledger.</param>
  /// <param name="effect">The effect.</param>
  /// <returns>What became of it, with its result.</returns>
  /// <exception cref="CapabilityHeldException">The capability is held.</exception>
  /// <exception cref="CapabilityDeniedException">The capability is denied.</exception>
  ExternalEffectOutcome<T> Run<T>(string capability, string target, Func<T> effect);
}

/// <summary>
/// An application's stand-in for a capability's effects under <see cref="CapabilityOutcome.Substitute"/> (#2714): a
/// load test with realistic latency and no real partner. Register with
/// <see cref="ExternalEffectServiceCollectionExtensions.AddExternalEffectSubstitute"/>.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#external-effect-gate</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs</tests>
public interface IExternalEffectSubstitute {
  /// <summary>The capability it stands in for.</summary>
  string Capability { get; }

  /// <summary>Runs in place of the effect.</summary>
  /// <param name="target">What the effect would have reached.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The result the caller gets, when the effect has one; a result of another type gives the caller default.</returns>
  Task<object?> RunAsync(string target, CancellationToken cancellationToken);
}

/// <summary>One suppressed effect, as the dry-run ledger records it: never a payload, an address or other personal data.</summary>
/// <param name="Capability">The capability.</param>
/// <param name="Target">The caller's description of what the effect would have reached.</param>
/// <param name="Outcome">The capability's outcome (Suppress; Allowlist for a target the allowlist refused).</param>
/// <param name="Tenant">The tenant in scope, when there is one.</param>
/// <param name="Service">The service.</param>
/// <param name="Instance">The instance.</param>
/// <param name="Mode">The effective mode.</param>
/// <param name="RecordedAt">When.</param>
/// <docs>operations/operating-mode/modes-and-capabilities#dry-run-ledger</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs:DryRunLedger_RecordsCapabilityTargetTenantAndTime_AndNoPayloadAsync</tests>
public sealed record DryRunEntry(
    string Capability, string Target, CapabilityOutcome Outcome, string? Tenant, string Service, Guid Instance, string Mode,
    DateTimeOffset RecordedAt);

/// <summary>
/// Where suppressed effects are recorded (#2714): "what would this copy have sent?", by count and kind. Recording never
/// blocks the effect's caller. The Postgres drivers register one that writes <c>wh_operating_dry_run_ledger</c>; without
/// one each entry is logged.
/// </summary>
/// <docs>operations/operating-mode/modes-and-capabilities#dry-run-ledger</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs</tests>
public interface IDryRunLedger {
  /// <summary>Records <paramref name="entry"/>; returns at once.</summary>
  /// <param name="entry">The entry.</param>
  void Record(DryRunEntry entry);
}
