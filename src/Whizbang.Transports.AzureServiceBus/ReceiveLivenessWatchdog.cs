// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// Consume-liveness guard for Azure Service Bus subscriptions. Detects the
/// "alive but deaf" failure mode: a receiver whose underlying AMQP link has dropped
/// without surfacing any error — no <c>ProcessErrorAsync</c> callback fires, nothing is
/// dead-lettered, process-level health checks stay green — while messages accumulate
/// unconsumed on the subscription. Session receivers are particularly exposed: a dropped
/// session receiver strands every message routed to its subscription indefinitely.
/// </summary>
/// <remarks>
/// <para>
/// A waiting message is not yet a stall (#3331). It may have just arrived, or another instance may be handling it: the
/// active count includes messages a receiver holds a lock on, and each instance knows only its own receives. So one
/// reading only makes the subscription a <b>suspect</b>, together with the oldest message waiting on it. The suspicion is
/// about that message: it ends when this instance receives it, when nothing is waiting, or when the oldest message has
/// changed, which means some receiver is working through the backlog. Receives of other messages do not end it (#3462):
/// they show that the subscription receives, not that anybody receives the message that is stuck.
/// </para>
/// <para>
/// A peek returns locked messages too and cannot show that they are locked, so one long-running message looks the same
/// as a stuck one. What tells them apart is time: the stall is confirmed only when the same message has stayed the
/// oldest for longer than any receiver can hold it (<see cref="StallConfirmation"/>). Then nobody is receiving it.
/// </para>
/// <para>
/// A silent subscription is checked once per <see cref="AzureServiceBusOptions.ReceiveLivenessSilenceThreshold"/>, and
/// on every sweep while it is suspected. One that keeps receiving is checked once per
/// <see cref="AzureServiceBusOptions.ReceiveLivenessBusyCheckInterval"/>, and when a confirmation is due.
/// </para>
/// <para>
/// Only the stalled subscription is recovered, and it starts again from a fresh silence window. The broker does not say
/// whose receiver holds the stuck message back, so each instance that confirms the stall replaces its own subscription.
/// An instance whose own receiver is stalled while other instances keep the backlog moving is not detected: from the
/// broker it cannot be told apart from an instance that is simply given no messages, and nothing is waiting on it.
/// </para>
/// </remarks>
/// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs</tests>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs</tests>
internal sealed partial class ReceiveLivenessWatchdog : IAsyncDisposable {
  private readonly AzureServiceBusOptions _options;
  private readonly Func<string, string, CancellationToken, Task<long>> _backlogProbeAsync;
  private readonly Func<string, string, long?, CancellationToken, Task<long?>> _oldestWaitingProbeAsync;
  private readonly Func<string, string, CancellationToken, Task> _recoverAsync;
  private readonly TimeProvider _timeProvider;
  private readonly ILogger _logger;
  private readonly ConcurrentDictionary<(string Topic, string Subscription), DateTimeOffset> _lastReceiveActivity = new();
  private readonly ConcurrentDictionary<(string Topic, string Subscription), byte> _paused = new();
  private readonly ConcurrentDictionary<(string Topic, string Subscription), Suspicion> _suspicions = new();
  private readonly ConcurrentDictionary<(string Topic, string Subscription), DateTimeOffset> _lastCheck = new();
  private readonly TimeSpan _stallConfirmation;
  private readonly CancellationTokenSource _stopTokenSource = new();
  private readonly Lock _startLock = new();
  private Task? _loopTask;
  private bool _disposed;

