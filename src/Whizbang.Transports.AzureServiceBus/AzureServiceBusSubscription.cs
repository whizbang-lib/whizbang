// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Transports;

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// Azure Service Bus subscription implementation.
/// Controls a ServiceBusProcessor lifecycle and supports pause/resume operations.
/// </summary>
/// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_InitialState_IsActiveAsync</tests>
/// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Pause_SetsIsActiveFalseAsync</tests>
/// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Resume_SetsIsActiveTrueAsync</tests>
/// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Dispose_UnsubscribesAsync</tests>
/// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_DisposeMultipleTimes_DoesNotThrowAsync</tests>
/// <remarks>
/// Initializes a new instance of AzureServiceBusSubscription.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Subscription lifecycle logging - infrequent pause/resume/dispose operations")]
public sealed class AzureServiceBusSubscription : ISubscription {
  private readonly ServiceBusProcessor? _processor;
  private ServiceBusSessionProcessor? _sessionProcessor;
  private readonly ILogger _logger;
  // Serializes the processor's stop, start and replacement (issue #2654), so a recycle never
  // starts a processor a pause has just stopped, and a dispose never misses one a recycle started.
  // Not disposed: a pause's stop that is still queued may reach it after Dispose, and a
  // SemaphoreSlim that never allocated a wait handle holds nothing to release.
  private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
  private bool _isDisposed;
  private SubscriptionDisconnectedEventArgs? _disconnection;

