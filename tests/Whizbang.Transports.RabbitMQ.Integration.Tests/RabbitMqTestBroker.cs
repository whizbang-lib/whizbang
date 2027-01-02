// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Whizbang.Core.Observability;
using Whizbang.Core.Resilience;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// How these tests reach the shared broker the way a service does (#3401): a connection is made through the transport's
/// own connection retry, and a subscription whose broker operation timed out is made again with the backoff the
/// consumer worker uses. A broker briefly slow to accept a connection or to answer a declare, as a loaded machine makes
/// it, is ridden out; a test's own limit then catches only a broker that never answers. Every failed attempt is written
/// to the test's output, so a test that does reach its limit says what the broker last answered.
/// </summary>
internal static class RabbitMqTestBroker {
  /// <summary>
  /// The longest a test waits for a message the broker delivers: a hang guard, not a deadline. A loaded machine can make a
  /// delivery take seconds; only a delivery that never comes reaches this, so the wait's outcome is decided by the
  /// delivery signal and never by how fast the machine is.
  /// </summary>
  internal const int DELIVERY_HANG_GUARD_MILLISECONDS = 120_000;

  /// <summary>
  /// The test limit of a test that waits on a delivery: above <see cref="DELIVERY_HANG_GUARD_MILLISECONDS"/>, so a delivery
  /// that never comes fails with the wait's own message rather than the test's limit.
  /// </summary>
  internal const int TEST_HANG_GUARD_MILLISECONDS = DELIVERY_HANG_GUARD_MILLISECONDS + 60_000;

  /// <summary><see cref="DELIVERY_HANG_GUARD_MILLISECONDS"/> as a span, for the waits that take one.</summary>
  internal static TimeSpan DeliveryHangGuard { get; } = TimeSpan.FromMilliseconds(DELIVERY_HANG_GUARD_MILLISECONDS);

  /// <summary>
  /// A connection to <paramref name="connectionString"/> (a virtual host of the shared broker), retried as
  /// <see cref="RabbitMQConnectionRetry"/> retries it.
  /// </summary>
  public static Task<IConnection> ConnectAsync(string connectionString, CancellationToken cancellationToken = default) =>
    ConnectAsync(new ConnectionFactory { Uri = new Uri(connectionString) }, new RabbitMQOptions(), Console.WriteLine, cancellationToken);

  /// <summary>
  /// A connection to <paramref name="uri"/> that the client never recovers, so a cut connection stays cut; retried the
  /// same way while it is being made.
  /// </summary>
  public static Task<IConnection> ConnectWithoutRecoveryAsync(Uri uri, CancellationToken cancellationToken = default) =>
    ConnectAsync(new ConnectionFactory { Uri = uri, AutomaticRecoveryEnabled = false }, new RabbitMQOptions(), Console.WriteLine,
      cancellationToken);

  /// <summary>A connection made through <paramref name="factory"/>, retried under <paramref name="options"/>.</summary>
  internal static Task<IConnection> ConnectAsync(
      IConnectionFactory factory, RabbitMQOptions options, Action<string> report, CancellationToken cancellationToken) =>
    new RabbitMQConnectionRetry(options, new ReportingLogger(report)).CreateConnectionWithRetryAsync(factory, cancellationToken);

  /// <summary>
  /// Subscribes through <paramref name="transport"/>, making the subscription again when the broker did not answer one
  /// of its operations in time, as the consumer worker does.
  /// </summary>
  public static Task<ISubscription> SubscribeRetryingTimeoutsAsync(
      [System.Diagnostics.CodeAnalysis.NotNull] this RabbitMQTransport transport,
      Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
      TransportDestination destination,
      CancellationToken cancellationToken = default) =>
    SubscribeRetryingTimeoutsAsync(ct => transport.SubscribeAsync(handler, destination, ct), new SubscriptionResilienceOptions(),
      Console.WriteLine, cancellationToken);

  /// <summary>
  /// Subscribes a batch handler through <paramref name="transport"/>, making the subscription again when the broker did
  /// not answer one of its operations in time, as the consumer worker does.
  /// </summary>
  public static Task<ISubscription> SubscribeBatchRetryingTimeoutsAsync(
      [System.Diagnostics.CodeAnalysis.NotNull] this RabbitMQTransport transport,
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination,
      TransportBatchOptions batchOptions,
      CancellationToken cancellationToken = default) =>
    SubscribeRetryingTimeoutsAsync(ct => transport.SubscribeBatchAsync(batchHandler, destination, batchOptions, ct),
      new SubscriptionResilienceOptions(), Console.WriteLine, cancellationToken);

  /// <summary>
  /// Runs <paramref name="subscribe"/> until it returns, waiting between attempts as <paramref name="options"/> sets.
  /// Only the transport's timeout is retried: any other failure is the test's answer.
  /// </summary>
  internal static async Task<ISubscription> SubscribeRetryingTimeoutsAsync(
      Func<CancellationToken, Task<ISubscription>> subscribe, SubscriptionResilienceOptions options, Action<string> report,
      CancellationToken cancellationToken) {
    var delay = options.InitialRetryDelay;
    var attempt = 0;
    while (true) {
      attempt++;
      try {
        return await subscribe(cancellationToken);
      } catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException) {
        // The transport's timeout: the broker did not answer a declare or a bind in time. A canceled test stops here.
        report($"[RabbitMqTestBroker] Subscribe attempt {attempt} failed, retrying in {delay.TotalMilliseconds}ms: {ex.Message}");
        await Task.Delay(delay, cancellationToken); // review-checks:allow the consumer worker's own backoff between subscribe attempts
        delay = SubscriptionRetryHelper.CalculateNextDelay(delay, options);
      }
    }
  }

  /// <summary>Writes what the connection retry logs, with the failure it retried, to <c>report</c>.</summary>
  private sealed class ReportingLogger(Action<string> report) : ILogger {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (IsEnabled(logLevel)) {
        report($"[RabbitMqTestBroker] {formatter(state, exception)}{(exception is null ? "" : $": {exception.Message}")}");
      }
    }
  }
}
