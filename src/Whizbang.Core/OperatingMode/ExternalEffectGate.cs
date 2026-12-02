// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Security;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The external-effect gate (#2714): runs, substitutes or suppresses an application's effect by its capability's
/// outcome, records every suppression in the dry-run ledger and counts it. The receptor attribute, the generated
/// decorator and the HTTP egress filter all decide through it, so every hook behaves the same.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#external-effect-gate</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs</tests>
public sealed partial class ExternalEffectGate : IExternalEffectGate {
  private readonly IOperatingState _state;
  private readonly IDryRunLedger _ledger;
  private readonly IReadOnlyList<IExternalEffectSubstitute> _substitutes;
  private readonly Func<OperatingModeIdentity> _identity;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly Counter<long>? _suppressed;
  private readonly Counter<long>? _substituted;

  /// <summary>Creates the gate.</summary>
  /// <param name="state">The operating state.</param>
  /// <param name="ledger">Where suppressions are recorded.</param>
  /// <param name="substitutes">The application's substitutes.</param>
  /// <param name="identity">The service and instance, for the ledger.</param>
  /// <param name="timeProvider">The clock.</param>
  /// <param name="logger">The logger.</param>
  /// <param name="meterFactory">Where the counters are created; null counts nothing.</param>
  public ExternalEffectGate(
      IOperatingState state, IDryRunLedger ledger, IEnumerable<IExternalEffectSubstitute> substitutes, Func<OperatingModeIdentity> identity,
      TimeProvider timeProvider, ILogger<ExternalEffectGate> logger, IMeterFactory? meterFactory) {
    ArgumentNullException.ThrowIfNull(state);
    ArgumentNullException.ThrowIfNull(ledger);
    ArgumentNullException.ThrowIfNull(substitutes);
    ArgumentNullException.ThrowIfNull(identity);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(logger);
    _state = state;
    _ledger = ledger;
    _substitutes = [.. substitutes];
    _identity = identity;
    _time = timeProvider;
    _logger = logger;
    if (meterFactory is not null) {
      var meter = meterFactory.Create(new MeterOptions(OperatingStateEngine.METER_NAME));
      _suppressed = meter.CreateCounter<long>(SUPPRESSED_COUNTER,
        description: "External effects the operating state suppressed (an allowlist refusal included), tagged capability.");
      _substituted = meter.CreateCounter<long>(SUBSTITUTED_COUNTER,
        description: "External effects a substitute ran in place of, tagged capability.");
    }
  }

  /// <summary>The counter of suppressed effects.</summary>
  public const string SUPPRESSED_COUNTER = "whizbang.operating_mode.suppressed";

  /// <summary>The counter of substituted effects.</summary>
  public const string SUBSTITUTED_COUNTER = "whizbang.operating_mode.substituted";

  /// <inheritdoc />
  public async Task<ExternalEffectOutcome> RunAsync(
      string capability, string target, Func<CancellationToken, Task> effect, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(effect);
    var outcome = await RunAsync<object?>(capability, target, async ct => {
      await effect(ct).ConfigureAwait(false);
      return null;
    }, cancellationToken).ConfigureAwait(false);
    return new ExternalEffectOutcome(outcome.Result, outcome.Capability, outcome.Outcome);
  }

  /// <inheritdoc />
  public async Task<ExternalEffectOutcome<T>> RunAsync<T>(
      string capability, string target, Func<CancellationToken, Task<T>> effect, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(effect);
    var decision = Decide(capability, target);
    switch (decision) {
      case ExternalEffectResult.Ran:
        return new ExternalEffectOutcome<T>(ExternalEffectResult.Ran, capability, _state.Outcome(capability),
          await effect(cancellationToken).ConfigureAwait(false));
      case ExternalEffectResult.Substituted when _substituteOf(capability) is { } substitute:
        var value = await substitute.RunAsync(target, cancellationToken).ConfigureAwait(false);
        RecordSubstituted(capability);
        return new ExternalEffectOutcome<T>(ExternalEffectResult.Substituted, capability, CapabilityOutcome.Substitute,
          value is T typed ? typed : default);
      default:
        return _suppress<T>(capability, target);
    }
  }

  /// <inheritdoc />
  public ExternalEffectOutcome<T> Run<T>(string capability, string target, Func<T> effect) {
    ArgumentNullException.ThrowIfNull(effect);
    return Decide(capability, target) == ExternalEffectResult.Ran
      ? new ExternalEffectOutcome<T>(ExternalEffectResult.Ran, capability, _state.Outcome(capability), effect())
      : _suppress<T>(capability, target);
  }

