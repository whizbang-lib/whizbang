// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

#pragma warning disable CA1707 // Test method naming uses underscores by convention

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// A topic or subscription that does not exist, or is disabled, is retried with backoff and reported once (#3118). The
/// SDK's processor retries a failed receive for as long as it runs and calls the error handler on every attempt of every
/// receive slot, so an entity that is missing (provisioning off, as on the emulator) produced an Error line for each,
/// thousands a second before the SDK put a delay between attempts (7.20.2). The transport now stops that processor, restarts it after a delay that doubles from 2s up to
/// 60s, writes one Error naming the entity, and an Information line when it delivers again. A receive whose identity lost
/// its rights is held back the same way (#3147).
/// </summary>
/// <remarks>
/// Every wait is on an <see cref="ArmingClock"/>: a test waits for the retry delay to be armed, then advances past it,
/// and waits on the processor's own start and stop signals. Nothing sleeps or reads the real clock.
/// </remarks>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AzureServiceBusTransport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AzureServiceBusSubscription.cs</code-under-test>
[Timeout(20_000)]
public class AzureServiceBusUnavailableEntityBackoffTests {
  private const string TOPIC = "missing-topic";
  private const string SUBSCRIPTION = "missing-sub";
  private const string REPORTED = $"{TOPIC}/{SUBSCRIPTION} is unavailable";
  private const string STILL_UNAVAILABLE = $"{TOPIC}/{SUBSCRIPTION} is still unavailable";
  private const string DELIVERING_AGAIN = $"{TOPIC}/{SUBSCRIPTION} is delivering again";
  private const string PER_ATTEMPT = "Error in Service Bus processor";

  public enum SubscribePath {
    Message,
    MessageSession,
    Batch,
    BatchSession,
  }

  [Test]
  [Arguments(SubscribePath.Message, ServiceBusFailureReason.MessagingEntityNotFound)]
  [Arguments(SubscribePath.MessageSession, ServiceBusFailureReason.MessagingEntityNotFound)]
  [Arguments(SubscribePath.Batch, ServiceBusFailureReason.MessagingEntityNotFound)]
  [Arguments(SubscribePath.BatchSession, ServiceBusFailureReason.MessagingEntityNotFound)]
  [Arguments(SubscribePath.Batch, ServiceBusFailureReason.MessagingEntityDisabled)]
  [Arguments(SubscribePath.BatchSession, ServiceBusFailureReason.MessagingEntityDisabled)]
  public async Task UnavailableEntity_ManyFailedReceives_IsReportedOnceNamingTheEntityAsync(
      SubscribePath path, ServiceBusFailureReason reason, CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(path, cancellationToken);

    // A burst like the SDK's: every receive slot reports the same failure, attempt after attempt.
    for (var i = 0; i < 200; i++) {
      await harness.RaiseAsync(reason);
    }
    // The stop runs detached and comes before the delay is armed, so the armed delay is the signal that it landed.
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);

