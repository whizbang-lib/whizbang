// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// Unit tests for AzureServiceBusTransport's SubscribeBatchAsync message pipelines: the
/// session-mode single-item fallback (_handleSessionBatchMessageAsync) and the non-session
/// TransportBatchCollector flush (deserialize → batch handler → per-message complete).
/// Raisable processors pump the pipelines without a broker; the collector's Task.Run flush
/// is awaited via completion signals on the recording receiver / logger — no polling.
/// </summary>
[Timeout(60_000)]
public class AzureServiceBusTransportBatchPipelineTests {

  // ========================================
  // SESSION-MODE BATCH PIPELINE (single-item fallback)
  // ========================================

  /// <summary>
  /// Session batch mode dispatches each message as a single-item batch and completes it
  /// after the handler returns.
  /// </summary>
  [Test]
  public async Task SessionBatch_ValidEnvelope_InvokesBatchHandlerAndCompletesAsync() {
    var (transport, client) = _createTransport(enableSessions: true);
    var batches = new List<IReadOnlyList<TransportMessage>>();
    await transport.SubscribeBatchAsync(
      (batch, _) => { batches.Add(batch); return Task.CompletedTask; },
      _destination(),
      new TransportBatchOptions());
    var receiver = new RecordingTransportSessionReceiver();
    var envelope = AsbTransportTestData.CreateEnvelope();

    await client.LastSessionProcessor!.RaiseSessionMessageAsync(
      AsbTransportTestData.SessionArgs(AsbTransportTestData.EnvelopeMessage(envelope), receiver));

    await Assert.That(batches).Count().IsEqualTo(1);
    await Assert.That(batches[0]).Count().IsEqualTo(1);
    await Assert.That(batches[0][0].Envelope.MessageId.Value).IsEqualTo(envelope.MessageId.Value);
    await Assert.That(batches[0][0].EnvelopeType).IsEqualTo(typeof(Whizbang.Core.Observability.MessageEnvelope<TestMessage>).AssemblyQualifiedName);
    await Assert.That(batches[0][0].ReceivedPayload?.GetRawText()).Contains(envelope.Payload.Content)
      .Because("the consumer stores the payload its sender wrote, so every delivery path hands it on (#3389)");
    await Assert.That(receiver.Completed).Count().IsEqualTo(1);
    await Assert.That(receiver.Abandoned).IsEmpty();
  }

  /// <summary>A paused session batch subscription abandons messages without dispatching.</summary>
  [Test]
  public async Task SessionBatch_PausedSubscription_AbandonsWithoutInvokingHandlerAsync() {
    var (transport, client) = _createTransport(enableSessions: true);
    var handlerInvoked = false;
    var subscription = await transport.SubscribeBatchAsync(
      (_, _) => { handlerInvoked = true; return Task.CompletedTask; },
      _destination(),
      new TransportBatchOptions());
    await subscription.PauseAsync();
    var receiver = new RecordingTransportSessionReceiver();

    await client.LastSessionProcessor!.RaiseSessionMessageAsync(
      AsbTransportTestData.SessionArgs(AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()), receiver));

