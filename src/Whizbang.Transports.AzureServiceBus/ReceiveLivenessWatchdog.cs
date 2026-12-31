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
/// A silent subscription with messages waiting is not yet a stall (#3331). The message may have just arrived, or another
/// instance may be handling it: the active count includes messages a receiver holds a lock on, and each instance knows
/// only its own receives. So one reading only makes the subscription a <b>suspect</b>, together with the oldest message
/// waiting on it. The suspicion ends when this instance receives a message, when nothing is waiting, or when the oldest
/// message has changed, which means some receiver is working through the backlog.
/// </para>
/// <para>
/// A peek returns locked messages too and cannot show that they are locked, so one long-running message looks the same
/// as a stuck one. What tells them apart is time: the stall is confirmed only when the same message has stayed the
/// oldest for longer than any receiver can hold it (<see cref="StallConfirmation"/>). Then nobody is receiving it.
/// </para>
/// <para>
/// Only the stalled subscription is recovered, and it starts again from a fresh silence window. An instance whose own
/// receiver is stalled while other instances keep the backlog moving is not detected until the backlog stops moving:
/// from the broker it cannot be told apart from an instance that is simply given no messages, and nothing is waiting on it.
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
  private readonly TimeSpan _stallConfirmation;
  private readonly CancellationTokenSource _stopTokenSource = new();
  private readonly Lock _startLock = new();
  private Task? _loopTask;
  private bool _disposed;

  /// <summary>
  /// Creates a watchdog over the given probe/recovery callbacks. Monitoring begins when
  /// subscriptions are <see cref="Track"/>ed and <see cref="Start"/> is called.
  /// </summary>
  /// <param name="options">Transport options carrying the probe interval, silence threshold and confirmation time.</param>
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
    _lastReceiveActivity[(topicName, subscriptionName)] = _timeProvider.GetUtcNow();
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
  /// Records a received message — proof the subscription's receiver is alive.
  /// </summary>
  public void RecordActivity(string topicName, string subscriptionName) =>
    _lastReceiveActivity[(topicName, subscriptionName)] = _timeProvider.GetUtcNow();

  /// <summary>
  /// A silent subscription with a backlog, not yet known to be stalled: the oldest message waiting on it, when that
  /// message was first seen, and the last receive the silence is counted from.
  /// </summary>
  private sealed record Suspicion(long OldestSequenceNumber, DateTimeOffset Since, DateTimeOffset LastActivity);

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
    var suspicion = _suspicions.GetValueOrDefault(entity);
    if (suspicion is not null && suspicion.LastActivity != lastActivity) {
      _clear(entity, "a message was received or the subscription was established again");
      suspicion = null;
    }

    var silence = now - lastActivity;
    if (silence < _options.ReceiveLivenessSilenceThreshold) {
      return;
    }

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
      _explainSilence(entity, suspicion, now, lastActivity, "no message is waiting");
      return;
    }

    if (suspicion is null) {
      _suspicions[entity] = new Suspicion(oldestSequenceNumber, now, lastActivity);
      LogStallSuspected(_logger, entity.Topic, entity.Subscription, silence.TotalSeconds, backlog, oldestSequenceNumber,
        _stallConfirmation.TotalSeconds);
      return;
    }

    if (suspicion.OldestSequenceNumber != oldestSequenceNumber) {
      _explainSilence(entity, suspicion, now, lastActivity, "another receiver is handling the backlog");
      return;
    }

    // A message received, or a pause, while the broker was being read wins over what was read.
    if (now - suspicion.Since < _stallConfirmation
        || _lastReceiveActivity[entity] != lastActivity
        || _paused.ContainsKey(entity)) {
      return;
    }

    LogStallDetected(_logger, entity.Topic, entity.Subscription, silence.TotalSeconds, backlog, oldestSequenceNumber,
      (now - suspicion.Since).TotalSeconds);
    await _recoverAsync(entity.Topic, entity.Subscription, cancellationToken);

    // A fresh start for the receiver that replaces this one.
    _suspicions.TryRemove(entity, out _);
    _lastReceiveActivity[entity] = _timeProvider.GetUtcNow();
  }

  /// <summary>
  /// The silence is explained, so its window starts again: a quiet subscription is not looked up on every sweep. A
  /// receive recorded in the meantime is kept.
  /// </summary>
  private void _explainSilence(
      (string Topic, string Subscription) entity, Suspicion? suspicion, DateTimeOffset now, DateTimeOffset lastActivity, string reason) {
    if (suspicion is not null) {
      _clear(entity, reason);
    }
    _lastReceiveActivity.TryUpdate(entity, now, lastActivity);
  }

  private void _clear((string Topic, string Subscription) entity, string reason) {
    _suspicions.TryRemove(entity, out _);
    LogStallCleared(_logger, entity.Topic, entity.Subscription, reason);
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

  [LoggerMessage(Level = LogLevel.Information, Message = "Receive-liveness stall suspected on {TopicName}/{SubscriptionName}: silent for {SilenceSeconds}s with {BacklogCount} active messages, the oldest {OldestSequenceNumber} - recovering it if that message is still the oldest after {ConfirmationSeconds}s")]
  private static partial void LogStallSuspected(ILogger logger, string topicName, string subscriptionName, double silenceSeconds, long backlogCount, long oldestSequenceNumber, double confirmationSeconds);

  [LoggerMessage(Level = LogLevel.Information, Message = "{TopicName}/{SubscriptionName} is no longer suspected of a receive-liveness stall: {Reason}")]
  private static partial void LogStallCleared(ILogger logger, string topicName, string subscriptionName, string reason);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Receive-liveness stall detected on {TopicName}/{SubscriptionName}: silent for {SilenceSeconds}s with {BacklogCount} active messages, and message {OldestSequenceNumber} has been the oldest for {StuckSeconds}s - recovering this subscription")]
  private static partial void LogStallDetected(ILogger logger, string topicName, string subscriptionName, double silenceSeconds, long backlogCount, long oldestSequenceNumber, double stuckSeconds);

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