    await Assert.That(harness.Logger.Count(LogLevel.Error, PER_ATTEMPT)).IsEqualTo(0)
      .Because("an unavailable entity is not logged once per failed receive");
    await Assert.That(harness.Logger.Count(LogLevel.Error, REPORTED)).IsEqualTo(1)
      .Because("it is reported once, naming the topic and subscription");
    await Assert.That(harness.Logger.Contains(LogLevel.Error, reason.ToString())).IsTrue()
      .Because("the report says why the entity cannot receive");
    await Assert.That(harness.Logger.Count(LogLevel.Information, "provisioned again"))
      .IsEqualTo(reason == ServiceBusFailureReason.MessagingEntityNotFound ? 1 : 0)
      .Because("a missing entity is forgotten as provisioned once, by the first report, not on every failed receive");
    await Assert.That(harness.StopCount).IsEqualTo(1)
      .Because("the processor is stopped once, however many of its receive slots report the failure");
  }

  [Test]
  [Arguments(SubscribePath.Message)]
  [Arguments(SubscribePath.MessageSession)]
  [Arguments(SubscribePath.Batch)]
  [Arguments(SubscribePath.BatchSession)]
  public async Task UnavailableEntity_StillMissing_IsRestartedAfterABackoffThatDoublesUpToItsCapAsync(
      SubscribePath path, CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(path, cancellationToken);
    TimeSpan[] expected = [
      TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16),
      TimeSpan.FromSeconds(32), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)];

    foreach (var delay in expected) {
      var stopsBefore = harness.StopCount;
      await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
      await harness.Clock.WaitForArmedAsync(delay, cancellationToken);
      await Assert.That(harness.StopCount).IsEqualTo(stopsBefore + 1)
        .Because("the processor is stopped before the delay, so it makes no attempts while it waits");

      var startsBefore = harness.StartCount;
      harness.Clock.Advance(delay);
      await harness.Transport.EntityRetries.WaitAsync(cancellationToken);
      await Assert.That(harness.StartCount).IsEqualTo(startsBefore + 1)
        .Because("once the delay has passed the processor is started again, to find out whether the entity is back");
    }

    await Assert.That(harness.Logger.Count(LogLevel.Error, REPORTED)).IsEqualTo(1);
    await Assert.That(harness.Logger.Count(LogLevel.Debug, STILL_UNAVAILABLE)).IsEqualTo(expected.Length - 1)
      .Because("each later retry is a Debug line, not another Error");
  }

  [Test]
  public async Task UnavailableEntity_DeliversAgain_LogsItOnceAndAReturnIsReportedAfreshAsync(CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);
    harness.Clock.Advance(TimeSpan.FromSeconds(2));
    await harness.Transport.EntityRetries.WaitAsync(cancellationToken);

    await harness.DeliverAsync();
    await harness.DeliverAsync();

    await Assert.That(harness.Logger.Count(LogLevel.Information, DELIVERING_AGAIN)).IsEqualTo(1)
      .Because("the first delivery after the report clears it; later ones say nothing");

    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);

    await Assert.That(harness.Logger.Count(LogLevel.Error, REPORTED)).IsEqualTo(2)
      .Because("an entity that went missing again after it delivered is a new incident, reported again");
  }

  [Test]
  public async Task Delivery_OnAnotherEntityWhileOneIsUnavailable_KeepsTheReportAsync(CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    var healthy = await harness.Transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, new TransportDestination("healthy-topic", "healthy-sub"), new TransportBatchOptions(),
      cancellationToken);
    var healthyProcessor = harness.Client.LastProcessor!;
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound, harness.FirstProcessor);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);

    await healthyProcessor.RaiseMessageAsync(AsbTransportTestData.MessageArgs(
      AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()), new RecordingTransportReceiver()));

    await Assert.That(harness.Logger.Count(LogLevel.Information, "is delivering again")).IsEqualTo(0)
      .Because("a delivery on a healthy entity says nothing about the unavailable one");
    healthy.Dispose();
  }

  [Test]
  public async Task UnavailableEntity_SubscriptionPausedDuringTheBackoff_StaysStoppedAsync(CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);
    await harness.Subscription.PauseAsync();
    var ended = harness.Logger.NextAsync(LogLevel.Debug, "ended while the subscription is paused");
    var startsBefore = harness.StartCount;

    harness.Clock.Advance(TimeSpan.FromSeconds(2));
    await ended.WaitAsync(cancellationToken);

    await Assert.That(harness.StartCount).IsEqualTo(startsBefore)
      .Because("a paused subscription stays stopped until the application resumes it");
  }

  [Test]
  public async Task UnavailableEntity_TransportDisposedDuringTheBackoff_DoesNotRestartAsync(CancellationToken cancellationToken) {
    var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);
    var ended = harness.Logger.NextAsync(LogLevel.Debug, "ended by transport disposal");
    var startsBefore = harness.StartCount;

    await harness.DisposeAsync();
    await ended.WaitAsync(cancellationToken);

    await Assert.That(harness.StartCount).IsEqualTo(startsBefore)
      .Because("a disposed transport's processor is never restarted");
  }

  [Test]
  public async Task UnavailableEntity_RestartFails_LogsAWarningAndRetriesOnTheNextFailureAsync(CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    harness.FirstProcessor.StartProcessingException = new InvalidOperationException("restart refused");
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);
    var failed = harness.Logger.NextAsync(LogLevel.Warning, $"unavailable Service Bus entity {TOPIC}/{SUBSCRIPTION} failed");

    harness.Clock.Advance(TimeSpan.FromSeconds(2));
    await failed.WaitAsync(cancellationToken);
    await harness.Transport.EntityRetries.WaitAsync(cancellationToken);
    harness.FirstProcessor.StartProcessingException = null;
    var stopsBefore = harness.StopCount;
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(4), cancellationToken);

    await Assert.That(harness.StopCount).IsEqualTo(stopsBefore + 1)
      .Because("a failed restart releases the retry, so the next failure backs off again instead of being ignored");
  }

  [Test]
  public async Task UnavailableEntity_StopCanceledByTheProcessor_LogsAWarningAsync(CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    harness.FirstProcessor.StopProcessingException = new OperationCanceledException("stop canceled");
    var failed = harness.Logger.NextAsync(LogLevel.Warning, $"unavailable Service Bus entity {TOPIC}/{SUBSCRIPTION} failed");

    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await failed.WaitAsync(cancellationToken);

    await Assert.That(harness.Logger.Contains(LogLevel.Debug, "ended by transport disposal")).IsFalse()
      .Because("a cancellation the transport did not ask for is a failure, not a disposal");
  }

  [Test]
  public async Task UnavailableEntity_ASecondSubscriptionToIt_IsStoppedToo_WithoutASecondReportAsync(CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);

    // A caller that replaces the subscription while the first one waits out its delay.
    using var replacement = await harness.Transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, new TransportDestination(TOPIC, SUBSCRIPTION), new TransportBatchOptions(),
      cancellationToken);
    var replacementProcessor = harness.Client.LastProcessor!;
    await harness.RaiseAsync(ServiceBusFailureReason.MessagingEntityNotFound, replacementProcessor);
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(4), cancellationToken);

    await Assert.That(replacementProcessor.StopProcessingAsyncCallCount).IsEqualTo(1)
      .Because("each processor is held back on its own: the first one's retry must not leave the second spinning");
    await Assert.That(harness.Logger.Count(LogLevel.Error, REPORTED)).IsEqualTo(1)
      .Because("the entity is reported once, not once per subscription to it");
  }

  [Test]
  [Arguments(ServiceBusErrorSource.Complete, false)]
  [Arguments(ServiceBusErrorSource.Receive, true)]
  public async Task EntityNotFound_OnSettlementOrMarkedTransient_IsLoggedAndLeavesTheProcessorRunningAsync(
      ServiceBusErrorSource source, bool transient, CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);
    var error = new ServiceBusException(
      transient, "not found", TOPIC, ServiceBusFailureReason.MessagingEntityNotFound, innerException: null);

    await harness.FirstProcessor.RaiseErrorAsync(new ProcessErrorEventArgs(
      error, source, "unit-test.servicebus.windows.net", TOPIC, CancellationToken.None));

    await Assert.That(harness.Logger.Count(LogLevel.Error, PER_ATTEMPT)).IsEqualTo(1)
      .Because("a failure the processor gets past by itself keeps its ordinary Error line");
    await Assert.That(harness.StopCount).IsEqualTo(0);
  }

  [Test]
  [Arguments(SubscribePath.Message, ServiceBusErrorSource.Receive)]
  [Arguments(SubscribePath.MessageSession, ServiceBusErrorSource.AcceptSession)]
  [Arguments(SubscribePath.MessageSession, ServiceBusErrorSource.Receive)]
  [Arguments(SubscribePath.Batch, ServiceBusErrorSource.Receive)]
  [Arguments(SubscribePath.BatchSession, ServiceBusErrorSource.AcceptSession)]
  [Arguments(SubscribePath.BatchSession, ServiceBusErrorSource.Receive)]
  public async Task Unauthorized_ManyFailedReceives_IsReportedOnceNamingTheReasonAsync(
      SubscribePath path, ServiceBusErrorSource source, CancellationToken cancellationToken) {
    // Nobody listens for the disconnect here, as a direct subscriber does not: the transport alone must hold it back.
    await using var harness = await Harness.SubscribeAsync(path, cancellationToken);

    for (var i = 0; i < 200; i++) {
      await harness.RaiseAsync(_unauthorized(), source);
    }

    await Assert.That(harness.Logger.Count(LogLevel.Error, PER_ATTEMPT)).IsEqualTo(0)
      .Because("a receive that lost its rights is not logged once per attempt (#3147)");
    await Assert.That(harness.Logger.Count(LogLevel.Error, $"{REPORTED} (Unauthorized)")).IsEqualTo(1)
      .Because("it is reported once, naming the topic, the subscription and the reason");
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);
    await Assert.That(harness.StopCount).IsEqualTo(1);
    await Assert.That(harness.Logger.Count(LogLevel.Information, "provisioned again")).IsEqualTo(0)
      .Because("the entity still exists, so what the transport provisioned stands");
  }

  [Test]
  [Arguments(SubscribePath.Message)]
  [Arguments(SubscribePath.MessageSession)]
  [Arguments(SubscribePath.Batch)]
  [Arguments(SubscribePath.BatchSession)]
  public async Task Unauthorized_RightsReturn_TheProcessorIsRestartedAndDeliversAgainAsync(
      SubscribePath path, CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(path, cancellationToken);
    foreach (var delay in new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }) {
      var startsBefore = harness.StartCount;
      await harness.RaiseAsync(_unauthorized());
      await harness.Clock.WaitForArmedAsync(delay, cancellationToken);
      harness.Clock.Advance(delay);
      await harness.Transport.EntityRetries.WaitAsync(cancellationToken);
      await Assert.That(harness.StartCount).IsEqualTo(startsBefore + 1)
        .Because("the processor is started again after each delay, to find out whether the rights are back");
    }

    // The rights are back: the restarted processor delivers.
    await harness.DeliverAsync();
    await harness.Handled.WaitAsync(cancellationToken);

    await Assert.That(harness.Logger.Count(LogLevel.Information, DELIVERING_AGAIN)).IsEqualTo(1);

    // Lost again later: a new incident, reported again and backed off from the start.
    await harness.RaiseAsync(_unauthorized());
    await harness.Clock.WaitForArmedAsync(TimeSpan.FromSeconds(2), cancellationToken);
    await Assert.That(harness.Logger.Count(LogLevel.Error, REPORTED)).IsEqualTo(2);
  }

  [Test]
  public async Task Unauthorized_OnSettlement_IsLoggedAndLeavesTheProcessorRunningAsync(CancellationToken cancellationToken) {
    await using var harness = await Harness.SubscribeAsync(SubscribePath.Batch, cancellationToken);

    await harness.RaiseAsync(_unauthorized(), ServiceBusErrorSource.Complete);

    await Assert.That(harness.Logger.Count(LogLevel.Error, PER_ATTEMPT)).IsEqualTo(1)
      .Because("a failed settlement concerns one message; the processor keeps receiving");
    await Assert.That(harness.StopCount).IsEqualTo(0);
  }

  private static UnauthorizedAccessException _unauthorized() => new("the identity lost its Listen right");

  // ========================================
  // Harness
  // ========================================

  private sealed class Harness : IAsyncDisposable {
    private readonly SubscribePath _path;
    private bool _disposed;

    private Harness(SubscribePath path, AzureServiceBusTransport transport, RaisableServiceBusClient client,
        ArmingClock clock, RecordingTransportLogger logger) {
      _path = path;
      Transport = transport;
      Client = client;
      Clock = clock;
      Logger = logger;
    }

    public AzureServiceBusTransport Transport { get; }
    public RaisableServiceBusClient Client { get; }
    public ArmingClock Clock { get; }
    public RecordingTransportLogger Logger { get; }
    public ISubscription Subscription { get; private set; } = null!;
    public RaisableProcessor FirstProcessor { get; private set; } = null!;
    private RaisableSessionProcessor? _sessionProcessor;
    private readonly TaskCompletionSource _handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the subscriber's handler has been given a message.</summary>
    public Task Handled => _handled.Task;

    private bool _sessions => _path is SubscribePath.MessageSession or SubscribePath.BatchSession;

    public int StopCount => _sessions ? _sessionProcessor!.StopProcessingAsyncCallCount : FirstProcessor.StopProcessingAsyncCallCount;
    public int StartCount => _sessions ? _sessionProcessor!.StartProcessingAsyncCallCount : FirstProcessor.StartProcessingAsyncCallCount;

    public static async Task<Harness> SubscribeAsync(SubscribePath path, CancellationToken cancellationToken) {
      var client = new RaisableServiceBusClient();
      var clock = new ArmingClock();
      var logger = new RecordingTransportLogger();
      var sessions = path is SubscribePath.MessageSession or SubscribePath.BatchSession;
      var transport = new AzureServiceBusTransport(
        client,
        AsbTransportTestData.CombinedOptions,
        new AzureServiceBusOptions {
          AutoProvisionInfrastructure = false,
          EnableSessions = sessions,
          EnableAdaptiveAcceptors = false,
          EnableReceiveLivenessWatchdog = false,
        },
        logger,
        adminClient: null,
        timeProvider: clock);
      var harness = new Harness(path, transport, client, clock, logger);
      var destination = new TransportDestination(TOPIC, SUBSCRIPTION);
      harness.Subscription = path is SubscribePath.Message or SubscribePath.MessageSession
        ? await transport.SubscribeAsync((_, _, _) => {
          harness._handled.TrySetResult();
          return Task.CompletedTask;
        }, destination, cancellationToken)
        : await transport.SubscribeBatchAsync((_, _) => {
          harness._handled.TrySetResult();
          return Task.CompletedTask;
        }, destination, new TransportBatchOptions { BatchSize = 1 }, cancellationToken);
      if (sessions) {
        harness._sessionProcessor = client.LastSessionProcessor!;
      } else {
        harness.FirstProcessor = client.LastProcessor!;
      }
      return harness;
    }

    public Task RaiseAsync(ServiceBusFailureReason reason, RaisableProcessor? processor = null) =>
      RaiseAsync(new ServiceBusException("the entity cannot receive", reason), processor: processor);

    public Task RaiseAsync(Exception error, ServiceBusErrorSource? source = null, RaisableProcessor? processor = null) {
      var args = new ProcessErrorEventArgs(
        error, source ?? (_sessions ? ServiceBusErrorSource.AcceptSession : ServiceBusErrorSource.Receive),
        "unit-test.servicebus.windows.net", $"{TOPIC}/Subscriptions/{SUBSCRIPTION}", CancellationToken.None);
      return _sessions ? _sessionProcessor!.RaiseErrorAsync(args) : (processor ?? FirstProcessor).RaiseErrorAsync(args);
    }

    public Task DeliverAsync() {
      var message = AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope());
      return _sessions
        ? _sessionProcessor!.RaiseSessionMessageAsync(AsbTransportTestData.SessionArgs(message, new RecordingTransportSessionReceiver()))
        : FirstProcessor.RaiseMessageAsync(AsbTransportTestData.MessageArgs(message, new RecordingTransportReceiver()));
    }

    public async ValueTask DisposeAsync() {
      if (_disposed) {
        return;
      }
      _disposed = true;
      await Transport.DisposeAsync();
    }
  }
}

/// <summary>Waits on a <see cref="RecordingTransportLogger"/> line: a completion signal, never a poll.</summary>
internal static class RecordingTransportLoggerSignals {
  public static Task NextAsync(this RecordingTransportLogger logger, LogLevel level, string fragment) {
    var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    logger.MessageLogged += (l, message) => {
      if (l == level && message.Contains(fragment, StringComparison.Ordinal)) {
        logged.TrySetResult();
      }
    };
    return logged.Task;
  }
}
