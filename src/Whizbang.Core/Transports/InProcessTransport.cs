// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Transports;

/// <summary>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Capabilities_ReturnsExpectedFlagsAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithNoSubscribers_CompletesSuccessfullyAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithSingleSubscriber_InvokesHandlerAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithMultipleSubscribers_InvokesAllHandlersAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithCanceledToken_ThrowsOperationCanceledExceptionAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_ToDifferentTopics_OnlyInvokesMatchingSubscribersAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_InVariousStates_BehavesCorrectlyAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_PauseAsync_SetsIsActiveToFalseAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_ResumeAsync_SetsIsActiveToTrueAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_Dispose_RemovesHandlerFromTransportAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_DisposeMultipleTimes_IsIdempotentAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithResponder_ReturnsResponseEnvelopeAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithCanceledToken_ThrowsOperationCanceledExceptionAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithTimeout_ThrowsTimeoutExceptionAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_ConcurrentPublishes_AllHandlersInvokedAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SubscribeAndDispose_Concurrent_ThreadSafeAsync</tests>
/// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithCancellationDuringPublish_ExecutesFinallyBlockAsync</tests>
/// In-process transport implementation for local message passing.
/// Messages are delivered synchronously within the same process.
/// Useful for testing and single-process scenarios.
/// </summary>
public class InProcessTransport : ITransport {
  private readonly ConcurrentDictionary<string, List<(TransportBatchCollector<TransportMessage> collector, InProcessSubscription subscription)>> _batchSubscriptions = new();
  private readonly TimeProvider _timeProvider;
  private readonly Microsoft.Extensions.Logging.ILogger<InProcessTransport> _logger;
  private readonly TransportMetrics? _metrics;
  private bool _isInitialized;

  /// <summary>Creates an in-process transport whose batch subscriptions run on the system clock.</summary>
  /// <docs>messaging/transports/transports</docs>
  /// <tests>tests/Whizbang.Transports.Component.Tests/SubscribeBatchTests.cs:SubscribeBatchAsync_ReturnsActiveSubscriptionAsync</tests>
  public InProcessTransport() : this(TimeProvider.System) {
  }

  /// <summary>
  /// Creates an in-process transport whose batch subscriptions run their sliding window and hard max on
  /// <paramref name="timeProvider"/>, so a test can close a batch window by moving a fake clock.
  /// </summary>
  /// <param name="timeProvider">The clock every batch subscription's collector runs on.</param>
  /// <docs>messaging/transports/transports</docs>
  /// <tests>tests/Whizbang.Transports.Component.Tests/SubscribeBatchTests.cs:SubscribeBatchAsync_SlideWindowFlushesPartialBatchAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/SubscribeBatchTests.cs:SubscribeBatchAsync_BatchHandlerError_DoesNotLoseMessagesAsync</tests>
  public InProcessTransport(TimeProvider timeProvider) : this(timeProvider, logger: null, metrics: null) {
  }