    await Assert.That(receiver.Abandoned).Count().IsEqualTo(1);
    await Assert.That(handlerInvoked).IsFalse();
  }

  /// <summary>
  /// A session batch message whose envelope type cannot be resolved and whose body is not a readable
  /// envelope is dead-lettered by the read step (#1720); the batch handler never sees it.
  /// </summary>
  [Test]
  public async Task SessionBatch_UnknownEnvelopeTypeWithABodyThatIsNotAnEnvelope_DeadLettersWithoutInvokingHandlerAsync() {
    var (transport, client) = _createTransport(enableSessions: true);
    var handlerInvoked = false;
    await transport.SubscribeBatchAsync(
      (_, _) => { handlerInvoked = true; return Task.CompletedTask; },
      _destination(),
      new TransportBatchOptions());
    var receiver = new RecordingTransportSessionReceiver();

    await client.LastSessionProcessor!.RaiseSessionMessageAsync(AsbTransportTestData.SessionArgs(
      AsbTransportTestData.RawMessage("{}", "Unknown.Namespace.NoSuchEnvelope, NoSuchAssembly"), receiver));

    await Assert.That(receiver.DeadLettered).Count().IsEqualTo(1)
      .Because("a body that is not a readable envelope is dead-lettered, never acked and dropped (#1720)");
    await Assert.That(receiver.Completed).IsEmpty();
    await Assert.That(handlerInvoked).IsFalse();
  }

  /// <summary>
  /// A session batch message without EnvelopeType metadata has nothing to route on and is
  /// dead-lettered at the broker (session dead-letter branch of the decision switch).
  /// </summary>
  [Test]
  public async Task SessionBatch_MissingEnvelopeType_DeadLettersWithoutInvokingHandlerAsync() {
    var (transport, client) = _createTransport(enableSessions: true);
    var handlerInvoked = false;
    await transport.SubscribeBatchAsync(
      (_, _) => { handlerInvoked = true; return Task.CompletedTask; },
      _destination(),
      new TransportBatchOptions());
    var receiver = new RecordingTransportSessionReceiver();

    await client.LastSessionProcessor!.RaiseSessionMessageAsync(AsbTransportTestData.SessionArgs(
      AsbTransportTestData.RawMessage("{}", envelopeTypeName: null), receiver));

    await Assert.That(receiver.DeadLettered).Count().IsEqualTo(1);
    await Assert.That(receiver.DeadLettered[0].Reason).IsEqualTo(AsbReceiveReason.MISSING_ENVELOPE_TYPE);
    await Assert.That(handlerInvoked).IsFalse();
  }

  /// <summary>
  /// A batch-handler failure below MaxDeliveryAttempts routes through the session error
  /// handler and abandons the message for redelivery.
  /// </summary>
  [Test]
  public async Task SessionBatch_HandlerThrows_AbandonsForRedeliveryAsync() {
    var (transport, client) = _createTransport(enableSessions: true);
    await transport.SubscribeBatchAsync(
      (_, _) => throw new InvalidOperationException("session batch boom"),
      _destination(),
      new TransportBatchOptions());
    var receiver = new RecordingTransportSessionReceiver();

    await client.LastSessionProcessor!.RaiseSessionMessageAsync(AsbTransportTestData.SessionArgs(
      AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), deliveryCount: 1), receiver));

    await Assert.That(receiver.Abandoned).Count().IsEqualTo(1);
    await Assert.That(receiver.DeadLettered).IsEmpty();
  }

  // ========================================
  // NON-SESSION BATCH PIPELINE (TransportBatchCollector flush)
  // ========================================

  /// <summary>
  /// BatchSize=1 triggers an immediate collector flush: the message is deserialized, handed
  /// to the batch handler, and completed per-message afterwards.
  /// </summary>
  [Test]
  public async Task NonSessionBatch_BatchSizeReached_FlushesToHandlerAndCompletesAsync() {
    var (transport, client) = _createTransport(enableSessions: false);
    var batches = new List<IReadOnlyList<TransportMessage>>();
    await transport.SubscribeBatchAsync(
      (batch, _) => { batches.Add(batch); return Task.CompletedTask; },
      _destination(),
      _sizeOnlyBatchOptions());
    var receiver = new RecordingTransportReceiver();
    var envelope = AsbTransportTestData.CreateEnvelope();

    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(AsbTransportTestData.EnvelopeMessage(envelope), receiver));
    await receiver.CompletedSignal.Task;

    await Assert.That(batches).Count().IsEqualTo(1);
    await Assert.That(batches[0]).Count().IsEqualTo(1);
    await Assert.That(batches[0][0].Envelope.MessageId.Value).IsEqualTo(envelope.MessageId.Value);
    await Assert.That(batches[0][0].ReceivedPayload?.GetRawText()).Contains(envelope.Payload.Content)
      .Because("the consumer stores the payload its sender wrote, so every delivery path hands it on (#3389)");
    await Assert.That(receiver.Completed).Count().IsEqualTo(1);
    await Assert.That(receiver.Abandoned).IsEmpty();
  }

  /// <summary>
  /// #1868: a partial batch is flushed by the collector's sliding window, which runs on the transport's clock. The
  /// window is far longer than the test may run, so only moving that clock can close it.
  /// </summary>
  [Test]
  public async Task NonSessionBatch_PartialBatch_FlushesWhenTheTransportsClockClosesTheWindowAsync() {
    var clock = new ArmingClock();
    var (transport, client) = _createTransport(enableSessions: false, timeProvider: clock);
    var batches = new List<IReadOnlyList<TransportMessage>>();
    var slide = TimeSpan.FromMinutes(10);
    await transport.SubscribeBatchAsync(
      (batch, _) => { batches.Add(batch); return Task.CompletedTask; },
      _destination(),
      new TransportBatchOptions { BatchSize = 50, SlideMs = (int)slide.TotalMilliseconds, MaxWaitMs = 2 * (int)slide.TotalMilliseconds });
    var receiver = new RecordingTransportReceiver();
    var envelope = AsbTransportTestData.CreateEnvelope();

    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(AsbTransportTestData.EnvelopeMessage(envelope), receiver));
    clock.Advance(slide);
    await receiver.CompletedSignal.Task;

    await Assert.That(batches).Count().IsEqualTo(1);
    await Assert.That(batches[0][0].Envelope.MessageId.Value).IsEqualTo(envelope.MessageId.Value);
    await Assert.That(receiver.Completed).Count().IsEqualTo(1);
  }

  /// <summary>
  /// Batch pipeline: a message only a raw receptor takes is handed to the batch handler, which stores it, then the raw
  /// receptor runs, then the message is completed (#1720).
  /// </summary>
  [Test]
  public async Task NonSessionBatch_RawReceptorMatch_StoresThenInvokesTheReceptorThenCompletesAsync() {
    var rawReceptor = new RecordingRawReceptor(RAW_INNER_TYPE_NAME);
    var (transport, client) = _createTransport(enableSessions: false, rawReceptor: rawReceptor);
    var receptorRunsWhenHandled = -1;
    await transport.SubscribeBatchAsync(
      (_, _) => { receptorRunsWhenHandled = rawReceptor.Handled.Count; return Task.CompletedTask; },
      _destination(),
      _sizeOnlyBatchOptions());
    var receiver = new RecordingTransportReceiver();

    await client.LastProcessor!.RaiseMessageAsync(AsbTransportTestData.MessageArgs(
      AsbTransportTestData.RawMessage(_rawEnvelopeBody(), RAW_ENVELOPE_TYPE_NAME), receiver));
    await receiver.CompletedSignal.Task;

    await Assert.That(receptorRunsWhenHandled).IsEqualTo(0).Because("the message is stored before the raw receptor runs");
    await Assert.That(rawReceptor.Handled).Count().IsEqualTo(1);
    await Assert.That(receiver.Completed).Count().IsEqualTo(1);
  }

  /// <summary>
  /// Batch pipeline: a raw receptor that throws fails only its own message, which is abandoned for redelivery rather
  /// than completed (#1720).
  /// </summary>
  [Test]
  public async Task NonSessionBatch_RawReceptorThrows_AbandonsTheMessageInsteadOfCompletingItAsync() {
    var (transport, client) = _createTransport(enableSessions: false, rawReceptor: new ThrowingRawReceptor());
    await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), _sizeOnlyBatchOptions());
    var receiver = new RecordingTransportReceiver();

    await client.LastProcessor!.RaiseMessageAsync(AsbTransportTestData.MessageArgs(
      AsbTransportTestData.RawMessage(_rawEnvelopeBody(), RAW_ENVELOPE_TYPE_NAME), receiver));
    await receiver.NotCompletedSignal.Task;

    await Assert.That(receiver.Abandoned).Count().IsEqualTo(1);
    await Assert.That(receiver.Completed).IsEmpty();
  }

  /// <summary>
  /// When every message in the flushed batch is not a readable envelope (dead-lettered, #1720), the
  /// flush returns without invoking the batch handler.
  /// </summary>
  [Test]
  public async Task NonSessionBatch_AllMessagesFailDeserialization_SkipsHandlerAsync() {
    var (transport, client) = _createTransport(enableSessions: false);
    var handlerInvocations = 0;
    await transport.SubscribeBatchAsync(
      (_, _) => { handlerInvocations++; return Task.CompletedTask; },
      _destination(),
      _sizeOnlyBatchOptions());
    var receiver = new RecordingTransportReceiver();

    await client.LastProcessor!.RaiseMessageAsync(AsbTransportTestData.MessageArgs(
      AsbTransportTestData.RawMessage("{}", "Unknown.Namespace.NoSuchEnvelope, NoSuchAssembly"), receiver));
    await receiver.NotCompletedSignal.Task;

    await Assert.That(receiver.DeadLettered).Count().IsEqualTo(1)
      .Because("the message that is not a readable envelope is dead-lettered during the flush's read step");
    await Assert.That(receiver.Completed).IsEmpty();
    await Assert.That(handlerInvocations).IsEqualTo(0)
      .Because("an all-dropped batch must not invoke the handler with an empty list");
  }

  /// <summary>
  /// A ServiceBusException from per-message CompleteMessageAsync after a successful flush is
  /// logged as a warning (redelivery after lock expiry) — the flush must not propagate it.
  /// </summary>
  [Test]
  public async Task NonSessionBatch_CompleteThrowsServiceBusException_LogsWarningAndContinuesAsync() {
    var logger = new RecordingTransportLogger();
    var warned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    logger.MessageLogged += (level, message) => {
      if (level == LogLevel.Warning && message.Contains("Failed to complete message", StringComparison.Ordinal)) {
        warned.TrySetResult();
      }
    };
    var (transport, client) = _createTransport(enableSessions: false, logger: logger);
    var batches = new List<IReadOnlyList<TransportMessage>>();
    await transport.SubscribeBatchAsync(
      (batch, _) => { batches.Add(batch); return Task.CompletedTask; },
      _destination(),
      _sizeOnlyBatchOptions());
    var receiver = new RecordingTransportReceiver {
      CompleteException = new ServiceBusException("lock lost", ServiceBusFailureReason.MessageLockLost)
    };

    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()), receiver));
    await warned.Task;

    await Assert.That(batches).Count().IsEqualTo(1)
      .Because("the handler ran before the completion failure");
    await Assert.That(receiver.Completed).Count().IsEqualTo(1)
      .Because("the complete attempt is made, then its failure is logged as a warning");
  }

  /// <summary>
  /// A batch still being handled when its subscription is replaced cannot be completed: its receiver is closed. The
  /// broker delivers it again, so the transport must not also keep it and hand it to the handler once more (#3462).
  /// </summary>
  [Test]
  public async Task NonSessionBatch_ReceiverClosedBeforeCompletion_LeavesRedeliveryToTheBrokerAsync() {
    var time = new FakeTimeProvider();
    var (transport, client) = _createTransport(enableSessions: false, timeProvider: time);
    var batches = new List<IReadOnlyList<TransportMessage>>();
    await transport.SubscribeBatchAsync(
      (batch, _) => { batches.Add(batch); return Task.CompletedTask; },
      _destination(),
      new TransportBatchOptions { BatchSize = 2, SlideMs = 600_000, MaxWaitMs = 600_000 });
    var closed = new RecordingTransportReceiver { CompleteException = new ObjectDisposedException("ServiceBusReceiver") };
    var open = new RecordingTransportReceiver();

    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()), closed));
    await client.LastProcessor.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()), open));
    // Settling goes on to the second message only when the first one's failure stayed its own.
    await open.CompletedSignal.Task;

    await Assert.That(closed.Completed).Count().IsEqualTo(1);
    await Assert.That(batches).Count().IsEqualTo(1)
      .Because("the batch was handled once; a second delivery is the broker's to make");
  }

  /// <summary>
  /// A paused non-session batch subscription abandons incoming messages instead of
  /// enqueueing them to the collector.
  /// </summary>
  [Test]
  public async Task NonSessionBatch_PausedSubscription_AbandonsMessageAsync() {
    var (transport, client) = _createTransport(enableSessions: false);
    var handlerInvoked = false;
    var subscription = await transport.SubscribeBatchAsync(
      (_, _) => { handlerInvoked = true; return Task.CompletedTask; },
      _destination(),
      _sizeOnlyBatchOptions());
    await subscription.PauseAsync();
    var receiver = new RecordingTransportReceiver();

    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()), receiver));

    await Assert.That(receiver.Abandoned).Count().IsEqualTo(1);
    await Assert.That(handlerInvoked).IsFalse();
  }

  // ========================================
  // A FAILED BATCH IS NEVER SETTLED AS CONSUMED (#921)
  // ========================================

  /// <summary>
  /// The consumer reports a failed batch by throwing <see cref="TransportBatchFailedException"/>.
  /// The non-session path used to hand the throw back to the collector, which re-queued the batch
  /// in memory: no delivery was counted, so the broker's max delivery count never bounded it. It
  /// now abandons each message at once, so the broker redelivers and counts the attempt.
  /// </summary>
  [Test]
  public async Task NonSessionBatch_HandlerReportsBatchFailed_AbandonsNeverCompletesAsync() {
    var (transport, client) = _createTransport(enableSessions: false);
    await transport.SubscribeBatchAsync(
      (_, _) => throw new TransportBatchFailedException(1, new InvalidOperationException("inbox store failed")),
      _destination(),
      _sizeOnlyBatchOptions());
    var receiver = new RecordingTransportReceiver();

    await client.LastProcessor!.RaiseMessageAsync(
      AsbTransportTestData.MessageArgs(AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope()), receiver));
    await receiver.NotCompletedSignal.Task;

    await Assert.That(receiver.Abandoned).Count().IsEqualTo(1)
      .Because("the broker must redeliver a batch the consumer failed to store, and count the attempt");
    await Assert.That(receiver.Completed).IsEmpty()
      .Because("completing a message whose batch failed is exactly how failed batches were lost");
    await Assert.That(receiver.DeadLettered).IsEmpty();
  }

  /// <summary>
  /// A message whose batch keeps failing is bounded by the broker's delivery count: at the limit it is
  /// dead-lettered at the broker, where the transport dead-letter drain gives it durable custody.
  /// </summary>
  [Test]
  public async Task NonSessionBatch_HandlerFailsAtMaxDeliveryCount_DeadLettersNeverCompletesAsync() {
    var (transport, client) = _createTransport(enableSessions: false, maxDeliveryAttempts: 3);
    await transport.SubscribeBatchAsync(
      (_, _) => throw new TransportBatchFailedException(1, new InvalidOperationException("still failing")),
      _destination(),
      _sizeOnlyBatchOptions());
    var receiver = new RecordingTransportReceiver();

    await client.LastProcessor!.RaiseMessageAsync(AsbTransportTestData.MessageArgs(
      AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), deliveryCount: 3), receiver));
    await receiver.NotCompletedSignal.Task;

    await Assert.That(receiver.DeadLettered).Count().IsEqualTo(1);
    await Assert.That(receiver.Completed).IsEmpty();
    await Assert.That(receiver.Abandoned).IsEmpty();
  }

  /// <summary>
  /// A database statement timeout surfaces as a cancellation. Wrapped in the typed batch-failed signal
  /// it must still be treated as a failed message (abandoned), never mistaken for shutdown and never
  /// completed.
  /// </summary>
  [Test]
  public async Task SessionBatch_HandlerReportsBatchFailedFromACancellation_AbandonsNeverCompletesAsync() {
    var (transport, client) = _createTransport(enableSessions: true);
    await transport.SubscribeBatchAsync(
      (_, _) => throw new TransportBatchFailedException(1, new OperationCanceledException("statement timeout")),
      _destination(),
      new TransportBatchOptions());
    var receiver = new RecordingTransportSessionReceiver();

    await client.LastSessionProcessor!.RaiseSessionMessageAsync(AsbTransportTestData.SessionArgs(
      AsbTransportTestData.EnvelopeMessage(AsbTransportTestData.CreateEnvelope(), deliveryCount: 1), receiver));

    await Assert.That(receiver.Abandoned).Count().IsEqualTo(1);
    await Assert.That(receiver.Completed).IsEmpty()
      .Because("session mode completes after the handler returns, so a failure must reach it as a throw");
  }

  // ========================================
  // HELPERS
  // ========================================

  private static (AzureServiceBusTransport Transport, RaisableServiceBusClient Client) _createTransport(
    bool enableSessions,
    RecordingTransportLogger? logger = null,
    int maxDeliveryAttempts = 10,
    IRawReceptor? rawReceptor = null,
    TimeProvider? timeProvider = null) {
    var client = new RaisableServiceBusClient();
    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = false,
      EnableSessions = enableSessions,
      MaxDeliveryAttempts = maxDeliveryAttempts
    };
    var transport = new AzureServiceBusTransport(
      client,
      AsbTransportTestData.CombinedOptions,
      options,
      (ILogger<AzureServiceBusTransport>?)logger ?? NullLogger<AzureServiceBusTransport>.Instance,
      rawReceptorRegistry: rawReceptor is null ? null : new SingleRawReceptorRegistry(rawReceptor),
      typeBinder: new MissTypeBinder(),
      timeProvider: timeProvider);
    return (transport, client);
  }

  private const string RAW_INNER_TYPE_NAME = "Contracts.External.RawOnlyMessage, Contracts.External";
  private const string RAW_ENVELOPE_TYPE_NAME =
    "Whizbang.Core.Observability.MessageEnvelope`1[[Contracts.External.RawOnlyMessage, Contracts.External]], Whizbang.Core";

  /// <summary>A full envelope whose payload this service has no type for, as its producer writes it.</summary>
  private static string _rawEnvelopeBody() {
    var envelope = AsbTransportTestData.CreateEnvelope();
    var asReceived = new MessageEnvelope<JsonElement> {
      MessageId = envelope.MessageId,
      Payload = JsonElement.Parse("{\"content\":\"raw\"}"),
      Hops = envelope.Hops,
      DispatchContext = envelope.DispatchContext,
    };
    return JsonSerializer.Serialize(asReceived,
      AsbTransportTestData.CombinedOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
  }

  /// <summary>A raw receptor that fails, as a consumer's handler can.</summary>
  private sealed class ThrowingRawReceptor : IRawReceptor {
    public string TargetMessageTypeName => RAW_INNER_TYPE_NAME;
    public Task HandleAsync(JsonElement payload, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("raw receptor failed");
  }

  /// <summary>
  /// BatchSize=1 flushes immediately on the first enqueue; the slide / hard-max timers are
  /// pushed far out so only the size trigger can fire (no timing dependence).
  /// </summary>
  private static TransportBatchOptions _sizeOnlyBatchOptions() => new() {
    BatchSize = 1,
    SlideMs = 600_000,
    MaxWaitMs = 600_000
  };

  private static TransportDestination _destination() => new("batch-topic", "batch-sub");
}