  /// <summary>
  /// Creates a watchdog over the given probe/recovery callbacks. Monitoring begins when
  /// subscriptions are <see cref="Track"/>ed and <see cref="Start"/> is called.
  /// </summary>
  /// <param name="options">
  /// Transport options carrying the probe interval, silence threshold, busy check interval and confirmation time.
  /// </param>
  /// <param name="backlogProbeAsync">Returns the active message count for a (topic, subscription) pair.</param>
  /// <param name="oldestWaitingProbeAsync">
  /// Returns the sequence number of the oldest message still on a (topic, subscription) pair, at or after the given
  /// sequence number when there is one, or null when there is none.
  /// </param>
  /// <param name="recoverAsync">Re-establishes the one stalled (topic, subscription) pair.</param>
  /// <param name="timeProvider">Time source — injected so tests control the clock.</param>
  /// <param name="logger">Diagnostic logger.</param>
  public ReceiveLivenessWatchdog(
    AzureServiceBusOptions options,
    Func<string, string, CancellationToken, Task<long>> backlogProbeAsync,
    Func<string, string, long?, CancellationToken, Task<long?>> oldestWaitingProbeAsync,
    Func<string, string, CancellationToken, Task> recoverAsync,
    TimeProvider timeProvider,
    ILogger logger) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(backlogProbeAsync);
    ArgumentNullException.ThrowIfNull(oldestWaitingProbeAsync);
    ArgumentNullException.ThrowIfNull(recoverAsync);
    ArgumentNullException.ThrowIfNull(timeProvider);
    ArgumentNullException.ThrowIfNull(logger);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ReceiveLivenessBusyCheckInterval, TimeSpan.Zero);

    _options = options;
    _stallConfirmation = StallConfirmation(options);
    _backlogProbeAsync = backlogProbeAsync;
    _oldestWaitingProbeAsync = oldestWaitingProbeAsync;
    _recoverAsync = recoverAsync;
    _timeProvider = timeProvider;
    _logger = logger;
  }

  /// <summary>
  /// Registers a subscription for liveness monitoring with a fresh silence window.
  /// Called on every (re-)subscribe — a re-established subscription gets a new baseline.
  /// </summary>
  public void Track(string topicName, string subscriptionName) {
    // A subscription established again starts active, so an earlier pause of the entity no longer applies (#2406).
    _paused.TryRemove((topicName, subscriptionName), out _);
    _startAfresh((topicName, subscriptionName));
  }

  /// <summary>
  /// Takes a paused subscription off the watch (#2406): its silence is the pause, not a stall, so a sweep neither counts
  /// it nor recovers it while it stays paused.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#paused-subscriptions</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:SessionSubscription_PausedPastTheSilenceThreshold_IsNotRecoveredAndTakesNoSessionsAsync</tests>
  public void Pause(string topicName, string subscriptionName) =>
    _paused[(topicName, subscriptionName)] = 0;

  /// <summary>
  /// Puts a resumed subscription back on the watch with a fresh silence window, so the time it spent paused is not
  /// counted against it (#2406).
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#paused-subscriptions</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:Subscription_ResumedAfterALongPause_IsWatchedAgainFromAFreshWindowAsync</tests>
  public void Resume(string topicName, string subscriptionName) => Track(topicName, subscriptionName);

  /// <summary>
  /// Every (topic, subscription) currently monitored — the SAME registry of live entities the
  /// backlog-age duty samples, so the duty can never drift from what this instance actually
  /// consumes from.
  /// </summary>
  public IReadOnlyList<(string Topic, string Subscription)> TrackedEntities =>
    [.. _lastReceiveActivity.Keys];

  /// <summary>
  /// Records a received message: the subscription is not silent, and if this is the message it is suspected over, that
  /// message is being handled, so the suspicion ends. Receiving any other message leaves the suspicion as it is (#3462).
  /// </summary>
  /// <param name="topicName">The topic the message was received from.</param>
  /// <param name="subscriptionName">The subscription the message was received from.</param>
  /// <param name="sequenceNumber">The broker's sequence number of the message, as a peek reports it.</param>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_SameMessageStaysTheOldestWhileOthersAreReceived_RecoversOnceConfirmedAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_OldestMessageIsDeliveredHereAgainAndAgain_DoesNotRecoverAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:EveryReceivePath_OnlyTheSuspectedMessageEndsTheSuspicionAsync</tests>
  public void RecordActivity(string topicName, string subscriptionName, long sequenceNumber) {
    var entity = (topicName, subscriptionName);
    _lastReceiveActivity[entity] = _timeProvider.GetUtcNow();
    if (_suspicions.TryGetValue(entity, out var suspicion) && suspicion.OldestSequenceNumber == sequenceNumber) {
      _clear(entity, "the message it was suspected over was received");
    }
  }

  /// <summary>
  /// A subscription with a message waiting, not yet known to be stalled: the oldest message waiting on it, when that
  /// message was first seen, and the level it is reported at. Following the oldest message of a subscription that is
  /// receiving is routine, so only a silent one is reported to an operator.
  /// </summary>
  private sealed record Suspicion(long OldestSequenceNumber, DateTimeOffset Since, LogLevel Level);

  /// <summary>
  /// How long the same message must stay the oldest before the subscription is judged stalled:
  /// <see cref="AzureServiceBusOptions.ReceiveLivenessStallConfirmation"/>, or when unset the longest a receiver can hold
  /// a message, which is the lock renewal time plus the one lock duration the last renewal lasts. Unlimited renewal has
  /// no longest hold, so without a setting it never confirms a stall.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:StallConfirmation_NotSet_IsTheLongestAReceiverCanHoldAMessageAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:StallConfirmation_NotSetWithUnlimitedRenewal_NeverConfirmsAsync</tests>
  internal static TimeSpan StallConfirmation(AzureServiceBusOptions options) {
    if (options.ReceiveLivenessStallConfirmation is { } configured) {
      return configured;
    }
    var renewal = options.MaxAutoLockRenewalDuration;
    var isUnlimited = renewal == Timeout.InfiniteTimeSpan || renewal > TimeSpan.MaxValue - options.SubscriptionLockDuration;
    return isUnlimited ? TimeSpan.MaxValue : renewal + options.SubscriptionLockDuration;
  }

  /// <summary>
  /// One liveness sweep over all tracked subscriptions. Invoked by the periodic loop;
  /// exposed so tests drive sweeps deterministically without the timer.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_MessageArrivesAsTheSubscriptionIsProbedThenIsReceived_DoesNotRecoverAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_AnotherInstanceHoldsOneMessageAcrossSeveralSweeps_DoesNotRecoverAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_AnotherInstanceKeepsASteadyBacklogMoving_DoesNotRecoverAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_BacklogStaysPastTheConfirmationTime_RecoversAtTheDocumentedDelayAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_NeverSilentWithAStuckMessage_RecoversAtTheDocumentedDelayAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_OldestMessageChangesWhileOthersAreReceived_DoesNotRecoverAsync</tests>
  public async Task ProbeAsync(CancellationToken cancellationToken = default) {
    // Ordinal ordering keeps sweep order deterministic regardless of culture.
    var entities = _lastReceiveActivity.Keys
      .OrderBy(e => e.Topic, StringComparer.Ordinal)
      .ThenBy(e => e.Subscription, StringComparer.Ordinal)
      .Where(e => !_paused.ContainsKey(e));   // paused on purpose: not a stall (#2406)

    foreach (var entity in entities) {
      await _probeEntityAsync(entity, cancellationToken);
    }
  }

  private async Task _probeEntityAsync((string Topic, string Subscription) entity, CancellationToken cancellationToken) {
    var now = _timeProvider.GetUtcNow();
    var lastActivity = _lastReceiveActivity[entity];
    var silence = now - lastActivity;
    var isSilent = silence >= _options.ReceiveLivenessSilenceThreshold;
    var suspicion = _suspicions.GetValueOrDefault(entity);
    if (!isSilent && !_isBusyCheckDue(entity, suspicion, now)) {
      return;
    }

    // Recorded before the read, so a broker that cannot be read is not asked on every sweep either.
    _lastCheck[entity] = now;
    long backlog;
    long? oldest;
    try {
      backlog = await _backlogProbeAsync(entity.Topic, entity.Subscription, cancellationToken);
      oldest = backlog == 0
        ? null
        : await _oldestWaitingProbeAsync(
            entity.Topic, entity.Subscription, suspicion?.OldestSequenceNumber, cancellationToken);
    } catch (Exception ex) {
      // Inconclusive: an unreachable broker is evidence neither of a stalled receiver nor of a healthy one.
      LogBacklogProbeFailed(_logger, ex, entity.Topic, entity.Subscription);
      return;
    }

    if (oldest is not { } oldestSequenceNumber) {
      // Healthy idle: nothing to consume explains the silence.
      _clear(entity, "no message is waiting");
      _restartSilenceWindow(entity, now, lastActivity);
      return;
    }

    if (suspicion is not null && suspicion.OldestSequenceNumber != oldestSequenceNumber) {
      _clear(entity, "the backlog is moving");
      if (isSilent) {
        _restartSilenceWindow(entity, now, lastActivity);
        return;
      }
      // The next check of a receiving subscription is a whole interval away, so the new oldest message is followed now.
      suspicion = null;
    }

    if (suspicion is null) {
      suspicion = new Suspicion(oldestSequenceNumber, now, isSilent ? LogLevel.Information : LogLevel.Debug);
      _suspicions[entity] = suspicion;
      LogStallSuspected(_logger, suspicion.Level, entity.Topic, entity.Subscription, silence.TotalSeconds, backlog,
        oldestSequenceNumber, _stallConfirmation.TotalSeconds);
      return;
    }

    // The suspected message received, a new subscription, or a pause, while the broker was being read wins over what
    // was read. Another message received does not: on a busy subscription there always is one.
    if (now - suspicion.Since < _stallConfirmation
        || !_suspicions.ContainsKey(entity)
        || _paused.ContainsKey(entity)) {
      return;
    }

    LogStallDetected(_logger, entity.Topic, entity.Subscription, oldestSequenceNumber,
      (now - suspicion.Since).TotalSeconds, backlog, silence.TotalSeconds);
    await _recoverAsync(entity.Topic, entity.Subscription, cancellationToken);

    // A fresh start for the receiver that replaces this one.
    _startAfresh(entity);
  }

  /// <summary>
  /// Whether a subscription that is receiving is read on this sweep: once per
  /// <see cref="AzureServiceBusOptions.ReceiveLivenessBusyCheckInterval"/>, and when the confirmation time of the message
  /// it is suspected over has passed (#3462).
  /// </summary>
  private bool _isBusyCheckDue((string Topic, string Subscription) entity, Suspicion? suspicion, DateTimeOffset now) =>
    now - _lastCheck.GetOrAdd(entity, now) >= _options.ReceiveLivenessBusyCheckInterval
    || (suspicion is not null && now - suspicion.Since >= _stallConfirmation);

  /// <summary>
  /// The silence is explained, so its window starts again: a quiet subscription is not looked up on every sweep. A
  /// receive recorded in the meantime is kept.
  /// </summary>
  private void _restartSilenceWindow((string Topic, string Subscription) entity, DateTimeOffset now, DateTimeOffset lastActivity) =>
    _lastReceiveActivity.TryUpdate(entity, now, lastActivity);

  /// <summary>A new receiver owes nothing to the one it replaces: no suspicion, a full silence window and check interval.</summary>
  private void _startAfresh((string Topic, string Subscription) entity) {
    var now = _timeProvider.GetUtcNow();
    _suspicions.TryRemove(entity, out _);
    _lastCheck[entity] = now;
    _lastReceiveActivity[entity] = now;
  }

  private void _clear((string Topic, string Subscription) entity, string reason) {
    if (_suspicions.TryRemove(entity, out var suspicion)) {
      LogStallCleared(_logger, suspicion.Level, entity.Topic, entity.Subscription, reason);
    }
  }

  /// <summary>
  /// Starts the periodic sweep loop. Idempotent — a second call is a no-op.
  /// </summary>
  public void Start() {
    lock (_startLock) {
      if (_loopTask is not null || _disposed) {
        return;
      }
      _loopTask = _runLoopAsync(_stopTokenSource.Token);
    }
  }

  private async Task _runLoopAsync(CancellationToken stopToken) {
    // Stopping disposes the timer, which ends the wait with false: the loop's own exit is the way
    // out on shutdown, so the wait itself takes no token.
    using var timer = new PeriodicTimer(_options.ReceiveLivenessProbeInterval, _timeProvider);
    await using var stopping = stopToken.Register(timer.Dispose);
    while (await timer.WaitForNextTickAsync(CancellationToken.None)) {
      try {
        await ProbeAsync(stopToken);
      } catch (OperationCanceledException) when (stopToken.IsCancellationRequested) {
        return;
      } catch (Exception ex) {
        // The loop must survive any sweep failure: a watchdog that dies on first
        // error reproduces the very blind spot it exists to remove.
        LogSweepFailed(_logger, ex);
      }
    }
  }

  [LoggerMessage(Level = LogLevel.Warning, Message = "Receive-liveness backlog probe failed for {TopicName}/{SubscriptionName} - skipping this subscription for this sweep")]
  private static partial void LogBacklogProbeFailed(ILogger logger, Exception exception, string topicName, string subscriptionName);

  [LoggerMessage(Message = "Receive-liveness stall suspected on {TopicName}/{SubscriptionName}: last message received {SilenceSeconds}s ago with {BacklogCount} active messages, the oldest {OldestSequenceNumber} - recovering it if that message is still the oldest after {ConfirmationSeconds}s")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A generated log method takes one parameter per placeholder, plus the level: a silent subscription is reported, a receiving one is routine.")]
  private static partial void LogStallSuspected(ILogger logger, LogLevel level, string topicName, string subscriptionName, double silenceSeconds, long backlogCount, long oldestSequenceNumber, double confirmationSeconds);

  [LoggerMessage(Message = "{TopicName}/{SubscriptionName} is no longer suspected of a receive-liveness stall: {Reason}")]
  private static partial void LogStallCleared(ILogger logger, LogLevel level, string topicName, string subscriptionName, string reason);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Receive-liveness stall detected on {TopicName}/{SubscriptionName}: message {OldestSequenceNumber} has been the oldest for {StuckSeconds}s with {BacklogCount} active messages, last message received {SilenceSeconds}s ago - recovering this subscription")]
  private static partial void LogStallDetected(ILogger logger, string topicName, string subscriptionName, long oldestSequenceNumber, double stuckSeconds, long backlogCount, double silenceSeconds);

  [LoggerMessage(Level = LogLevel.Error, Message = "Receive-liveness sweep failed; will retry on the next interval")]
  private static partial void LogSweepFailed(ILogger logger, Exception exception);

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    Task? loopTask;
    lock (_startLock) {
      if (_disposed) {
        return;
      }
      _disposed = true;
      loopTask = _loopTask;
    }

    await _stopTokenSource.CancelAsync();
    if (loopTask is not null) {
      await loopTask;
    }
    _stopTokenSource.Dispose();
  }
}