  /// <summary>
  /// What the gate does with an effect on <paramref name="target"/> under <paramref name="capability"/> now: run it,
  /// substitute it, or suppress it (recording nothing yet); throws for Hold and Deny.
  /// </summary>
  /// <param name="capability">The capability.</param>
  /// <param name="target">What the effect reaches.</param>
  /// <returns>Ran, Substituted or Suppressed.</returns>
  /// <exception cref="CapabilityHeldException">The capability is held.</exception>
  /// <exception cref="CapabilityDeniedException">The capability is denied.</exception>
  public ExternalEffectResult Decide(string capability, string target) {
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    ArgumentNullException.ThrowIfNull(target);
    var state = _state.Current;
    var outcome = state.Outcome(capability);
    if (outcome == CapabilityOutcome.Hold) {
      throw CapabilityHeldException.For(capability, state);
    }
    if (outcome == CapabilityOutcome.Deny) {
      throw _denied(capability, state);
    }
    if (outcome == CapabilityOutcome.Substitute) {
      return ExternalEffectResult.Substituted;
    }
    // Allow runs; an allowlist runs for a target it accepts; Suppress, and a target an allowlist refuses, is suppressed.
    return outcome == CapabilityOutcome.Allow || (outcome == CapabilityOutcome.Allowlist && state.Allows(capability, target))
      ? ExternalEffectResult.Ran
      : ExternalEffectResult.Suppressed;
  }

  /// <summary>
  /// Records a suppressed effect: one ledger row and one count. What the receptor attribute and the HTTP filter call
  /// when they suppress an effect themselves.
  /// </summary>
  /// <param name="capability">The capability.</param>
  /// <param name="target">What the effect would have reached.</param>
  public void RecordSuppressed(string capability, string target) {
    var state = _state.Current;
    var identity = _identity();
    _ledger.Record(new DryRunEntry(capability, target, state.Outcome(capability), ScopeContextAccessor.CurrentContext?.Scope.TenantId,
      identity.Service, identity.Instance, state.Mode, _time.GetUtcNow()));
    _suppressed?.Add(1, new KeyValuePair<string, object?>("capability", capability));
    LogSuppressed(_logger, capability, target, state.Mode);
  }

  /// <summary>
  /// Counts a substituted effect under <see cref="SUBSTITUTED_COUNTER"/>: the gate's own path, and a
  /// <c>[RequiresCapability]</c> receptor whose substitute ran in its place.
  /// </summary>
  /// <param name="capability">The capability.</param>
  internal void RecordSubstituted(string capability) =>
    _substituted?.Add(1, new KeyValuePair<string, object?>("capability", capability));

  private ExternalEffectOutcome<T> _suppress<T>(string capability, string target) {
    RecordSuppressed(capability, target);
    return new ExternalEffectOutcome<T>(ExternalEffectResult.Suppressed, capability, _state.Outcome(capability), default);
  }

  private IExternalEffectSubstitute? _substituteOf(string capability) =>
    _substitutes.FirstOrDefault(s => string.Equals(s.Capability, capability, StringComparison.OrdinalIgnoreCase));

  private CapabilityDeniedException _denied(string capability, OperatingStateSnapshot state) {
    (_state as OperatingStateEngine)?.RecordDenied(capability);
    return new CapabilityDeniedException(capability,
      capability + " is denied in operating mode " + state.Mode + " (" + state.Reason + "); the effect did not run");
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Operating mode: an effect on {Target} under {Capability} was suppressed (operating mode {Mode})")]
  static partial void LogSuppressed(ILogger logger, string capability, string target, string mode);
}

/// <summary>
/// The dry-run ledger a service without a database uses (#2714): one log line per suppressed effect, with no payload.
/// </summary>
/// <param name="logger">The logger.</param>
/// <docs>operations/operating-mode/modes-and-capabilities#dry-run-ledger</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectGateTests.cs:DryRunLedger_RecordsCapabilityTargetTenantAndTime_AndNoPayloadAsync</tests>
public sealed partial class LoggingDryRunLedger(ILogger<LoggingDryRunLedger> logger) : IDryRunLedger {
  private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

  /// <inheritdoc />
  public void Record(DryRunEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    LogEntry(_logger, entry);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Dry-run ledger: {Entry}")]
  static partial void LogEntry(ILogger logger, DryRunEntry entry);
}
