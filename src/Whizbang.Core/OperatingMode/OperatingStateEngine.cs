// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.RunControl;
using Whizbang.Core.Signals;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The one operating state of the instance (#2712): composes configuration, the persisted runtime request and the
/// environment fence into the effective state, serializes every transition, and tells Whizbang's gates and the
/// application's participants in the documented order.
/// </summary>
/// <remarks>
/// <para>
/// Configuration is read at construction, so the configured mode holds from the first moment. Anything that needs the
/// database (the persisted runtime row, the fence) is read by <see cref="EnsureResolvedAsync"/>; until then the
/// messaging capabilities and schedules are held whenever a fence or store is registered. A failed resolution is not
/// latched: the next call tries again.
/// </para>
/// <para>
/// A tightening is published first (every reader sees the restriction), then Whizbang's gates act, then participants are
/// told. A loosening is put to participants first, any of whom may veto it; then it is published, the gates open, and
/// participants hear that it took effect.
/// </para>
/// </remarks>
/// <docs>operations/operating-mode/changing-the-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateEngineTests.cs</tests>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStatePrecedenceTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
public sealed partial class OperatingStateEngine : IOperatingState, IOperatingModeController, IDisposable {
  private readonly IReadOnlyList<OperatingCapabilityDeclaration> _declarations;
  private readonly IOperatingStateStore? _store;
  private readonly EnvironmentFence? _fence;
  private readonly IReadOnlyList<IOperatingModeParticipant> _participants;
  private readonly Func<IEnumerable<IOperatingModeGate>> _gates;
  private readonly Func<ISignalBus?> _signalBus;
  private readonly WhizbangRunPermit? _permit;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly SemaphoreSlim _serialize = new(1, 1);
  private readonly Lock _lock = new();
  private readonly IDisposable? _optionsSubscription;
  private ISignalSubscription? _signalSubscription;
  private Inputs _inputs;
  private OperatingStateSnapshot _current;
  private TaskCompletionSource _changed = _newSignal();
  private Task<OperatingStateSnapshot>? _resolving;

  /// <summary>Creates the engine.</summary>
  /// <param name="options">The settings; a reload applies the new configured mode and overrides.</param>
  /// <param name="declarations">The application's declared capabilities.</param>
  /// <param name="store">Where the runtime source is persisted; null keeps a request on this instance.</param>
  /// <param name="fence">The environment fence; null when no database is registered.</param>
  /// <param name="participants">The application's participants.</param>
  /// <param name="gates">Whizbang's own gates, resolved at each transition (the workers that hold them resolve this engine).</param>
  /// <param name="signalBus">
  /// Resolves where another instance's runtime change is heard, once the state is resolved (resolving a bus can build
  /// its whole transport, which constructing the state must not); null hears nothing.
  /// </param>
  /// <param name="permit">The run permit the state reports beside the mode; null reports Running.</param>
  /// <param name="timeProvider">The clock.</param>
  /// <param name="logger">The logger.</param>
  /// <param name="meterFactory">Where the state's metrics are created (<see cref="METER_NAME"/>); null records none.</param>
  public OperatingStateEngine(
      IOptionsMonitor<OperatingModeOptions> options,
      IEnumerable<OperatingCapabilityDeclaration> declarations,
      IOperatingStateStore? store,
      EnvironmentFence? fence,
      IEnumerable<IOperatingModeParticipant> participants,
      Func<IEnumerable<IOperatingModeGate>>? gates,
      Func<ISignalBus?>? signalBus,
      WhizbangRunPermit? permit,
      TimeProvider? timeProvider,
      ILogger<OperatingStateEngine>? logger,
      System.Diagnostics.Metrics.IMeterFactory? meterFactory) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(declarations);
    ArgumentNullException.ThrowIfNull(participants);
    _declarations = [.. declarations];
    _store = store;
    _fence = fence;
    _participants = [.. participants];
    _gates = gates ?? (static () => []);
    _signalBus = signalBus ?? (static () => null);
    _permit = permit;
    _time = timeProvider ?? TimeProvider.System;
    _logger = logger ?? NullLogger<OperatingStateEngine>.Instance;
    var now = _time.GetUtcNow();
    var initialMatrix = _matrixOf(options.CurrentValue);
    if (initialMatrix.RefusalOf(options.CurrentValue.Mode) is { } refusal) {
      // An unknown or reserved mode is refused at start, naming the modes that exist.
      throw new InvalidOperationException(refusal);
    }
    _inputs = new Inputs(_configured(options.CurrentValue, now), null, null, Resolved: !NeedsResolution, _matrixOf(options.CurrentValue),
      options.CurrentValue);
    _current = _compose(_inputs, now);
    _optionsSubscription = options.OnChange(changed => _ = _applyConfigurationAsync(changed));
    if (meterFactory is not null) {
      var meter = meterFactory.Create(new System.Diagnostics.Metrics.MeterOptions(METER_NAME));
      _transitions = meter.CreateCounter<long>("whizbang.operating_mode.transitions",
        description: "Effective operating-mode transitions, tagged from, to and source.");
      _ = meter.CreateObservableGauge("whizbang.operating_mode.restricted",
        () => new System.Diagnostics.Metrics.Measurement<int>(
          string.Equals(Current.Mode, OperatingModes.NORMAL, StringComparison.Ordinal) ? 0 : 1,
          new KeyValuePair<string, object?>("mode", Current.Mode)),
        description: "1 while the effective operating mode is not Normal.");
      _denied = meter.CreateCounter<long>("whizbang.operating_mode.denied",
        description: "Effects refused because their capability is not allowed, tagged capability.");
      _ = meter.CreateObservableUpDownCounter("whizbang.operating_mode.held",
        () => Current.Outcomes().Select(o => new System.Diagnostics.Metrics.Measurement<int>(
          o.Value == CapabilityOutcome.Hold ? 1 : 0, new KeyValuePair<string, object?>("capability", o.Key))),
        description: "1 for each capability held right now (its effects wait and run when it returns), tagged capability.");
    }
    // Every Whizbang span carries the effective mode. Watching Activity.Current rather than registering an activity
    // listener keeps HasListeners() false where nothing records spans, so no span is created for this alone.
    System.Diagnostics.Activity.CurrentChanged += _onCurrentActivityChanged;
  }

  private readonly System.Diagnostics.Metrics.Counter<long>? _denied;

  private void _onCurrentActivityChanged(object? sender, System.Diagnostics.ActivityChangedEventArgs e) {
    if (e.Current is { } activity && activity.Source.Name.StartsWith("Whizbang", StringComparison.Ordinal)) {
      _ = activity.SetTag(OperatingModeTelemetry.MODE_ATTRIBUTE, Current.Mode);
    }
  }

  /// <summary>The environment id this instance runs as (<c>Whizbang:EnvironmentId</c>); null when not set.</summary>
  public string? EnvironmentId => _inputs.Options.EnvironmentId;

  /// <summary>Counts an effect refused because <paramref name="capability"/> is not allowed.</summary>
  /// <param name="capability">The capability.</param>
  internal void RecordDenied(string capability) =>
    _denied?.Add(1, new KeyValuePair<string, object?>("capability", capability));

  /// <summary>Configuration as an actor (a rebind it requested) and as a source line in the startup report.</summary>
  private const string CONFIGURATION = "configuration";

  /// <summary>The meter the operating state reports on.</summary>
  public const string METER_NAME = "Whizbang.OperatingMode";

  private readonly System.Diagnostics.Metrics.Counter<long>? _transitions;

  /// <summary>Raised after every transition that changed what a reader sees, with its source and direction.</summary>
  public event Action<OperatingStateTransition>? Transitioned;

  /// <summary>Whether anything (a fence, a store) must run before the state is resolved.</summary>
  public bool NeedsResolution => _store is not null || _fence is not null;

  /// <inheritdoc />
  public OperatingStateSnapshot Current {
    get {
      lock (_lock) {
        return _current;
      }
    }
  }

  /// <inheritdoc />
  public string Mode => Current.Mode;

  /// <inheritdoc />
  public string Reason => Current.Reason;

  /// <inheritdoc />
  public DateTimeOffset Since => Current.Since;

  /// <inheritdoc />
  public bool Can(string capability) => Current.Can(capability);

  /// <inheritdoc />
  public CapabilityOutcome Outcome(string capability) => Current.Outcome(capability);

  /// <inheritdoc />
  public RunState RunState => _permit?.State ?? RunState.Running;

  /// <inheritdoc />
  public event Action<OperatingStateSnapshot>? Changed;

  /// <inheritdoc />
  public IReadOnlyList<OperatingStateImposition> Sources => Current.Impositions;

  /// <inheritdoc />
  public bool Allows(string capability, string target) => Current.Allows(capability, target);

  /// <inheritdoc />
  public async IAsyncEnumerable<OperatingStateSnapshot> WatchAsync(
      [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
    var last = Current;
    while (!cancellationToken.IsCancellationRequested) {
      Task changed;
      OperatingStateSnapshot current;
      lock (_lock) {
        changed = _changed.Task;
        current = _current;
      }
      if (current.Differs(last) || current.IsResolved != last.IsResolved) {
        last = current;
        yield return current;
        continue;
      }
      await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  /// <inheritdoc />
  public Task<OperatingStateSnapshot> EnsureResolvedAsync(CancellationToken cancellationToken = default) {
    lock (_lock) {
      if (_inputs.Resolved) {
        return Task.FromResult(_current);
      }
      if (_resolving is not { IsFaulted: false, IsCanceled: false }) {
        // Shared by every caller, so no one caller's token cancels it; each caller's wait ends on its own token.
        _resolving = Task.Run(() => _resolveAsync(CancellationToken.None), CancellationToken.None);
      }
      return _resolving.WaitAsync(cancellationToken);
    }
  }

  /// <inheritdoc />
  public async Task<OperatingStateSnapshot> WhenAllowedAsync(string capability, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    while (true) {
      Task changed;
      OperatingStateSnapshot current;
      lock (_lock) {
        changed = _changed.Task;
        current = _current;
      }
      if (current.Can(capability)) {
        return current;
      }
      if (!current.IsResolved && NeedsResolution) {
        try {
          _ = await EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
          continue;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
          LogResolutionPending(_logger, capability, ex);
        }
      }
      await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  /// <inheritdoc />
  public async Task<OperatingModeRequestResult> RequestAsync(
      string mode, string reason, string actor, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(mode);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    var canonical = OperatingModes.Canonicalize(mode);
    if (_inputs.Matrix.RefusalOf(canonical) is { } refusal) {
      throw new ArgumentException(refusal, nameof(mode));
    }
    var matrix = _inputs.Matrix;
    var floor = _inputs.Configuration.Mode;
    if (matrix.Capabilities.FirstOrDefault(c => matrix.Outcome(canonical, c) < matrix.Outcome(floor, c)) is { } looser) {
      // The configured mode is the floor: a runtime request may only go tighter than it, capability by capability.
      var refused = OperatingModeDiagnostics.LoosenRefused + ": " + canonical + " sets " + looser + " looser than the configured mode ("
        + floor + "), which is the floor a runtime request cannot go below";
      LogLoosenRefused(_logger, refused);
      return new OperatingModeRequestResult(false, Guid.Empty, canonical, Current, refused);
    }
    if (NeedsResolution) {
      _ = await EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
    }
    var requestId = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.NewRandom();
    var outcome = await _runtimeAsync(canonical, requestId, reason, actor, release: false, cancellationToken).ConfigureAwait(false);
    LogRuntimeRequest(_logger, canonical, actor, reason, outcome.Veto is null, Current.Mode);
    return new OperatingModeRequestResult(
      outcome.Veto is null, outcome.Veto is null ? requestId : Guid.Empty, canonical, Current, outcome.Veto);
  }

  /// <inheritdoc />
  public async Task<OperatingModeRequestResult> ReleaseAsync(
      Guid requestId, string reason, string actor, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    if (NeedsResolution) {
      _ = await EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
    }
    if (_inputs.Runtime is not { } inForce || inForce.RequestId != requestId
        || string.Equals(inForce.Mode, OperatingModes.NORMAL, StringComparison.Ordinal)) {
      return new OperatingModeRequestResult(false, requestId, OperatingModes.NORMAL, Current,
        "request " + requestId + " is not the runtime request in force");
    }
    var outcome = await _runtimeAsync(OperatingModes.NORMAL, requestId, reason, actor, release: true, cancellationToken).ConfigureAwait(false);
    LogRuntimeRelease(_logger, requestId, actor, reason, outcome.Veto is null, Current.Mode);
    return new OperatingModeRequestResult(outcome.Veto is null, requestId, OperatingModes.NORMAL, Current, outcome.Veto);
  }

  private Task<(bool Changed, string? Veto)> _runtimeAsync(
      string mode, Guid requestId, string reason, string actor, bool release, CancellationToken cancellationToken) {
    var bindingId = Current.Fence?.ActiveBindingId;
    return _transitionAsync(
      inputs => inputs with {
        Runtime = new PersistedOperatingState(mode, reason, actor, (inputs.Runtime?.Sequence ?? 0) + 1, _time.GetUtcNow(), bindingId, requestId),
      },
      OperatingStateSource.Runtime,
      _store is null ? null : async (inputs, ct) => inputs with {
        Runtime = await _store.WriteAsync(mode, requestId, reason, actor, bindingId, ct).ConfigureAwait(false),
      },
      cancellationToken,
      refuseLoosening: !release);
  }

  /// <inheritdoc />
  public async Task<OperatingStateSnapshot> RebindEnvironmentAsync(string reason, string actor, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    if (_fence is null) {
      throw new InvalidOperationException("No environment fence is registered, so there is no binding to rebind.");
    }
    var before = Current.Mode;
    _ = await _fence.RebindAsync(reason, actor, cancellationToken).ConfigureAwait(false);
    var result = await _fence.EvaluateAsync(cancellationToken).ConfigureAwait(false);
    var persisted = _store is null ? null : await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
    _ = await _transitionAsync(
      inputs => inputs with { Fence = result, Runtime = persisted, Resolved = true }, OperatingStateSource.Fence, null, cancellationToken)
      .ConfigureAwait(false);
    LogRebound(_logger, actor, reason, result.Recorded.BindingId, Current.Mode);
    if (_store is not null) {
      await _store.RecordAsync(OperatingStateSource.Fence, before, Current.Mode, "environment rebound: " + reason, actor, cancellationToken)
        .ConfigureAwait(false);
    }
    return Current;
  }

  /// <summary>
  /// Re-reads the persisted runtime state and applies it when its sequence is newer than the one this instance holds:
  /// what a change announced by another instance triggers.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The effective state afterward.</returns>
  public async Task<OperatingStateSnapshot> RefreshAsync(CancellationToken cancellationToken = default) {
    if (_store is null || !Current.IsResolved) {
      return Current;
    }
    var persisted = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
    if (persisted is null || persisted.Sequence <= (_inputs.Runtime?.Sequence ?? 0)) {
      return Current;
    }
    _ = await _transitionAsync(inputs => inputs with { Runtime = persisted }, OperatingStateSource.Runtime, null, cancellationToken)
      .ConfigureAwait(false);
    return Current;
  }

  /// <inheritdoc />
  public void Dispose() {
    System.Diagnostics.Activity.CurrentChanged -= _onCurrentActivityChanged;
    _optionsSubscription?.Dispose();
    _signalSubscription?.Dispose();
    _serialize.Dispose();
  }

  private async Task<OperatingStateSnapshot> _resolveAsync(CancellationToken cancellationToken) {
    var fenceOptions = _inputs.Options.Fence;
    var result = _fence is null
      ? null
      : await _fence.EvaluateAsync(
        claimForRestoredCopy: fenceOptions.OnRestoreDetected != RestoreResponse.RefuseStart || fenceOptions.RebindEnvironment,
        cancellationToken).ConfigureAwait(false);
    result = await _rebindByConfigurationAsync(result, fenceOptions.RebindEnvironment, cancellationToken).ConfigureAwait(false);
    if (result is { Isolates: true }) {
      LogFenceIsolates(_logger, OperatingModeDiagnostics.Describe(result));
      if (fenceOptions.OnRestoreDetected == RestoreResponse.RefuseStart) {
        throw new EnvironmentFenceException(result);
      }
    }
    var persisted = _store is null ? null : await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
    var before = Current.Mode;
    _ = await _transitionAsync(
      inputs => inputs with { Fence = result, Runtime = persisted, Resolved = true }, OperatingStateSource.Fence, null, cancellationToken)
      .ConfigureAwait(false);
    if (result is { Isolates: true } && _store is not null) {
      await _bestEffortAsync(ct => _store.RecordAsync(
        OperatingStateSource.Fence, before, Current.Mode, OperatingModeDiagnostics.Describe(result), "environment-fence", ct),
        cancellationToken).ConfigureAwait(false);
    }
    if (_signalSubscription is null && _signalBus() is { IsConfigured: true } bus) {
      _signalSubscription = bus.Subscribe<OperatingStateChangedSignal>(_onChangedSignal);
    }
    _logSources(result);
    LogResolved(_logger, Current.Mode, Current.Reason, result is null ? "none (no fence runs)" : result.Verdict.ToString());
    return Current;
  }

  /// <summary>
  /// Whizbang:EnvironmentFence:RebindEnvironment: applies only when the fence finds a mismatch (one audited rebind, a
  /// new binding id); while it stays set and finds nothing to rebind, every start warns.
  /// </summary>
  private async Task<EnvironmentFenceResult?> _rebindByConfigurationAsync(
      EnvironmentFenceResult? result, bool rebind, CancellationToken cancellationToken) {
    if (!rebind || _fence is null) {
      return result;
    }
    if (result is not { Isolates: true }) {
      LogRebindLeftSet(_logger, OperatingModeDiagnostics.RebindLeftSet.ToString());
      return result;
    }
    var rebound = await _fence.RebindAsync(EnvironmentFenceOptions.SECTION + ":RebindEnvironment", CONFIGURATION, cancellationToken)
      .ConfigureAwait(false);
    LogRebound(_logger, CONFIGURATION, EnvironmentFenceOptions.SECTION + ":RebindEnvironment", rebound.BindingId, _inputs.Configuration.Mode);
    if (_store is not null) {
      await _bestEffortAsync(ct => _store.RecordAsync(OperatingStateSource.Fence, OperatingModes.ISOLATED, _inputs.Configuration.Mode,
        "environment rebound by configuration", CONFIGURATION, ct), cancellationToken).ConfigureAwait(false);
    }
    return await _fence.EvaluateAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>One line per source, then the effective state: what the startup report shows.</summary>
  private void _logSources(EnvironmentFenceResult? result) {
    LogSourceLine(_logger, CONFIGURATION, _inputs.Configuration.Mode);
    if (result is not null) {
      LogSourceLine(_logger, "environment fence", result.Isolates ? OperatingModes.ISOLATED + " (" + result.Verdict + ")" : "nothing (" + result.Verdict + ")");
    }
    if (Current.Impositions.FirstOrDefault(i => i.Source == OperatingStateSource.Runtime) is { } runtime) {
      LogSourceLine(_logger, "runtime request", runtime.Mode);
    }
  }

  private ValueTask _onChangedSignal(OperatingStateChangedSignal signal) {
    _ = signal;
    _ = _bestEffortAsync(ct => RefreshAsync(ct), CancellationToken.None);
    return ValueTask.CompletedTask;
  }

  private async Task _applyConfigurationAsync(OperatingModeOptions changed) {
    if (_matrixOf(changed).RefusalOf(changed.Mode) is { } refusal) {
      // A reload to a mode that cannot be selected keeps the state it has, and says why.
      LogReloadRefused(_logger, refusal);
      return;
    }
    await _bestEffortAsync(ct => _transitionAsync(
      inputs => inputs with { Configuration = _configured(changed, _time.GetUtcNow()), Matrix = _matrixOf(changed), Options = changed },
      OperatingStateSource.Configuration, null, ct), CancellationToken.None).ConfigureAwait(false);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One serialized transition in the documented order: refuse a runtime loosening, put a loosening to the participants, commit, publish, then the gates and the participants. Splitting it would scatter the order the docs describe across methods.")]
  private async Task<(bool Changed, string? Veto)> _transitionAsync(
      Func<Inputs, Inputs> change,
      OperatingStateSource source,
      Func<Inputs, CancellationToken, Task<Inputs>>? commit,
      CancellationToken cancellationToken,
      bool refuseLoosening = false) {
    await _serialize.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      var before = Current;
      var proposed = change(_inputs);
      var after = _compose(proposed, _time.GetUtcNow(), before);
      var differs = before.Differs(after) || before.IsResolved != after.IsResolved;
      var transition = new OperatingStateTransition(before, after, source, before.IsLoosenedBy(after));
      if (refuseLoosening && transition.IsLoosening) {
        // A runtime request only tightens; lifting a restriction takes the release of the request that imposed it.
        var refused = OperatingModeDiagnostics.LoosenRefused + ": requesting " + after.Mode + " would loosen the effective state ("
          + before.Mode + "); release the request that imposed it instead";
        LogLoosenRefused(_logger, refused);
        return (false, refused);
      }
      if (differs && transition.IsLoosening) {
        foreach (var participant in _participants) {
          var vote = await _voteAsync(participant, transition, cancellationToken).ConfigureAwait(false);
          if (!vote.Proceed) {
            LogVetoed(_logger, source, after.Mode, vote.Reason ?? "no reason given");
            return (false, vote.Reason ?? "a participant vetoed the loosening");
          }
        }
      }
      if (commit is not null) {
        proposed = await commit(proposed, cancellationToken).ConfigureAwait(false);
        after = _compose(proposed, _time.GetUtcNow(), before);
        transition = transition with { To = after };
      }
      _publish(proposed, after);
      if (!differs) {
        return (false, null);
      }
      LogTransitioned(_logger, before.Mode, after.Mode, source, after.Reason);
      _transitions?.Add(1,
        new KeyValuePair<string, object?>("from", before.Mode),
        new KeyValuePair<string, object?>("to", after.Mode),
        new KeyValuePair<string, object?>("source", source.ToString()));
      foreach (var gate in _gates()) {
        await _bestEffortAsync(ct => gate.ApplyAsync(after, ct), cancellationToken).ConfigureAwait(false);
      }
      if (!transition.IsLoosening) {
        foreach (var participant in _participants) {
          _ = await _voteAsync(participant, transition, cancellationToken).ConfigureAwait(false);
        }
      }
      foreach (var participant in _participants) {
        await _bestEffortAsync(ct => participant.OnTransitionedAsync(transition, ct).AsTask(), cancellationToken).ConfigureAwait(false);
      }
      _raiseChanged(after);
      _raiseTransitioned(transition);
      return (true, null);
    } finally {
      _serialize.Release();
    }
  }

  private void _publish(Inputs inputs, OperatingStateSnapshot snapshot) {
    TaskCompletionSource changed;
    lock (_lock) {
      _inputs = inputs;
      _current = snapshot;
      changed = _changed;
      _changed = _newSignal();
    }
    changed.TrySetResult();
  }

  private void _raiseTransitioned(OperatingStateTransition transition) {
    try {
      Transitioned?.Invoke(transition);
    } catch (Exception ex) {
      LogChangedHandlerFailed(_logger, ex);
    }
  }

  private void _raiseChanged(OperatingStateSnapshot snapshot) {
    try {
      Changed?.Invoke(snapshot);
    } catch (Exception ex) {
      LogChangedHandlerFailed(_logger, ex);
    }
  }

  private async Task<OperatingModeVote> _voteAsync(
      IOperatingModeParticipant participant, OperatingStateTransition transition, CancellationToken cancellationToken) {
    try {
      return await participant.OnTransitioningAsync(transition, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // A participant that cannot answer a loosening blocks it: failing closed is the safe side.
      LogParticipantFailed(_logger, ex);
      return OperatingModeVote.Veto("a participant failed while preparing: " + ex.Message);
    }
  }

  private async Task _bestEffortAsync(Func<CancellationToken, Task> step, CancellationToken cancellationToken) {
    try {
      await step(cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) {
      LogStepFailed(_logger, ex);
    }
  }

  private OperatingStateSnapshot _compose(Inputs inputs, DateTimeOffset now, OperatingStateSnapshot? before = null) {
    var impositions = new List<OperatingStateImposition> { inputs.Configuration };
    var fence = inputs.Fence;
    if (fence is { Isolates: true }) {
      impositions.Add(new OperatingStateImposition(
        OperatingStateSource.Fence, OperatingModes.ISOLATED, OperatingModeDiagnostics.Describe(fence), "environment-fence",
        fence.Recorded.BoundAt));
    }
    if (inputs.Runtime is { } runtime
        && !string.Equals(runtime.Mode, OperatingModes.NORMAL, StringComparison.Ordinal)
        && _appliesHere(runtime, fence)) {
      impositions.Add(new OperatingStateImposition(
        OperatingStateSource.Runtime, runtime.Mode, runtime.Reason, runtime.Actor, runtime.ChangedAt));
    }
    var draft = new OperatingStateSnapshot(
      inputs.Matrix, impositions, inputs.Resolved, NeedsResolution, fence, _isProtected(inputs),
      inputs.Runtime?.Sequence ?? 0, now);
    if (before is not null && string.Equals(before.Mode, draft.Mode, StringComparison.Ordinal)) {
      return new OperatingStateSnapshot(
        inputs.Matrix, impositions, inputs.Resolved, NeedsResolution, fence, _isProtected(inputs),
        inputs.Runtime?.Sequence ?? 0, before.Since);
    }
    return draft;
  }

  /// <summary>
  /// Whether a persisted runtime row applies to this database in its place: a row requested under another binding (a
  /// restored source's last decision, or one from before a rebind) is history, not a source.
  /// </summary>
  /// <remarks>
  /// In its place the active binding is the recorded one, which always has an id, so the comparison is against
  /// <see cref="EnvironmentFenceResult.Recorded"/> directly; only a restored copy's active binding (its provisional one)
  /// can be missing.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStatePrecedenceTests.cs:ARuntimeRow_AppliesOnlyUnderTheBindingActiveHere_AnythingElseIsHistoryAsync</tests>
  private static bool _appliesHere(PersistedOperatingState runtime, EnvironmentFenceResult? fence) =>
    fence is null
    || (fence.Verdict == EnvironmentFenceVerdict.RestoredCopy
      ? runtime.BindingId is { } id && id == fence.ActiveBindingId
      : runtime.BindingId is not { } requestedUnder || requestedUnder == fence.Recorded.BindingId);

  private static OperatingStateImposition _configured(OperatingModeOptions options, DateTimeOffset now) =>
    new(OperatingStateSource.Configuration, OperatingModes.Canonicalize(options.Mode),
      "configured (" + OperatingModeOptions.MODE_KEY + ")", CONFIGURATION, now);

  private OperatingModeMatrix _matrixOf(OperatingModeOptions options) => new(_declarations, options.Modes);

  /// <summary>
  /// Whether the broker is protected against this instance: it belongs to another environment, or the fence found a
  /// restored copy (a copy of the owner is not the owner).
  /// </summary>
  private bool _isProtected(Inputs inputs) {
    var ns = _fence?.BrokerNamespace;
    var fence = inputs.Options.Fence;
    return fence.IsProtectedAgainst(ns, inputs.Options.EnvironmentId) || (inputs.Fence is { Isolates: true } && fence.IsListed(ns));
  }

  private static TaskCompletionSource _newSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

  private sealed record Inputs(
      OperatingStateImposition Configuration,
      PersistedOperatingState? Runtime,
      EnvironmentFenceResult? Fence,
      bool Resolved,
      OperatingModeMatrix Matrix,
      OperatingModeOptions Options);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Operating state: {From} -> {To} (source {Source}): {Reason}")]
  static partial void LogTransitioned(ILogger logger, string from, string to, OperatingStateSource source, string reason);

  [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "{Diagnostic}")]
  static partial void LogFenceIsolates(ILogger logger, string diagnostic);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Operating state resolved: mode {Mode} ({Reason}); environment fence verdict {Verdict}")]
  static partial void LogResolved(ILogger logger, string mode, string reason, string verdict);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Operating state: a loosening to {Mode} from source {Source} was vetoed by a participant: {Reason}")]
  static partial void LogVetoed(ILogger logger, OperatingStateSource source, string mode, string reason);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Operating state: a participant failed while preparing for a transition; the loosening is vetoed")]
  static partial void LogParticipantFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Operating state: a step of a transition failed; the state has changed and the transition goes on")]
  static partial void LogStepFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 7, Level = LogLevel.Debug,
    Message = "Operating state: {Capability} waits; the state is not resolved yet")]
  static partial void LogResolutionPending(ILogger logger, string capability, Exception exception);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "Operating state: runtime request for {Mode} by {Actor} ({Reason}): accepted {Accepted}; effective mode {Effective}")]
  static partial void LogRuntimeRequest(ILogger logger, string mode, string actor, string reason, bool accepted, string effective);

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "Operating state: environment rebound by {Actor} ({Reason}) to binding {BindingId}; effective mode {Mode}")]
  static partial void LogRebound(ILogger logger, string actor, string reason, Guid bindingId, string mode);

  [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "Operating state: a Changed handler threw")]
  static partial void LogChangedHandlerFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "{Refusal}")]
  static partial void LogLoosenRefused(ILogger logger, string refusal);

  [LoggerMessage(EventId = 12, Level = LogLevel.Error,
    Message = "Operating state: the configuration reload was not applied: {Refusal}")]
  static partial void LogReloadRefused(ILogger logger, string refusal);

  [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
    Message = "{Diagnostic}: Whizbang:EnvironmentFence:RebindEnvironment is still true, and the fence finds nothing to rebind")]
  static partial void LogRebindLeftSet(ILogger logger, string diagnostic);

  [LoggerMessage(EventId = 15, Level = LogLevel.Information, Message = "Operating mode from {Source}: {Mode}")]
  static partial void LogSourceLine(ILogger logger, string source, string mode);

  [LoggerMessage(EventId = 14, Level = LogLevel.Information,
    Message = "Operating state: runtime request {RequestId} released by {Actor} ({Reason}): released {Released}; effective mode {Effective}")]
  static partial void LogRuntimeRelease(ILogger logger, Guid requestId, string actor, string reason, bool released, string effective);
}
