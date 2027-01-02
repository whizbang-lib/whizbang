// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.OperatingMode.Fleet;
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

  /// <summary>
  /// Decides whether a fleet request is applied (#2713); null, or one that resolves nothing, uses
  /// <see cref="DefaultOperatingModeChangeAuthorizer"/>.
  /// </summary>
  public Func<IOperatingModeChangeAuthorizer?>? Authorizer { get; init; }

  /// <summary>
  /// Where a fleet request is sent (#2713): the control topic, when a transport is registered. Null, or one that resolves
  /// nothing, applies a fleet request to this service alone.
  /// </summary>
  public Func<IOperatingModeControlChannel?>? ControlChannel { get; init; }

  /// <summary>Where every operating-mode event this instance emits goes (#2713); null emits nothing.</summary>
  public Func<IEnumerable<IOperatingModeEventSink>>? EventSinks { get; init; }

  /// <summary>The service and instance the events name (#2713); null names an unnamed service.</summary>
  public Func<OperatingModeIdentity>? Identity { get; init; }

  private ITimer? _expiry;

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
    if (matrix.GetCapabilities().FirstOrDefault(c => matrix.Outcome(canonical, c) < matrix.Outcome(floor, c)) is { } looser) {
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
    // The last fleet request applied stays the fencing token whatever a local request writes over it.
    return _transitionAsync(
      inputs => inputs with {
        Runtime = new PersistedOperatingState(mode, reason, actor, (inputs.Runtime?.Sequence ?? 0) + 1, _time.GetUtcNow(), bindingId, requestId) {
          FleetSequence = inputs.Runtime?.FleetSequence ?? 0,
          FleetRequestId = inputs.Runtime?.FleetRequestId,
        },
      },
      OperatingStateSource.Runtime,
      _store is null ? null : async (inputs, ct) => inputs with {
        Runtime = await _store.WriteAsync(mode, requestId, reason, actor, bindingId, ct).ConfigureAwait(false) with {
          FleetSequence = inputs.Runtime!.FleetSequence,
          FleetRequestId = inputs.Runtime.FleetRequestId,
        },
      },
      cancellationToken,
      refuseLoosening: !release,
      cause: new Cause(reason, actor, requestId, Report: false));
  }

  /// <inheritdoc />
  public async Task<OperatingStateSnapshot> RebindEnvironmentAsync(string reason, string actor, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    if (_fence is null) {
      throw new InvalidOperationException("No environment fence is registered, so there is no binding to rebind.");
    }
    var before = Current.Mode;
    var fromBinding = Current.Fence?.Recorded.BindingId ?? Guid.Empty;
    var rebound = await _fence.RebindAsync(reason, actor, cancellationToken).ConfigureAwait(false);
    var result = await _fence.EvaluateAsync(cancellationToken).ConfigureAwait(false);
    var persisted = _store is null ? null : await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
    _ = await _transitionAsync(
      inputs => inputs with { Fence = result, Runtime = persisted, Resolved = true }, OperatingStateSource.Fence, null, cancellationToken,
      cause: new Cause("environment rebound: " + reason, actor, null, Report: false))
      .ConfigureAwait(false);
    LogRebound(_logger, actor, reason, result.Recorded.BindingId, Current.Mode);
    await _emitReboundAsync(fromBinding, rebound.BindingId, actor, reason, cancellationToken).ConfigureAwait(false);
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
    // A fleet request another instance applied is reported by this one too, even when its own mode stays the same.
    _ = await _transitionAsync(inputs => inputs with { Runtime = persisted }, persisted.Source, null, cancellationToken,
      cause: new Cause(persisted.Reason, persisted.Actor, persisted.RequestId, Report: persisted.Source == OperatingStateSource.Fleet))
      .ConfigureAwait(false);
    return Current;
  }

  /// <summary>The actor of the restriction a lost datastore imposes.</summary>
  private const string DATASTORE_MONITOR = "datastore-monitor";

  /// <summary>
  /// Applies what this instance found out about its datastore (#2988): consuming is held while it is unreachable, and
  /// Disconnected is imposed once it has been for the whole fault window. Nothing is persisted: the restriction is this
  /// instance's own. Once the datastore answers, the persisted runtime state is read again before the restriction is
  /// lifted, so a mode an operator requested meanwhile holds from the first moment; a failure to read it throws, and the
  /// restriction stays until the next attempt.
  /// </summary>
  /// <remarks>A participant is told of the recovery and cannot veto it: nothing else would ever lift the restriction.</remarks>
  /// <param name="condition">What was found.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The effective state afterward.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingStateDatastoreTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/OperatingStateStuckSinkTests.cs</tests>
  internal async Task<OperatingStateSnapshot> ApplyDatastoreAsync(DatastoreCondition condition, CancellationToken cancellationToken) {
    if (condition.Reachable) {
      _ = await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }
    _ = await _transitionAsync(inputs => inputs with { Datastore = condition }, OperatingStateSource.Datastore, null, cancellationToken,
      cause: new Cause(condition.Reachable ? "the datastore answers again" : _unreachable(condition), DATASTORE_MONITOR, null, Report: false))
      .ConfigureAwait(false);
    return Current;
  }

  private static string _unreachable(DatastoreCondition condition) =>
    OperatingModeDiagnostics.DatastoreDisconnected + " (" + condition.Reason + ")";

  /// <inheritdoc />
  public Task<OperatingModeFleetRequestResult> RequestFleetAsync(
      string mode, OperatingModeScope scope, string reason, string actor, CancellationToken cancellationToken = default) =>
    RequestFleetAsync(mode, scope, reason, actor, null, cancellationToken);

  /// <inheritdoc />
  public async Task<OperatingModeFleetRequestResult> RequestFleetAsync(
      string mode, OperatingModeScope scope, string reason, string actor, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(mode);
    ArgumentNullException.ThrowIfNull(scope);
    ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    ArgumentException.ThrowIfNullOrWhiteSpace(actor);
    var canonical = OperatingModes.Canonicalize(mode);
    if (_inputs.Matrix.RefusalOf(canonical) is { } refusal) {
      throw new ArgumentException(refusal, nameof(mode));
    }
    if (NeedsResolution) {
      _ = await EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
    }
    var persisted = _store is null ? null : await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
    // A hybrid logical clock: past every request this service has seen, and never behind the wall clock, so a sender
    // that has seen none (a new service, a restored copy) still issues a token newer than the fleet's last one.
    var lastSeen = Math.Max(persisted?.FleetSequence ?? 0, _inputs.Runtime?.FleetSequence ?? 0);
    var sequence = Math.Max(lastSeen + 1, _time.GetUtcNow().ToUnixTimeMilliseconds());
    var request = new RequestOperatingModeChange(
      canonical, scope, reason, actor, (Guid)Whizbang.Core.ValueObjects.TrackedGuid.NewRandom(), sequence, expiresAt);
    if (ControlChannel?.Invoke() is { } channel) {
      await channel.PublishAsync(request, cancellationToken).ConfigureAwait(false);
      LogFleetRequestSent(_logger, request.RequestId, canonical, sequence, actor);
      return new OperatingModeFleetRequestResult(request.RequestId, sequence, canonical, Published: true, Local: null);
    }
    var local = await ApplyFleetRequestAsync(request, cancellationToken).ConfigureAwait(false);
    return new OperatingModeFleetRequestResult(request.RequestId, sequence, canonical, Published: false, local);
  }

  /// <summary>
  /// Applies a fleet request this service received (#2713): skipped when the service is out of its scope, ignored when
  /// it is a duplicate of the last request applied, refused when it is stale, names no mode here, would set a mode looser
  /// than configuration or the fence, is not authorized, or a participant vetoes its loosening. Otherwise it is
  /// persisted as the fleet source (shared with every instance) and reported. Emits
  /// <see cref="OperatingModeChangeRequested"/>, then <see cref="OperatingModeChanged"/> or
  /// <see cref="OperatingModeChangeRejected"/>.
  /// </summary>
  /// <param name="request">The request.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What happened to it, and the effective state after.</returns>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The fleet request's checks in the documented order (scope, duplicate, stale, mode, floor, authorization, veto); splitting them would scatter the order the docs describe.")]
  public async Task<OperatingModeFleetOutcome> ApplyFleetRequestAsync(RequestOperatingModeChange request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    var identity = _identity();
    if (!request.Scope.Includes(identity.Service)) {
      return new OperatingModeFleetOutcome(OperatingModeFleetDisposition.NotInScope, null, null, Current);
    }
    if (NeedsResolution) {
      _ = await EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
    }
    var last = _inputs.Runtime;
    if (last?.FleetRequestId == request.RequestId) {
      return new OperatingModeFleetOutcome(OperatingModeFleetDisposition.Duplicate, null, null, Current);
    }
    await _emitAsync(new OperatingModeChangeRequested {
      StreamId = OperatingModeEventStreams.For(identity.Service),
      Service = identity.Service,
      Instance = identity.Instance,
      OccurredAt = _time.GetUtcNow(),
      RequestId = request.RequestId,
      TargetMode = request.TargetMode,
      Actor = request.Actor,
      Reason = request.Reason,
      FleetSequence = request.FleetSequence,
      Services = request.Scope.Services,
    }, cancellationToken).ConfigureAwait(false);
    if (request.FleetSequence <= (last?.FleetSequence ?? 0)) {
      return await _rejectFleetAsync(request, OperatingModeRejectionKind.Stale,
        "fleet sequence " + request.FleetSequence + " is not higher than the last one applied here (" + last!.FleetSequence + ")",
        cancellationToken).ConfigureAwait(false);
    }
    var mode = OperatingModes.Canonicalize(request.TargetMode);
    var matrix = _inputs.Matrix;
    if (matrix.RefusalOf(mode) is { } unknown) {
      return await _rejectFleetAsync(request, OperatingModeRejectionKind.UnknownMode, unknown, cancellationToken).ConfigureAwait(false);
    }
    if (!string.Equals(mode, OperatingModes.NORMAL, StringComparison.Ordinal) && _floorLooserThan(mode) is { } floor) {
      return await _rejectFleetAsync(request, OperatingModeRejectionKind.LoosensPastASourceItDoesNotOwn,
        OperatingModeDiagnostics.LoosenRefused + ": " + mode + " is looser than " + floor
        + ", which a fleet request does not own", cancellationToken).ConfigureAwait(false);
    }
    var bindingId = Current.Fence?.ActiveBindingId;
    var row = _fleetRow(request, mode, last, bindingId);
    var proposed = _compose(_inputs with { Runtime = row }, _time.GetUtcNow(), Current);
    var authorizer = Authorizer?.Invoke() ?? _defaultAuthorizer;
    var authorization = await authorizer.AuthorizeAsync(new OperatingModeChangeContext(request, Current, proposed), cancellationToken)
      .ConfigureAwait(false);
    if (!authorization.Allowed) {
      return await _rejectFleetAsync(request, OperatingModeRejectionKind.Unauthorized, authorization.Reason ?? "not authorized",
        cancellationToken).ConfigureAwait(false);
    }
    // Set inside the transition, under its lock; a box so the read after it is not mistaken for a constant.
    var stale = new StrongBox<bool>();
    var outcome = await _transitionAsync(
      inputs => inputs with { Runtime = _fleetRow(request, mode, inputs.Runtime, bindingId) },
      OperatingStateSource.Fleet,
      async (inputs, ct) => {
        PersistedOperatingState? written;
        if (_store is not null) {
          written = await _store.WriteFleetAsync(request, mode, bindingId, ct).ConfigureAwait(false);
        } else {
          // Without a database the instance itself decides, under the transition's lock.
          written = request.FleetSequence > (_inputs.Runtime?.FleetSequence ?? 0) ? inputs.Runtime : null;
        }
        stale.Value = written is null;
        return stale.Value ? _inputs : inputs with { Runtime = written };
      },
      cancellationToken,
      cause: new Cause(request.Reason, request.Actor, request.RequestId, Report: true)).ConfigureAwait(false);
    if (stale.Value) {
      return await _rejectFleetAsync(request, OperatingModeRejectionKind.Stale,
        "a fleet request at least as new was applied first", cancellationToken).ConfigureAwait(false);
    }
    if (outcome.Veto is { } veto) {
      return await _rejectFleetAsync(request, OperatingModeRejectionKind.Vetoed, veto, cancellationToken).ConfigureAwait(false);
    }
    LogFleetRequestApplied(_logger, request.RequestId, mode, request.FleetSequence, request.Actor, Current.Mode);
    return new OperatingModeFleetOutcome(OperatingModeFleetDisposition.Applied, null, null, Current);
  }

  /// <summary>
  /// Reports the resolved state once at start (#2713): an <see cref="OperatingModeChanged"/> with no
  /// <see cref="OperatingModeChanged.From"/>, so a fleet that just started reports its state without being asked. The
  /// startup resolution calls it once the state is resolved.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the event is emitted.</returns>
  public Task AnnounceAsync(CancellationToken cancellationToken = default) {
    var current = Current;
    return _emitChangedAsync(null, current, current.ImposedBy, null, cancellationToken);
  }

  private static readonly DefaultOperatingModeChangeAuthorizer _defaultAuthorizer = new();

  private PersistedOperatingState _fleetRow(RequestOperatingModeChange request, string mode, PersistedOperatingState? last, Guid? bindingId) =>
    new(mode, request.Reason, request.Actor, (last?.Sequence ?? 0) + 1, _time.GetUtcNow(), bindingId, request.RequestId) {
      Source = OperatingStateSource.Fleet,
      FleetSequence = request.FleetSequence,
      FleetRequestId = request.RequestId,
      ExpiresAt = request.ExpiresAt,
    };

  /// <summary>The source a mode looser than <paramref name="mode"/> comes from (configuration, the fence), or null.</summary>
  private string? _floorLooserThan(string mode) {
    var matrix = _inputs.Matrix;
    var configured = _inputs.Configuration.Mode;
    if (matrix.GetCapabilities().Any(c => matrix.Outcome(mode, c) < matrix.Outcome(configured, c))) {
      return "the configured mode (" + configured + ")";
    }
    return _inputs.Fence is { Isolates: true } && matrix.GetCapabilities().Any(c => matrix.Outcome(mode, c) < matrix.Outcome(OperatingModes.ISOLATED, c))
      ? "the environment fence (" + OperatingModes.ISOLATED + ")"
      : null;
  }

  private async Task<OperatingModeFleetOutcome> _rejectFleetAsync(
      RequestOperatingModeChange request, OperatingModeRejectionKind kind, string reason, CancellationToken cancellationToken) {
    var identity = _identity();
    LogFleetRequestRejected(_logger, request.RequestId, request.TargetMode, kind, reason);
    if (_store is not null) {
      await _bestEffortAsync(ct => _store.RecordAsync(OperatingStateSource.Fleet, Current.Mode, Current.Mode,
        "fleet request " + request.RequestId + " rejected (" + kind + "): " + reason, request.Actor, ct), cancellationToken).ConfigureAwait(false);
    }
    await _emitAsync(new OperatingModeChangeRejected {
      StreamId = OperatingModeEventStreams.For(identity.Service),
      Service = identity.Service,
      Instance = identity.Instance,
      OccurredAt = _time.GetUtcNow(),
      RequestId = request.RequestId,
      FleetSequence = request.FleetSequence,
      Kind = kind,
      Reason = reason,
    }, cancellationToken).ConfigureAwait(false);
    return new OperatingModeFleetOutcome(OperatingModeFleetDisposition.Rejected, kind, reason, Current);
  }

  private OperatingModeIdentity _identity() => Identity?.Invoke() ?? _unnamed;

  private static readonly OperatingModeIdentity _unnamed = new("unnamed", Guid.Empty);

  private Task _emitChangedAsync(
      OperatingStateSnapshot? from, OperatingStateSnapshot to, OperatingStateSource source, Cause? cause, CancellationToken cancellationToken) {
    var identity = _identity();
    var imposer = to.Impositions.First(i => i.Source == to.ImposedBy);
    return _emitAsync(new OperatingModeChanged {
      StreamId = OperatingModeEventStreams.For(identity.Service),
      Service = identity.Service,
      Instance = identity.Instance,
      OccurredAt = _time.GetUtcNow(),
      From = from?.Mode,
      To = to.Mode,
      Source = source,
      Reason = cause?.Reason ?? to.Reason,
      Actor = cause?.Actor ?? imposer.Actor,
      RequestId = cause?.RequestId,
      FleetSequence = _inputs.Runtime?.FleetSequence ?? 0,
      EffectiveCapabilities = [.. to.Outcomes().OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => new EffectiveCapability(o.Key, o.Value))],
    }, cancellationToken);
  }

  private Task _emitReboundAsync(Guid fromBinding, Guid toBinding, string actor, string reason, CancellationToken cancellationToken) {
    var identity = _identity();
    return _emitAsync(new EnvironmentRebound {
      StreamId = OperatingModeEventStreams.For(identity.Service),
      Service = identity.Service,
      Instance = identity.Instance,
      OccurredAt = _time.GetUtcNow(),
      FromBinding = fromBinding,
      ToBinding = toBinding,
      Actor = actor,
      Reason = reason,
    }, cancellationToken);
  }

  private async Task _emitAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
    if (EventSinks?.Invoke() is not { } sinks) {
      return;
    }
    foreach (var sink in sinks) {
      await _bestEffortAsync(ct => sink.OnEventAsync(operatingModeEvent, ct).AsTask(), cancellationToken).ConfigureAwait(false);
    }
  }

  private async Task _expireAsync(Guid requestId) {
    var before = Current.Mode;
    _ = await _transitionAsync(inputs => inputs, OperatingStateSource.Fleet, null, CancellationToken.None,
      cause: new Cause("request " + requestId + " expired", "expiry", requestId, Report: false)).ConfigureAwait(false);
    LogRequestExpired(_logger, requestId, Current.Mode);
    if (_store is not null) {
      await _bestEffortAsync(ct => _store.RecordAsync(OperatingStateSource.Fleet, before, Current.Mode,
        "request " + requestId + " expired", "expiry", ct), CancellationToken.None).ConfigureAwait(false);
    }
  }

  /// <inheritdoc />
  public void Dispose() {
    System.Diagnostics.Activity.CurrentChanged -= _onCurrentActivityChanged;
    lock (_lock) {
      _expiry?.Dispose();
    }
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
    result = await _rebindByConfigurationAsync(result, fenceOptions, cancellationToken).ConfigureAwait(false);
    if (result is { Isolates: true }) {
      LogFenceIsolates(_logger, OperatingModeDiagnostics.Describe(result));
      await _emitRestoreDetectedAsync(result, cancellationToken).ConfigureAwait(false);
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
  /// new binding id); while it stays set and finds nothing to rebind, every start warns. Without it,
  /// Whizbang:EnvironmentFence:AutoRebindFrom rebinds a restored copy between two listed environments the same way.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceAutoRebindTests.cs</tests>
  private async Task<EnvironmentFenceResult?> _rebindByConfigurationAsync(
      EnvironmentFenceResult? result, EnvironmentFenceOptions options, CancellationToken cancellationToken) {
    if (_fence is null) {
      return result;
    }
    string reason;
    if (options.RebindEnvironment) {
      if (result is not { Isolates: true }) {
        LogRebindLeftSet(_logger, OperatingModeDiagnostics.RebindLeftSet.ToString());
        return result;
      }
      reason = EnvironmentFenceOptions.SECTION + ":RebindEnvironment";
    } else if (_autoRebindReason(result, options) is { } automatic) {
      reason = automatic;
    } else {
      return result;
    }
    var rebound = await _fence.RebindAsync(reason, CONFIGURATION, cancellationToken).ConfigureAwait(false);
    LogRebound(_logger, CONFIGURATION, reason, rebound.BindingId, _inputs.Configuration.Mode);
    await _emitReboundAsync(result!.Recorded.BindingId, rebound.BindingId, CONFIGURATION, reason, cancellationToken)
      .ConfigureAwait(false);
    if (_store is not null) {
      await _bestEffortAsync(ct => _store.RecordAsync(OperatingStateSource.Fence, OperatingModes.ISOLATED, _inputs.Configuration.Mode,
        "environment rebound by configuration", CONFIGURATION, ct), cancellationToken).ConfigureAwait(false);
    }
    return await _fence.EvaluateAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The audit reason for an automatic rebind, or null when none applies: only a restored copy whose recorded
  /// environment id and configured environment id are both listed (ordinal, trimmed), and never a copy on its source's
  /// broker or on a broker whose marker cannot be read, since claiming that broker would cut off the source.
  /// </summary>
  private string? _autoRebindReason(EnvironmentFenceResult? result, EnvironmentFenceOptions options) {
    if (result is not { Verdict: EnvironmentFenceVerdict.RestoredCopy } || options.AutoRebindFrom.Count == 0) {
      return null;
    }
    var from = result.Recorded.Identity.EnvironmentId;
    var to = result.Current.EnvironmentId;
    if (!_listed(options.AutoRebindFrom, from) || !_listed(options.AutoRebindFrom, to)) {
      return null;
    }
    if (result.Provisional is null && result.Broker is BrokerMarkerCheck.Matches or BrokerMarkerCheck.Unverifiable) {
      LogAutoRebindSkipped(_logger, OperatingModeDiagnostics.AutoRebindSkipped.ToString(), from!, to!,
        // A marker verdict (Matches, Unverifiable) exists only with a broker marker, which always names its namespace.
        result.Current.BrokerNamespace!,
        result.Broker == BrokerMarkerCheck.Matches ? "the broker is the source environment's" : "the broker's marker cannot be read");
      return null;
    }
    return EnvironmentFenceOptions.SECTION + ":AutoRebindFrom: restored from '" + from + "' into '" + to + "'";
  }

  private static bool _listed(IList<string> environments, string? environmentId) =>
    environmentId is not null
    && environments.Any(listed => string.Equals(listed.Trim(), environmentId, StringComparison.Ordinal));

  private Task _emitRestoreDetectedAsync(EnvironmentFenceResult result, CancellationToken cancellationToken) {
    var identity = _identity();
    return _emitAsync(new EnvironmentRestoreDetected {
      StreamId = OperatingModeEventStreams.For(identity.Service),
      Service = identity.Service,
      Instance = identity.Instance,
      OccurredAt = _time.GetUtcNow(),
      RecordedBindingId = result.Recorded.BindingId,
      Recorded = _place(result.Recorded.Identity),
      Current = _place(result.Current),
      Outcome = result.Verdict,
    }, cancellationToken);
  }

  private static string _place(EnvironmentIdentity identity) =>
    "database '" + identity.DatabaseName + "' on '" + identity.DatabaseHost + "', broker '" + identity.BrokerNamespace
    + "', environment '" + identity.EnvironmentId + "'";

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
      bool refuseLoosening = false,
      Cause? cause = null) {
    await _serialize.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      var before = Current;
      var start = _inputs;
      var proposed = change(start);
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
          if (!vote.Proceed && source != OperatingStateSource.Datastore) {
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
      // Judged again after the commit: a commit that found the change already superseded changes nothing.
      differs = before.Differs(after) || before.IsResolved != after.IsResolved;
      if (!differs) {
        // A commit that kept the inputs it started from (a request found superseded) has nothing to report.
        if (cause is { Report: true } && !ReferenceEquals(proposed, start)) {
          await _emitChangedAsync(before, after, source, cause, cancellationToken).ConfigureAwait(false);
        }
        return (false, null);
      }
      // A datastore lost for less than the fault window holds consuming and changes no mode: the monitor reports it, and
      // here it is no transition between modes.
      var reports = source != OperatingStateSource.Datastore || !string.Equals(before.Mode, after.Mode, StringComparison.Ordinal);
      if (reports) {
        LogTransitioned(_logger, before.Mode, after.Mode, source, after.Reason);
        _transitions?.Add(1,
          new KeyValuePair<string, object?>("from", before.Mode),
          new KeyValuePair<string, object?>("to", after.Mode),
          new KeyValuePair<string, object?>("source", source.ToString()));
      }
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
      if (before.IsResolved && reports) {
        // The resolution at start is reported once, by AnnounceAsync, rather than as a transition from an unresolved state.
        var emitted = _emitChangedAsync(before, after, source, cause, cancellationToken);
        if (after.DatastoreReachable) {
          await emitted.ConfigureAwait(false);
        }
        // Otherwise not waited for: a sink that records it in the lost datastore would hold the next transition, the
        // recovery included, until it gives up. Each sink's failure is logged on its own.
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
      _scheduleExpiry(inputs.Runtime);
    }
    changed.TrySetResult();
  }

  /// <summary>
  /// Arms the timer that releases a request with an expiry (#2713) at that time; a request without one, or already past
  /// it, disarms it. The composition already ignores an expired request, so the timer only makes the release a
  /// transition that is reported.
  /// </summary>
  private void _scheduleExpiry(PersistedOperatingState? runtime) {
    _expiry?.Dispose();
    _expiry = null;
    if (runtime?.ExpiresAt is not { } expiresAt) {
      return;
    }
    var due = expiresAt - _time.GetUtcNow();
    if (due <= TimeSpan.Zero) {
      return;
    }
    var requestId = runtime.RequestId;
    _expiry = _time.CreateTimer(_onExpiry, requestId, due, Timeout.InfiniteTimeSpan);
  }

  private void _onExpiry(object? requestId) {
    _ = _bestEffortAsync(_ => _expireAsync((Guid)requestId!), CancellationToken.None);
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
        && (runtime.ExpiresAt is not { } expiresAt || expiresAt > now)
        && _appliesHere(runtime, fence)) {
      impositions.Add(new OperatingStateImposition(
        runtime.Source, runtime.Mode, runtime.Reason, runtime.Actor, runtime.ChangedAt));
    }
    var datastore = inputs.Datastore;
    if (datastore.Disconnected) {
      impositions.Add(new OperatingStateImposition(
        OperatingStateSource.Datastore, OperatingModes.DISCONNECTED, _unreachable(datastore), DATASTORE_MONITOR,
        // Always set while it is unreachable.
        datastore.Since.GetValueOrDefault()));
    }
    var draft = new OperatingStateSnapshot(
      inputs.Matrix, impositions, inputs.Resolved, NeedsResolution, fence, _isProtected(inputs),
      inputs.Runtime?.Sequence ?? 0, now) {
      DatastoreReachable = datastore.Reachable,
    };
    if (before is not null && string.Equals(before.Mode, draft.Mode, StringComparison.Ordinal)) {
      return new OperatingStateSnapshot(
        inputs.Matrix, impositions, inputs.Resolved, NeedsResolution, fence, _isProtected(inputs),
        inputs.Runtime?.Sequence ?? 0, before.Since) {
        DatastoreReachable = datastore.Reachable,
      };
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

  /// <summary>What caused a transition, for the event that reports it; Report reports it even when nothing changed.</summary>
  private sealed record Cause(string Reason, string Actor, Guid? RequestId, bool Report);

  private sealed record Inputs(
      OperatingStateImposition Configuration,
      PersistedOperatingState? Runtime,
      EnvironmentFenceResult? Fence,
      bool Resolved,
      OperatingModeMatrix Matrix,
      OperatingModeOptions Options) {
    /// <summary>What this instance last found out about its datastore (#2988); never persisted.</summary>
    public DatastoreCondition Datastore { get; init; } = DatastoreCondition.Connected;
  }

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

  [LoggerMessage(EventId = 20, Level = LogLevel.Warning,
    Message = "{Diagnostic}: a copy restored from '{From}' into '{To}' was not rebound automatically: {Why} ({BrokerNamespace}). It stays Isolated; give it its own broker namespace, or rebind it with Whizbang:EnvironmentFence:RebindEnvironment")]
  static partial void LogAutoRebindSkipped(ILogger logger, string diagnostic, string from, string to, string brokerNamespace, string why);

  [LoggerMessage(EventId = 15, Level = LogLevel.Information, Message = "Operating mode from {Source}: {Mode}")]
  static partial void LogSourceLine(ILogger logger, string source, string mode);

  [LoggerMessage(EventId = 16, Level = LogLevel.Information,
    Message = "Operating state: fleet request {RequestId} for {Mode} (fleet sequence {FleetSequence}) sent by {Actor}")]
  static partial void LogFleetRequestSent(ILogger logger, Guid requestId, string mode, long fleetSequence, string actor);

  [LoggerMessage(EventId = 17, Level = LogLevel.Information,
    Message = "Operating state: fleet request {RequestId} for {Mode} (fleet sequence {FleetSequence}) by {Actor} applied; effective mode {Effective}")]
  static partial void LogFleetRequestApplied(ILogger logger, Guid requestId, string mode, long fleetSequence, string actor, string effective);

  [LoggerMessage(EventId = 18, Level = LogLevel.Warning,
    Message = "Operating state: fleet request {RequestId} for {Mode} rejected ({Kind}): {Reason}")]
  static partial void LogFleetRequestRejected(ILogger logger, Guid requestId, string mode, OperatingModeRejectionKind kind, string reason);

  [LoggerMessage(EventId = 19, Level = LogLevel.Information,
    Message = "Operating state: request {RequestId} expired; effective mode {Effective}")]
  static partial void LogRequestExpired(ILogger logger, Guid requestId, string effective);

  [LoggerMessage(EventId = 14, Level = LogLevel.Information,
    Message = "Operating state: runtime request {RequestId} released by {Actor} ({Reason}): released {Released}; effective mode {Effective}")]
  static partial void LogRuntimeRelease(ILogger logger, Guid requestId, string actor, string reason, bool released, string effective);
}
