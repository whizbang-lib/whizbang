// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Health;
using Whizbang.Core.Locks;
using Whizbang.Core.Signals;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The operating mode's locks (#2714): a capability that resolves to Hold is an exclusive holding of the operating mode
/// on lock <see cref="CAPABILITY_LOCK"/>, key = the capability. A message whose receptor needs it is parked on the key
/// in place of its completion (no attempt spent, nothing dead-lettered), and a later message of a stream with a parked
/// message parks behind it. When the capability stops resolving to Hold the holding is released, its key is handed to
/// the parked messages, and they return to the inbox in order. Nothing expires.
/// </summary>
/// <remarks>
/// <para>
/// The streams with a parked message are kept in this process, so a message of any other stream (and every message,
/// while nothing is parked) is dispatched with no database read. The view is refreshed at start, on every park this
/// instance makes, and when any instance parks or releases (a durable signal).
/// </para>
/// <para>
/// It is one of Whizbang's operating-mode gates: a transition reconciles the holdings with the state (opens the ones a
/// held capability needs, releases the rest) and re-dispatches what was handed off. Start does the same once the state
/// is resolved, so a holding a restart left behind is released when its capability no longer holds.
/// </para>
/// </remarks>
/// <docs>operations/operating-mode/app-hooks#parked-messages</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/OperatingModeLocksTests.cs</tests>
public sealed partial class OperatingModeLocks : BackgroundService, IOperatingModeGate, IWhizbangHealthSource,
    Whizbang.Core.Observability.IDbMechanismOwner {
  /// <summary>The lock a held capability is an exclusive holding of; the key is the capability.</summary>
  public const string CAPABILITY_LOCK = "whizbang.capability";

  /// <summary>The scope of the operating mode's locks: the whole service database.</summary>
  public const string SCOPE = "";

  /// <summary>The actor a release by the operating mode records.</summary>
  public const string ACTOR = "operating-mode";

  /// <summary>The health component.</summary>
  public const string COMPONENT_NAME = "locks";

  /// <summary>The gauge of parked messages.</summary>
  public const string PARKED_GAUGE = "whizbang.locks.waiters";

  /// <summary>The gauge of the oldest parked message's age, in seconds.</summary>
  public const string OLDEST_AGE_GAUGE = "whizbang.locks.waiters.oldest_age";

  private const int RUNS_PER_CALL = 100;

  /// <inheritdoc />
  public Whizbang.Core.Observability.DbMechanism DbMechanism => Whizbang.Core.Observability.DbMechanism.Locks;

  private readonly ILockStore _store;
  private readonly IOperatingState _state;
  private readonly Func<Guid> _instanceId;
  private readonly Func<ISignalBus?> _signalBus;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly SemaphoreSlim _reconcile = new(1, 1);
  private volatile ParkedMessages _parked = ParkedMessages.None;
  private volatile HashSet<Guid> _streams = [];
  private readonly List<ISignalSubscription> _subscriptions = [];

  /// <summary>Creates the locks.</summary>
  /// <param name="store">The lock tables.</param>
  /// <param name="state">The operating state.</param>
  /// <param name="instanceId">This instance's id.</param>
  /// <param name="signalBus">Where every instance hears a park or a release; resolving nothing hears none.</param>
  /// <param name="timeProvider">The clock.</param>
  /// <param name="logger">The logger.</param>
  /// <param name="meterFactory">Where the gauges are created; null records none.</param>
  public OperatingModeLocks(
      ILockStore store, IOperatingState state, Func<Guid> instanceId, Func<ISignalBus?> signalBus, TimeProvider timeProvider,
      ILogger<OperatingModeLocks> logger, IMeterFactory? meterFactory) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(state);
    ArgumentNullException.ThrowIfNull(instanceId);
    ArgumentNullException.ThrowIfNull(signalBus);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(logger);
    _store = store;
    _state = state;
    _instanceId = instanceId;
    _signalBus = signalBus;
    _time = timeProvider;
    _logger = logger;
    if (meterFactory is not null) {
      var meter = meterFactory.Create(new MeterOptions(OperatingStateEngine.METER_NAME));
      _ = meter.CreateObservableGauge(PARKED_GAUGE, () => _parked.Messages,
        description: "Messages parked on a lock (an operating-mode hold), waiting to be re-dispatched.");
      _ = meter.CreateObservableGauge(OLDEST_AGE_GAUGE, () => OldestAge.TotalSeconds, unit: "s",
        description: "How long the oldest parked message has waited, in seconds; 0 when none is parked.");
    }
  }

  /// <summary>The parked messages as this instance last read them.</summary>
  public ParkedMessages Parked => _parked;

  /// <summary>How long the oldest parked message has waited; zero when none is parked.</summary>
  public TimeSpan OldestAge => _parked.OldestParkedAt is { } oldest ? _time.GetUtcNow() - oldest : TimeSpan.Zero;

  /// <summary>Raised after each reconciliation: the signal a test waits on.</summary>
  public event Action Reconciled = static () => { };

  /// <inheritdoc />
  public string Component => COMPONENT_NAME;

  /// <summary>
  /// Whether a message of <paramref name="streamId"/> must park behind a parked message of its stream, as far as this
  /// instance knows: no database read.
  /// </summary>
  /// <param name="streamId">The message's stream; null for a message with none, which never parks behind anything.</param>
  /// <returns>Whether its stream has a parked message.</returns>
  public bool HasParked(Guid? streamId) => streamId is { } stream && _streams.Contains(stream);

  /// <summary>
  /// Parks a claimed inbox message on <paramref name="capability"/>'s lock, in place of its completion. The park holds
  /// the key for the operating mode in the same transaction when nobody holds it, so the message waits even when the
  /// holding was released behind the operating mode's back.
  /// </summary>
  /// <param name="messageId">The inbox message.</param>
  /// <param name="capability">The held capability its receptor needs.</param>
  /// <param name="streamId">Its stream, remembered so the stream's later messages park behind it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was parked.</returns>
  public async Task<bool> ParkAsync(Guid messageId, string capability, Guid? streamId, CancellationToken cancellationToken) {
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    var parked = await _store.ParkInboxMessageAsync(
      messageId, CAPABILITY_LOCK, capability, LockHolderKind.OperatingMode, _instanceId(), cancellationToken).ConfigureAwait(false);
    if (parked && streamId is { } stream) {
      _streams = [.. _streams, stream];
    }
    LogParked(_logger, messageId, capability, parked);
    return parked;
  }

  /// <summary>
  /// Parks a claimed inbox message behind its stream's parked messages, on the same key, when its stream has one.
  /// </summary>
  /// <param name="messageId">The inbox message.</param>
  /// <param name="streamId">Its stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was parked; false when its stream has nothing parked.</returns>
  public async Task<bool> ParkBehindAsync(Guid messageId, Guid? streamId, CancellationToken cancellationToken) {
    if (!HasParked(streamId)) {
      return false;
    }
    var parked = await _store.ParkInboxMessageAsync(messageId, null, null, null, _instanceId(), cancellationToken).ConfigureAwait(false);
    LogParkedBehind(_logger, messageId, streamId!.Value, parked);
    return parked;
  }

  /// <inheritdoc />
  /// <remarks>
  /// A transition reconciles the holdings with the new state and re-dispatches what it hands off. While this instance
  /// cannot reach the datastore nothing is reconciled (#2988): the holdings are in it, and they are every instance's; the
  /// transition that reports the datastore back reconciles them.
  /// </remarks>
  public Task ApplyAsync(OperatingStateSnapshot state, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(state);
    return state.DatastoreReachable ? ReconcileAsync(state, cancellationToken) : Task.CompletedTask;
  }

  /// <summary>
  /// Reconciles the operating mode's holdings with <paramref name="state"/>: releases each holding whose capability no
  /// longer resolves to Hold (its history says why), opens one for each recorded capability that does, re-dispatches
  /// every granted parked message, and refreshes the view of the parked streams.
  /// </summary>
  /// <param name="state">The state.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when it is done.</returns>
  public async Task ReconcileAsync(OperatingStateSnapshot state, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(state);
    await _reconcile.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      // The database's holdings, not a remembered token: a holding released behind the operating mode's back is opened
      // again here, and one it no longer needs is released whoever opened it.
      var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var holding in await _store.ListHoldingsAsync(CAPABILITY_LOCK, cancellationToken).ConfigureAwait(false)) {
        if (holding.HolderKind != LockHolderKind.OperatingMode) {
          continue;
        }
        if (_holds(state, holding.LockKey)) {
          _ = held.Add(holding.LockKey);
          continue;
        }
        var released = await _store.ReleaseAsync(holding.Token,
          holding.LockKey + " is " + state.Outcome(holding.LockKey) + " in operating mode " + state.Mode, ACTOR, cancellationToken)
          .ConfigureAwait(false);
        LogReleased(_logger, holding.LockKey, holding.Token, released);
      }
      foreach (var capability in RequiredCapabilities.GetAll().Where(c => !held.Contains(c) && _holds(state, c))) {
        _ = await _store.AcquireHoldAsync(CAPABILITY_LOCK, SCOPE, capability, LockHolderKind.OperatingMode, _instanceId(), cancellationToken)
          .ConfigureAwait(false);
      }
      await RedispatchAsync(cancellationToken).ConfigureAwait(false);
    } finally {
      _reconcile.Release();
    }
    Reconciled();
  }

  /// <summary>
  /// Returns every granted parked message to the inbox, run by run, and refreshes the view of the parked streams.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when nothing granted is left.</returns>
  public async Task RedispatchAsync(CancellationToken cancellationToken) {
    while ((await _store.RedispatchParkedAsync(RUNS_PER_CALL, cancellationToken).ConfigureAwait(false)) is { Count: > 0 } returned) {
      LogRedispatched(_logger, returned.Count);
    }
    await RefreshAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Reads the parked messages again: their count, the oldest, and their streams.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the view is current.</returns>
  public async Task RefreshAsync(CancellationToken cancellationToken) {
    var parked = await _store.ParkedAsync(cancellationToken).ConfigureAwait(false);
    _parked = parked;
    _streams = [.. parked.Streams];
  }

  /// <inheritdoc />
  /// <remarks>
  /// Parked messages are by design: <see cref="ComponentState.PausedByDesign"/> with how many and since when, so a hold
  /// that keeps messages waiting is visible on every dashboard and never silent.
  /// </remarks>
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    var parked = _parked;
    return ValueTask.FromResult(parked.Messages == 0
      ? new ComponentHealth(ComponentState.Operational, "no parked messages")
      : new ComponentHealth(ComponentState.PausedByDesign,
        parked.Messages + " messages parked on operating-mode locks; the oldest for " + OldestAge));
  }

  /// <inheritdoc />
  /// <remarks>
  /// Once the state is resolved: hears every instance's parks and releases, then reconciles once, so a holding left
  /// behind by a restart is released when its capability no longer holds and what it handed off is re-dispatched.
  /// </remarks>
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    var state = await _resolvedAsync(stoppingToken).ConfigureAwait(false);
    if (_signalBus() is { IsConfigured: true } bus) {
      _subscriptions.Add(bus.Subscribe<LockReleasedSignal>(_ => _onSignal(redispatch: true)));
      _subscriptions.Add(bus.Subscribe<LockWaiterParkedSignal>(_ => _onSignal(redispatch: false)));
    }
    await _bestEffortAsync(ct => ReconcileAsync(state, ct)).ConfigureAwait(false);
  }

  /// <summary>The state once it is resolved: at once when it is, otherwise on the transition that resolves it.</summary>
  private async Task<OperatingStateSnapshot> _resolvedAsync(CancellationToken cancellationToken) {
    var resolved = new TaskCompletionSource<OperatingStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    void onChanged(OperatingStateSnapshot state) {
      if (state.IsResolved) {
        resolved.TrySetResult(state);
      }
    }
    _state.Changed += onChanged;
    try {
      try {
        return await _state.EnsureResolvedAsync(cancellationToken).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        // The startup resolution retries it; the wait below ends on the transition that resolves it.
        LogStepFailed(_logger, ex);
      }
      return await resolved.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    } finally {
      _state.Changed -= onChanged;
    }
  }

  /// <inheritdoc />
  public override void Dispose() {
    foreach (var subscription in _subscriptions) {
      subscription.Dispose();
    }
    _reconcile.Dispose();
    base.Dispose();
  }

  private ValueTask _onSignal(bool redispatch) {
    _ = _bestEffortAsync(redispatch ? RedispatchAsync : RefreshAsync);
    return ValueTask.CompletedTask;
  }

  private async Task _bestEffortAsync(Func<CancellationToken, Task> step) {
    try {
      await step(CancellationToken.None).ConfigureAwait(false);
    } catch (Exception ex) {
      // A missed refresh is retried by the next signal, transition or park; the parked messages stay where they are.
      LogStepFailed(_logger, ex);
    }
  }

  /// <summary>Every holding, or those of one lock.</summary>
  /// <param name="lockName">The lock, or null for every lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The holdings.</returns>
  public Task<IReadOnlyList<LockHolding>> ListHoldingsAsync(string? lockName, CancellationToken cancellationToken) =>
    _store.ListHoldingsAsync(lockName, cancellationToken);

  /// <summary>
  /// Releases a holding as an operator (the store records who and why); the operating mode's holding of a capability that
  /// still resolves to Hold is refused. <see cref="LockAdministration"/> routes an operating-mode holding here.
  /// </summary>
  /// <param name="token">The holding.</param>
  /// <param name="actor">Who.</param>
  /// <param name="reason">Why.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was held and is now released.</returns>
  /// <exception cref="InvalidOperationException">
  /// The holding is the operating mode's and its capability still resolves to Hold: what it parked would only be held
  /// again, so the way to release it is to change the operating mode.
  /// </exception>
  public async Task<bool> ForceReleaseAsync(long token, string actor, string reason, CancellationToken cancellationToken) {
    var holding = (await _store.ListHoldingsAsync(CAPABILITY_LOCK, cancellationToken).ConfigureAwait(false))
      .FirstOrDefault(h => h.Token == token && h.HolderKind == LockHolderKind.OperatingMode);
    var state = _state.Current;
    if (holding is not null && _holds(state, holding.LockKey)) {
      throw new InvalidOperationException(
        "Holding " + token + " is the operating mode's hold of capability " + holding.LockKey + ", which resolves to Hold in operating "
        + "mode " + state.Mode + "; releasing it would return its parked messages only to hold them again. To release it, change "
        + "the operating mode so that " + holding.LockKey + " no longer resolves to Hold.");
    }
    return await _store.ForceReleaseAsync(token, actor, reason, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Whether <paramref name="capability"/> resolves to Hold. A capability no code declares any longer stays held, so
  /// what it parked is never re-dispatched to a receptor whose capability nobody can judge; it is logged.
  /// </summary>
  private bool _holds(OperatingStateSnapshot state, string capability) {
    try {
      return state.Outcome(capability) == CapabilityOutcome.Hold;
    } catch (UndeclaredCapabilityException ex) {
      LogUndeclared(_logger, ex, capability);
      return true;
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Operating mode: inbox message {MessageId} parked on held capability {Capability} (parked: {Parked})")]
  static partial void LogParked(ILogger logger, Guid messageId, string capability, bool parked);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Operating mode: inbox message {MessageId} parked behind its stream {StreamId} (parked: {Parked})")]
  static partial void LogParkedBehind(ILogger logger, Guid messageId, Guid streamId, bool parked);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "Operating mode: capability {Capability} no longer holds; holding {Token} released (was held: {Released})")]
  static partial void LogReleased(ILogger logger, string capability, long token, bool released);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Operating mode: {Count} parked messages returned to the inbox")]
  static partial void LogRedispatched(ILogger logger, int count);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Operating mode: a step of the locks failed; the next signal, transition or park tries again")]
  static partial void LogStepFailed(ILogger logger, Exception exception);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Operating mode: capability {Capability} is held on a lock but no code declares it; its parked messages stay parked")]
  static partial void LogUndeclared(ILogger logger, Exception exception, string capability);
}
