// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Observability;
using Whizbang.Core.Resilience;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Resilience;

/// <summary>
/// Coverage for two of <see cref="SubscriptionRetryHelper"/>'s failure edges: a subscribe attempt
/// that fails with cancellation rather than a transient fault, and a reconnection attempt that
/// fails before it can even retry. A retry helper's real job is deciding what is worth
/// retrying — retrying a permanent (or shutdown-driven) failure loops forever, and giving up on a
/// transient one turns a blip into an outage — so both tests are about that classification, not
/// the retrying mechanics themselves.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Resilience/SubscriptionRetryHelper.cs</code-under-test>
public class SubscriptionRetryHelperCoverageTests {

  private static Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> _noOpHandler() =>
    (_, _) => Task.CompletedTask;

  // If a subscribe attempt that fails because the caller is shutting down were treated like any
  // other transient fault, shutdown would sit in a retry backoff trying to re-subscribe to a
  // transport that is going away, instead of unwinding immediately.
  [Test]
  public async Task SubscribeWithRetryAsync_TransportThrowsOperationCanceled_PropagatesWithoutRetryingAsync() {
    using var stopping = new CancellationTokenSource();
    var transport = new ThrowingTransport(new OperationCanceledException("simulated shutdown"), stopping.Cancel);
    var destination = new TransportDestination("coverage-topic");
    var state = new SubscriptionState(destination);
    var options = new SubscriptionResilienceOptions {
      InitialRetryAttempts = 5,
      InitialRetryDelay = TimeSpan.FromMilliseconds(1),
      RetryIndefinitely = false
    };

    await Assert.That(() => SubscriptionRetryHelper.SubscribeWithRetryAsync(
        transport, destination, _noOpHandler(), new TransportBatchOptions(), state, options,
        NullLogger.Instance, stopping.Token))
      .Throws<OperationCanceledException>()
      .Because("cancellation must propagate immediately out of the catch that rethrows it, not fall into the retry catch below it");

    await Assert.That(transport.SubscribeCallCount).IsEqualTo(1)
      .Because("a canceled attempt must not be retried — exactly one call means the catch rethrew instead of looping back to subscribe again");
  }

  /// <summary>
  /// #3445: a subscribe that ends canceled while nobody is stopping (an attempt the transport gave up on) is a failed
  /// attempt. Taken for the stop, it ended the retries, and after a disconnect the subscription was never made again.
  /// </summary>
  [Test]
  public async Task SubscribeWithRetryAsync_TransportCancelsWithoutAStop_TriesAgainAsync() {
    var transport = new ThrowingTransport(new OperationCanceledException("the attempt was given up on"));
    var state = new SubscriptionState(new TransportDestination("coverage-topic"));
    var options = new SubscriptionResilienceOptions {
      InitialRetryAttempts = 3,
      InitialRetryDelay = TimeSpan.FromMilliseconds(1),
      RetryIndefinitely = false
    };

    await SubscriptionRetryHelper.SubscribeWithRetryAsync(
      transport, state.Destination, _noOpHandler(), new TransportBatchOptions(), state, options, NullLogger.Instance, CancellationToken.None);

    await Assert.That(transport.SubscribeCallCount).IsEqualTo(3);
    await Assert.That(state.Status).IsEqualTo(SubscriptionStatus.Failed).Because("its attempts ran out, as any failure's would");
  }

  // If a reconnection attempt's own failure were swallowed instead of logged, an operator watching
  // this consumer would see it go quiet after a disconnect with no record that the automatic
  // reconnection itself blew up — this is the one place that failure is otherwise visible at all.
  [Test]
  public async Task SubscribeWithRetryAsync_ReconnectionAttemptFailsBeforeRetrying_LogsReconnectionFailedAsync() {
    var transport = new DisconnectableTransport();
    var destination = new TransportDestination("coverage-topic", "coverage-routing");
    var state = new SubscriptionState(destination);
    var logger = new SignalingLogger();
    // An invalid negative delay (anything but Timeout.InfiniteTimeSpan) makes the reconnection's
    // own Task.Delay throw ArgumentOutOfRangeException before it ever calls SubscribeBatchAsync
    // again — a deterministic way to reach the reconnection's own the generic exception handler without racing
    // a real clock or a flaky transport.
    var options = new SubscriptionResilienceOptions {
      InitialRetryDelay = TimeSpan.FromMilliseconds(-5)
    };

    await SubscriptionRetryHelper.SubscribeWithRetryAsync(
      transport, destination, _noOpHandler(), new TransportBatchOptions(), state, options,
      logger, CancellationToken.None);

    var subscription = (DisconnectableSubscription)state.Subscription!;
    subscription.TriggerDisconnect(applicationInitiated: false);

    await logger.ErrorLogged.WaitAsync(TimeSpan.FromSeconds(10));

    var (_, Message) = logger.Entries.Single(e => e.Level == LogLevel.Error);
    await Assert.That(Message).Contains(destination.Address);
  }

  private sealed class ThrowingTransport(Exception exceptionToThrow, Action? onSubscribe = null) : ITransport {
    public int SubscribeCallCount { get; private set; }
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(
        IMessageEnvelope envelope,
        TransportDestination destination,
        string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ISubscription> SubscribeBatchAsync(
        Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination,
        TransportBatchOptions batchOptions,
        CancellationToken cancellationToken = default) {
      SubscribeCallCount++;
      onSubscribe?.Invoke();
      throw exceptionToThrow;
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
        IMessageEnvelope requestEnvelope,
        TransportDestination destination,
        CancellationToken cancellationToken = default)
        where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();
  }

  private sealed class DisconnectableTransport : ITransport {
    public int SubscribeCallCount { get; private set; }
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(
        IMessageEnvelope envelope,
        TransportDestination destination,
        string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ISubscription> SubscribeBatchAsync(
        Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination,
        TransportBatchOptions batchOptions,
        CancellationToken cancellationToken = default) {
      SubscribeCallCount++;
      return Task.FromResult<ISubscription>(new DisconnectableSubscription());
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
        IMessageEnvelope requestEnvelope,
        TransportDestination destination,
        CancellationToken cancellationToken = default)
        where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();
  }

  private sealed class DisconnectableSubscription : ISubscription {
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
    public bool IsActive { get; private set; } = true;
    public Task PauseAsync() { IsActive = false; return Task.CompletedTask; }
    public Task ResumeAsync() { IsActive = true; return Task.CompletedTask; }
    public void Dispose() => IsActive = false;

    public void TriggerDisconnect(bool applicationInitiated) =>
      OnDisconnected?.Invoke(this, new SubscriptionDisconnectedEventArgs {
        Reason = "coverage-triggered disconnect",
        IsApplicationInitiated = applicationInitiated
      });
  }

  // Signals on the first Error-level log rather than any log call: the initial successful
  // subscribe already logs at Debug, and that must not be mistaken for the reconnection failure
  // this test is waiting on.
  private sealed class SignalingLogger : ILogger {
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public Task ErrorLogged => _tcs.Task;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) {
      Entries.Add((logLevel, formatter(state, exception)));
      if (logLevel == LogLevel.Error) {
        _tcs.TrySetResult();
      }
    }
  }
}