  /// <summary>
  /// Creates an in-process transport whose batch subscriptions report a failed flush: a subscription whose handler
  /// throws keeps its batch and retries it with a bounded exponential backoff, logging each distinct failure (its
  /// exception type, SQLSTATE and message) to <paramref name="logger"/> and counting it on <paramref name="metrics"/>.
  /// </summary>
  /// <param name="timeProvider">The clock every batch subscription's collector runs on.</param>
  /// <param name="logger">Where a failed batch flush is reported. Null reports nothing, though the retry still backs off.</param>
  /// <param name="metrics">Where a failed batch flush is counted. Null counts nothing.</param>
  /// <docs>messaging/transports/transport-consumer#failed-flushes-back-off</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorFailureTests.cs:InProcessTransport_HandlerThatKeepsFailing_IsLoggedAndBacksOffAsync</tests>
  public InProcessTransport(
      TimeProvider timeProvider,
      Microsoft.Extensions.Logging.ILogger<InProcessTransport>? logger,
      TransportMetrics? metrics) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    _timeProvider = timeProvider;
    _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<InProcessTransport>.Instance;
    _metrics = metrics;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithSingleSubscriber_InvokesHandlerAsync</tests>
  public bool IsInitialized => _isInitialized;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithSingleSubscriber_InvokesHandlerAsync</tests>
  public Task InitializeAsync(CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();

    // In-process transport is always ready immediately
    // Idempotent - safe to call multiple times
    _isInitialized = true;
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Capabilities_ReturnsExpectedFlagsAsync</tests>
  public TransportCapabilities Capabilities =>
    TransportCapabilities.RequestResponse |
    TransportCapabilities.PublishSubscribe |
    TransportCapabilities.Ordered |
    TransportCapabilities.Reliable;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Component.Tests/ITransportTests.cs:ITransport_MaxMessageSizeBytes_InProcessTransport_ReturnsNullAsync</tests>
  public long? MaxMessageSizeBytes => null;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithNoSubscribers_CompletesSuccessfullyAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithSingleSubscriber_InvokesHandlerAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithMultipleSubscribers_InvokesAllHandlersAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_WithCanceledToken_ThrowsOperationCanceledExceptionAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_ToDifferentTopics_OnlyInvokesMatchingSubscribersAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:PublishAsync_ConcurrentPublishes_AllHandlersInvokedAsync</tests>
  public async Task PublishAsync(
    IMessageEnvelope envelope,
    TransportDestination destination,
    string? envelopeType = null,
    ReadOnlyMemory<byte>? preSerializedBytes = null,
    CancellationToken cancellationToken = default
  ) {
    cancellationToken.ThrowIfCancellationRequested();

    // preSerializedBytes is ignored intentionally — InProcessTransport
    // hands the live CLR envelope reference to subscribers without
    // serialization. The hint is only meaningful for wire transports.
    _ = preSerializedBytes;

    if (_batchSubscriptions.TryGetValue(destination.Address, out var batchHandlers)) {
      foreach (var (collector, subscription) in batchHandlers.ToArray()) {
        // Only enqueue if subscription is active
        if (subscription.IsActive) {
          collector.Enqueue(new TransportMessage(envelope, envelopeType));
        }
      }
    }
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Component.Tests/SubscribeBatchTests.cs</tests>
  /// <docs>messaging/transports/transports#batch-subscribe</docs>
  public Task<ISubscription> SubscribeBatchAsync(
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination,
    TransportBatchOptions batchOptions,
    CancellationToken cancellationToken = default
  ) {
    cancellationToken.ThrowIfCancellationRequested();

    var collector = new TransportBatchCollector<TransportMessage>(
      batchOptions,
      batch => batchHandler(batch, CancellationToken.None),
      _timeProvider,
      _logger,
      _metrics
    );

    InProcessSubscription? subscription = null;
    subscription = new InProcessSubscription(
      onDispose: () => {
        if (_batchSubscriptions.TryGetValue(destination.Address, out var handlers)) {
          lock (handlers) {
            handlers.RemoveAll(sh => sh.subscription == subscription);
          }
        }
        collector.DisposeAsync().AsTask().GetAwaiter().GetResult();
      }
    );

    var handlers = _batchSubscriptions.GetOrAdd(destination.Address, _ => []);
    lock (handlers) {
      handlers.Add((collector, subscription));
    }

    return Task.FromResult<ISubscription>(subscription);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithResponder_ReturnsResponseEnvelopeAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithCanceledToken_ThrowsOperationCanceledExceptionAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithTimeout_ThrowsTimeoutExceptionAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SendAsync_WithCancellationDuringPublish_ExecutesFinallyBlockAsync</tests>
  public async Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
    IMessageEnvelope requestEnvelope,
    TransportDestination destination,
    CancellationToken cancellationToken = default
  ) where TRequest : notnull where TResponse : notnull {
    cancellationToken.ThrowIfCancellationRequested();

    // Create response destination based on request MessageId
    var responseDestination = new TransportDestination($"response-{requestEnvelope.MessageId.Value}");
    // The reply arrives inside the response subscription's flush; continuing asynchronously keeps the caller's work
    // (disposing that subscription included) off the flush's thread.
    var tcs = new TaskCompletionSource<IMessageEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);

    // Subscribe to response destination before publishing request (batch of 1, immediate flush)
    var responseSubscription = await SubscribeBatchAsync(
      batchHandler: (batch, _) => {
        if (batch.Count > 0) {
          tcs.TrySetResult(batch[0].Envelope);
        }
        return Task.CompletedTask;
      },
      destination: responseDestination,
      batchOptions: new TransportBatchOptions { BatchSize = 1, SlideMs = 100, MaxWaitMs = 1000 },
      cancellationToken: cancellationToken
    );

    try {
      // Publish the request
      await PublishAsync(requestEnvelope, destination, envelopeType: null, preSerializedBytes: null, cancellationToken);

      // Wait for response (with cancellation support)
      using (cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken))) {
        return await tcs.Task;
      }
    } finally {
      // DEFENSIVE: Always cleanup response subscription (success, exception, or cancellation)
      responseSubscription.Dispose();
    }
  }

  /// <summary>
  /// In-process subscription implementation.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_InVariousStates_BehavesCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_PauseAsync_SetsIsActiveToFalseAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_ResumeAsync_SetsIsActiveToTrueAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_Dispose_RemovesHandlerFromTransportAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_DisposeMultipleTimes_IsIdempotentAsync</tests>
  /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SubscribeAndDispose_Concurrent_ThreadSafeAsync</tests>
  private sealed class InProcessSubscription(Action onDispose) : ISubscription {
    private readonly Action _onDispose = onDispose;
    private bool _isDisposed;

    private EventHandler<SubscriptionDisconnectedEventArgs>? _onDisconnectedHandler;

    /// <inheritdoc />
    /// <remarks>
    /// In-process transport never disconnects unexpectedly, so this event is never raised.
    /// It exists only to satisfy the ISubscription interface. Handlers are tracked but never invoked.
    /// </remarks>
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected {
      add => _onDisconnectedHandler += value;
      remove => _onDisconnectedHandler -= value;
    }

    /// <summary>
    /// Gets whether this subscription is actively receiving messages.
    /// </summary>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_InVariousStates_BehavesCorrectlyAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_PauseAsync_SetsIsActiveToFalseAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_ResumeAsync_SetsIsActiveToTrueAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_Dispose_RemovesHandlerFromTransportAsync</tests>
    public bool IsActive { get; private set; } = true;

    /// <summary>
    /// Pauses the subscription, preventing message delivery.
    /// </summary>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_InVariousStates_BehavesCorrectlyAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_PauseAsync_SetsIsActiveToFalseAsync</tests>
    public Task PauseAsync() {
      IsActive = false;
      return Task.CompletedTask;
    }

    /// <summary>
    /// Resumes the subscription, allowing message delivery.
    /// </summary>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_InVariousStates_BehavesCorrectlyAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_ResumeAsync_SetsIsActiveToTrueAsync</tests>
    public Task ResumeAsync() {
      IsActive = true;
      return Task.CompletedTask;
    }

    /// <summary>
    /// Disposes the subscription and removes it from the transport.
    /// </summary>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_InVariousStates_BehavesCorrectlyAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_Dispose_RemovesHandlerFromTransportAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:Subscription_DisposeMultipleTimes_IsIdempotentAsync</tests>
    /// <tests>tests/Whizbang.Transports.Component.Tests/InProcessTransportTests.cs:SubscribeAndDispose_Concurrent_ThreadSafeAsync</tests>
    public void Dispose() {
      if (!_isDisposed) {
        IsActive = false;
        _onDispose();
        _isDisposed = true;
      }
    }
  }
}