  /// <summary>
  /// Creates a subscription wrapping a standard (non-session) processor.
  /// </summary>
  public AzureServiceBusSubscription(ServiceBusProcessor processor, ILogger logger) {
    ArgumentNullException.ThrowIfNull(processor);
    _processor = processor;
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>
  /// Creates a subscription wrapping a session processor for FIFO ordering.
  /// </summary>
  public AzureServiceBusSubscription(ServiceBusSessionProcessor sessionProcessor, ILogger logger) {
    ArgumentNullException.ThrowIfNull(sessionProcessor);
    _sessionProcessor = sessionProcessor;
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  // Each constructor sets exactly one of the two processors, so when there is no standard processor
  // there is a session processor.
  private bool _isProcessing => _processor?.IsProcessing ?? _sessionProcessor!.IsProcessing;

  /// <inheritdoc />
  /// <remarks>
  /// <para>
  /// The SDK's processor heals transient failures itself (lost connections, a busy or timed-out namespace), so those
  /// are not disconnects. This event is raised, at most once, when the processor hits a failure it will not get past
  /// by retrying: the topic or subscription is not found or is disabled, the identity is not authorized, or the
  /// processor was disposed underneath this subscription. It is also raised when the receive-liveness watchdog finds
  /// that a waiting message is not received and no error says why. The caller replaces the subscription, which provisions a
  /// deleted entity again when provisioning is on.
  /// </para>
  /// <para>
  /// It is never raised while the subscription is paused, after it is disposed or after its transport is disposed:
  /// those stops are the application's own. A failure in the message handler, a settlement or a lock renewal is not a
  /// disconnect either; the processor goes on receiving.
  /// </para>
  /// </remarks>
  /// <docs>messaging/transports/transports#subscription-disconnects</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProcessorStopsReceivingTests.cs:ProcessorError_EntityGoneOrDisabled_ReportsAnUnexpectedDisconnectAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProcessorStopsReceivingTests.cs:ProcessorError_AFailureTheProcessorRecoversFrom_IsNotADisconnectAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProcessorStopsReceivingTests.cs:ProcessorError_AfterTheApplicationPausedTheSubscription_IsNotADisconnectAsync</tests>
  public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;

  /// <summary>True when a caller replaces this subscription on its disconnect, so reporting one is enough to recover it (#3331).</summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:StalledSubscription_WithADisconnectListener_IsTheOnlyOneReportedAsync</tests>
  internal bool HasDisconnectListener => OnDisconnected is not null;

  /// <summary>
  /// Records and raises the subscription's unexpected disconnect. Called by the transport's processor error handler
  /// for a failure the processor will not recover from on its own.
  /// </summary>
  /// <remarks>
  /// Only the first call records and raises: the processor reports every failed receive, but one lost subscription is
  /// replaced once. A call after the subscription is disposed does nothing.
  /// </remarks>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusSubscriptionTests.cs:RaiseDisconnected_Twice_NotifiesTheSubscriberOnceAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProcessorStopsReceivingTests.cs:ProcessorError_RepeatedTerminalErrors_ReportOneDisconnectAsync</tests>
  internal void RaiseDisconnected(string reason, Exception? exception) {
    if (_isDisposed) {
      return;
    }

    // Recorded before it is raised, so a handler attached after the disconnect still finds it (#1831).
    var disconnection = new SubscriptionDisconnectedEventArgs {
      Reason = reason,
      Exception = exception,
      IsApplicationInitiated = false
    };
    if (Interlocked.CompareExchange(ref _disconnection, disconnection, null) is not null) {
      return;
    }

    _logger.LogWarning(
      "Azure Service Bus subscription disconnected: {Reason}",
      reason
    );
    OnDisconnected?.Invoke(this, disconnection);
  }

  // 1 while the transport holds this subscription's processor back because its entity is unavailable (#3118).
  private int _entityRetry;

  /// <summary>
  /// Claims the one retry that holds this subscription's processor back while its topic or subscription is unavailable
  /// (#3118). False when a retry already holds it: the report is another receive slot's report of the same failure.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_ManyFailedReceives_IsReportedOnceNamingTheEntityAsync</tests>
  internal bool TryClaimEntityRetry() => Interlocked.CompareExchange(ref _entityRetry, 1, 0) == 0;

  /// <summary>Releases the retry claimed by <see cref="TryClaimEntityRetry"/>, however the retry ended.</summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusUnavailableEntityBackoffTests.cs:UnavailableEntity_StillMissing_IsRestartedAfterABackoffThatDoublesUpToItsCapAsync</tests>
  internal void ReleaseEntityRetry() => Volatile.Write(ref _entityRetry, 0);

  /// <summary>
  /// True while a retry holds this subscription's processor back: the adaptive acceptor recycle waits for it, since a
  /// fresh processor would spin on the entity the retry is holding back from.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorOrphanedReceiverTests.cs:Recycle_DuringAnUnavailableEntityRetry_WaitsForTheRetryToEndAsync</tests>
  internal bool IsEntityRetryPending => Volatile.Read(ref _entityRetry) == 1;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusSubscriptionTests.cs:Disconnection_AfterRaiseDisconnected_HoldsTheFirstRaisedDisconnectAsync</tests>
  public SubscriptionDisconnectedEventArgs? Disconnection => Volatile.Read(ref _disconnection);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_InitialState_IsActiveAsync</tests>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Pause_SetsIsActiveFalseAsync</tests>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Resume_SetsIsActiveTrueAsync</tests>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Dispose_UnsubscribesAsync</tests>
  public bool IsActive { get; private set; } = true;

  /// <inheritdoc />
  /// <remarks>
  /// Pausing stops the processor (#2406): a paused subscription takes no session and no message, so nothing is counted
  /// as a delivery and another instance takes the session at once. It used to keep the processor running and abandon
  /// each delivery it took, so a standing-down instance burned every message in a session it held toward the
  /// dead-letter limit. The stop is started, not awaited: the processor's stop waits for the handlers in flight, and a
  /// pause can be reached from one of them. A delivery that reaches the handler before the stop lands is handed back
  /// with the unsettled Warning.
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#paused-subscriptions</docs>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Pause_SetsIsActiveFalseAsync</tests>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_PauseWhenPaused_DoesNotThrowAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusPausedSubscriptionTests.cs:SessionBatch_PausedForAStandDown_StopsTakingCheckpointDeliveriesAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusPausedSubscriptionTests.cs:NonSessionBatch_Paused_StopsItsProcessorAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusPausedSubscriptionTests.cs:SessionBatch_PauseCannotStopTheProcessor_LogsAWarningAndStaysPausedAsync</tests>
  public Task PauseAsync() {
    if (!IsActive) {
      return Task.CompletedTask;
    }

    IsActive = false;
    Paused?.Invoke();
    _stopping = _stopReceivingAsync();
    _logger.LogInformation("Paused Service Bus subscription: its processor stops taking sessions and messages until it is resumed");
    return Task.CompletedTask;
  }

  /// <summary>The receive slots this subscription has in use, or null when it always has room for a message (#3462).</summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs:SessionSubscription_EverySlotHeld_CountsTheStallFromTheSlotThatFreesAsync</tests>
  internal ReceiveSlotTracker? Slots { get; init; }

  /// <summary>Called when the subscription is paused: the transport takes it off the receive-liveness watch (#2406).</summary>
  internal Action? Paused { get; set; }

  /// <summary>Called when the subscription is resumed: the transport watches it again from a fresh window (#2406).</summary>
  internal Action? Resumed { get; set; }

  // The processor's stop in progress, started by the last pause; a resume waits for it before starting the processor.
  private Task _stopping = Task.CompletedTask;

  private async Task _stopReceivingAsync() {
    await _lifecycleGate.WaitAsync().ConfigureAwait(false);
    try {
      await (_processor?.StopProcessingAsync() ?? _sessionProcessor!.StopProcessingAsync()).ConfigureAwait(false);
    } catch (Exception ex) {
      _logger.LogWarning(ex,
        "Paused Service Bus subscription could not stop its processor; it keeps receiving while paused, and each delivery "
        + "it takes is handed back to the broker unsettled");
    } finally {
      _lifecycleGate.Release();
    }
  }

  /// <summary>
  /// Replaces the session processor with <paramref name="next"/>, which the caller has created and
  /// wired, and closes the one it replaces. The SDK releases the receivers a concurrency decrease
  /// orphaned only when the processor closes, so this is how the transport bounds them (issue #2654).
  /// </summary>
  /// <remarks>
  /// <paramref name="next"/> is started before it takes over, so a start that fails leaves the
  /// current processor in place. Nothing is replaced, and false is returned, when the subscription
  /// is paused or disposed, or wraps a standard processor; the caller then disposes
  /// <paramref name="next"/>. A close of the replaced processor that fails is logged: the
  /// replacement already holds the subscription.
  /// </remarks>
  /// <param name="next">The replacement processor, wired and not yet started.</param>
  /// <returns>True when <paramref name="next"/> now holds the subscription.</returns>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusSubscriptionTests.cs:ReplaceSessionProcessor_WhileActive_StartsTheNextAndClosesThePreviousAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusSubscriptionTests.cs:ReplaceSessionProcessor_WhilePaused_ReplacesNothingAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusSubscriptionTests.cs:ReplaceSessionProcessor_OnAStandardProcessor_ReplacesNothingAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusSubscriptionTests.cs:ReplaceSessionProcessor_PreviousFailsToClose_KeepsTheReplacementAndLogsAsync</tests>
  internal async Task<bool> ReplaceSessionProcessorAsync(ServiceBusSessionProcessor next) {
    ServiceBusSessionProcessor previous;
    await _lifecycleGate.WaitAsync().ConfigureAwait(false);
    try {
      if (_isDisposed || !IsActive || _sessionProcessor is null) {
        return false;
      }
      await next.StartProcessingAsync().ConfigureAwait(false);
      previous = _sessionProcessor;
      Volatile.Write(ref _sessionProcessor, next);
    } finally {
      _lifecycleGate.Release();
    }

    try {
      await previous.DisposeAsync().ConfigureAwait(false);
    } catch (Exception ex) {
      _logger.LogWarning(ex,
        "Replaced Service Bus session processor failed to close; its replacement holds the subscription, and the receivers "
        + "the replaced processor held stay allocated until it is collected");
    }
    return true;
  }

  /// <inheritdoc />
  /// <remarks>Resuming starts the processor the pause stopped, once that stop has finished.</remarks>
  /// <docs>messaging/transports/azure-service-bus#paused-subscriptions</docs>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Resume_SetsIsActiveTrueAsync</tests>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_ResumeWhenActive_DoesNotThrowAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusPausedSubscriptionTests.cs:SessionBatch_ResumedAfterAPause_StartsItsProcessorAndHandlesDeliveriesAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusPausedSubscriptionTests.cs:NonSessionBatch_ResumedAfterAPause_StartsItsProcessorAsync</tests>
  public async Task ResumeAsync() {
    if (IsActive) {
      return;
    }

    await _stopping.ConfigureAwait(false);
    IsActive = true;
    Resumed?.Invoke();
    await _lifecycleGate.WaitAsync().ConfigureAwait(false);
    try {
      await (_processor?.StartProcessingAsync() ?? _sessionProcessor!.StartProcessingAsync()).ConfigureAwait(false);
    } finally {
      _lifecycleGate.Release();
    }
    _logger.LogInformation("Resumed Service Bus subscription: its processor takes sessions and messages again");
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_Dispose_UnsubscribesAsync</tests>
  /// <tests>tests/Whizbang.Transports.Tests/ISubscriptionTests.cs:ISubscription_DisposeMultipleTimes_DoesNotThrowAsync</tests>
  public void Dispose() {
    if (_isDisposed) {
      return;
    }

    _isDisposed = true;
    IsActive = false;

    // A recycle in progress finishes first, so the processor disposed here is the one that holds the subscription.
    _lifecycleGate.Wait();
    try {
      // Stop processing and dispose
      if (_isProcessing) {
        if (_processor is not null) {
          _processor.StopProcessingAsync().GetAwaiter().GetResult();
        } else {
          _sessionProcessor!.StopProcessingAsync().GetAwaiter().GetResult();
        }
      }

      if (_processor is not null) {
        _processor.DisposeAsync().AsTask().GetAwaiter().GetResult();
      } else {
        _sessionProcessor!.DisposeAsync().AsTask().GetAwaiter().GetResult();
      }
    } finally {
      _lifecycleGate.Release();
    }

    _logger.LogInformation("Disposed Service Bus subscription");

    GC.SuppressFinalize(this);
  }
}
