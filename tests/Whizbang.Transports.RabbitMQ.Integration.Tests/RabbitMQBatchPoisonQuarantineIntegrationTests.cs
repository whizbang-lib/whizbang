// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)
#pragma warning disable TUnit0023 // Disposable field disposed in the fire-and-forget cleanup, per this suite's idiom

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// #3316: broker-tier lock that RabbitMQ's batch subscription, the path production subscribes with, runs the same
/// receive decision as the single-message path. A custom detector's quarantine verdict lands on the queue's dead-letter
/// queue and is never handed to the batch handler, the rest of a batch is still delivered, and the missing-timestamp
/// degraded surface and the aged-on-receive report fire.
/// <para>
/// Every wait is on the delivery it asserts: the batch handler signals the messages it was handed, and a consumer on
/// the dead-letter queue signals the dead-lettered message as the broker delivers it. There is no fixed delay.
/// </para>
/// </summary>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "#2468: the [After(Test)] hook disposes them, the fixture's one teardown; a disposable fixture would be disposed by TUnit a second time.")]
public sealed class RabbitMQBatchPoisonQuarantineIntegrationTests {
  private IConnection? _connection;
  private RabbitMQChannelPool? _channelPool;

  [Before(Test)]
  public async Task SetupAsync(CancellationToken cancellationToken) {
    await SharedRabbitMqContainer.InitializeOrSkipAsync(cancellationToken);
    _connection = await RabbitMqTestBroker.ConnectAsync(cancellationToken);
    _channelPool = new RabbitMQChannelPool(_connection, maxChannels: 5);
  }

  [After(Test)]
  public Task CleanupAsync() {
    var channelPool = _channelPool;
    var connection = _connection;
    _channelPool = null;
    _connection = null;

    _ = Task.Run(async () => {
      try {
        channelPool?.Dispose();
        if (connection != null) {
          await connection.CloseAsync();
          connection.Dispose();
        }
      } catch {
        // Ignore cleanup errors
      }
    }, CancellationToken.None);

    return Task.CompletedTask;
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task SubscribeBatch_QuarantineVerdict_LandsInTheDeadLetterQueueAsync(CancellationToken cancellationToken) {
    var exchange = $"batch-poison-quarantine-{TrackedGuid.New().Value:N}";
    var subscriber = $"sub-{TrackedGuid.New().Value:N}";
    var transport = _buildTransport(new QuarantineEveryMessage());
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    var handled = new BatchRecorder(expected: 1);
    var subscription = await transport.SubscribeBatchRetryingTimeoutsAsync(
      handled.Handler, _destination(exchange, subscriber), _batchOf(1), cancellationToken);

    try {
      var envelope = _createTestEnvelope();
      await using var deadLetters = await DeadLetterWatcher.StartAsync(
        _connection!, $"{subscriber}-{exchange}.dlq", [envelope.MessageId.Value.ToString()], cancellationToken);

      await transport.PublishAsync(
        envelope, new TransportDestination(exchange, "#"), cancellationToken: cancellationToken);

      var deadLettered = await deadLetters.AllArrived.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);

      await Assert.That(deadLettered).Contains(envelope.MessageId.Value.ToString())
        .Because("a quarantine verdict on the batch path is nacked without requeue onto the dead-letter exchange");
      await Assert.That(handled.MessageIds).IsEmpty()
        .Because("quarantine happens at the receive boundary, before the batch handler");
    } finally {
      subscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task SubscribeBatch_OnePoisonedMessage_DeliversTheRestAndDeadLettersOnlyItAsync(
      CancellationToken cancellationToken) {
    var exchange = $"batch-poison-mixed-{TrackedGuid.New().Value:N}";
    var subscriber = $"sub-{TrackedGuid.New().Value:N}";
    var healthy1 = _createTestEnvelope();
    var poisoned = _createTestEnvelope();
    var healthy2 = _createTestEnvelope();
    var transport = _buildTransport(new QuarantineOneMessage(poisoned.MessageId.Value.ToString()));
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    // One batch of three: the size trigger flushes it once all three have arrived.
    var handled = new BatchRecorder(expected: 2);
    var subscription = await transport.SubscribeBatchRetryingTimeoutsAsync(
      handled.Handler, _destination(exchange, subscriber), _batchOf(3), cancellationToken);

    try {
      await using var deadLetters = await DeadLetterWatcher.StartAsync(
        _connection!, $"{subscriber}-{exchange}.dlq", [poisoned.MessageId.Value.ToString()], cancellationToken);

      foreach (var envelope in new[] { healthy1, poisoned, healthy2 }) {
        await transport.PublishAsync(
          envelope, new TransportDestination(exchange, "#"), cancellationToken: cancellationToken);
      }

      var delivered = await handled.AllArrived.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);
      var deadLettered = await deadLetters.AllArrived.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);

      await Assert.That(delivered)
        .IsEquivalentTo([healthy1.MessageId.Value.ToString(), healthy2.MessageId.Value.ToString()])
        .Because("the rest of the batch is still handed to the handler");
      await Assert.That(deadLettered).IsEquivalentTo([poisoned.MessageId.Value.ToString()])
        .Because("only the poisoned message is dead-lettered");
    } finally {
      subscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task SubscribeBatch_AgedMessage_IsDeliveredAndReportedAsync(CancellationToken cancellationToken) {
    // Issue #1663: AgeThreshold = zero makes the just-published message aged. It is accepted, never quarantined on
    // age, and reported so a backlog stays visible.
    var exchange = $"batch-poison-aged-{TrackedGuid.New().Value:N}";
    var subscriber = $"sub-{TrackedGuid.New().Value:N}";
    var detector = new AgedReportRecorder(_detector(TimeSpan.Zero));
    var transport = _buildTransport(detector);
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    var envelope = _createTestEnvelope();
    var handled = new BatchRecorder(expected: 1);
    var subscription = await transport.SubscribeBatchRetryingTimeoutsAsync(
      handled.Handler, _destination(exchange, subscriber), _batchOf(1), cancellationToken);

    try {
      await transport.PublishAsync(
        envelope, new TransportDestination(exchange, "#"), cancellationToken: cancellationToken);

      var delivered = await handled.AllArrived.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);

      await Assert.That(delivered).IsEquivalentTo([envelope.MessageId.Value.ToString()])
        .Because("an aged message is accepted at receive; the gate never quarantines on age");
      await Assert.That(detector.AgedQueues).IsEquivalentTo([$"{subscriber}-{exchange}"])
        .Because("the batch path reports an aged message the way the single-message path does");
    } finally {
      subscription.Dispose();
    }
  }

  [Test]
  [Timeout(RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)]
  public async Task SubscribeBatch_MessageWithoutPublisherTimestamp_DegradesLoudlyAndDeliversAsync(
      CancellationToken cancellationToken) {
    var exchange = $"batch-poison-notime-{TrackedGuid.New().Value:N}";
    var subscriber = $"sub-{TrackedGuid.New().Value:N}";
    var capability = new PoisonDetectionCapabilityState();
    var transport = _buildTransport(_detector(TimeSpan.Zero, capability));
    await using var __transport = transport;
    await transport.InitializeAsync(cancellationToken);

    var envelope = _createTestEnvelope();
    var handled = new BatchRecorder(expected: 1);
    var subscription = await transport.SubscribeBatchRetryingTimeoutsAsync(
      handled.Handler, _destination(exchange, subscriber), _batchOf(1), cancellationToken);

    try {
      await _publishWithoutTimestampAsync(exchange, envelope, cancellationToken);

      var delivered = await handled.AllArrived.WaitAsync(RabbitMqTestBroker.DeliveryHangGuard, cancellationToken);

      await Assert.That(delivered).IsEquivalentTo([envelope.MessageId.Value.ToString()])
        .Because("no timestamp means the gate cannot judge age, and age never quarantines anyway");
      await Assert.That(capability.HasDegradedSurface).IsTrue()
        .Because("the fallback to layer 2 must be visible on the batch path too, never silent");
      await Assert.That(capability.DegradedSurfaces[0].Transport).IsEqualTo("rabbitmq");
      await Assert.That(capability.DegradedSurfaces[0].Entity).IsEqualTo($"{subscriber}-{exchange}");
    } finally {
      subscription.Dispose();
    }
  }

  #region Helpers

  private RabbitMQTransport _buildTransport(IPoisonMessageDetector detector) =>
    new(_connection!, JsonContextRegistry.CreateCombinedOptions(), _channelPool!,
      new RabbitMQOptions(), logger: null, discardPolicy: null, poisonDetector: detector);

  /// <summary>Flushes on size alone: the windows outlast the test.</summary>
  private static TransportBatchOptions _batchOf(int size) =>
    new() { BatchSize = size, SlideMs = 60_000, MaxWaitMs = 60_000 };

  private static PoisonMessageDetector _detector(
      TimeSpan ageThreshold, PoisonDetectionCapabilityState? capability = null) =>
    new(
      Microsoft.Extensions.Options.Options.Create(new PoisonMessageOptions { AgeThreshold = ageThreshold }),
      NullLogger<PoisonMessageDetector>.Instance,
      new System.Diagnostics.Metrics.Meter("Whizbang.Transports.RabbitMQ.Integration.Tests.BatchPoison"),
      capability);

  private static TransportDestination _destination(string exchange, string subscriber) =>
    new(exchange, "#", new Dictionary<string, JsonElement> {
      ["SubscriberName"] = JsonElement.Parse($"\"{subscriber}\"")
    });

  /// <summary>
  /// Publishes the wire shape the transport produces but WITHOUT the publisher timestamp, a stand-in for any publisher
  /// that predates it or is not Whizbang.
  /// </summary>
  private async Task _publishWithoutTimestampAsync(
      string exchange, MessageEnvelope<TestMessage> envelope, CancellationToken cancellationToken) {
    var channel = await _connection!.CreateChannelAsync(cancellationToken: cancellationToken);
    await using (channel) {
      var aqn = typeof(MessageEnvelope<TestMessage>).AssemblyQualifiedName!;
      var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
      var typeInfo = JsonContextRegistry.GetTypeInfoByName(aqn, jsonOptions)!;
      var body = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, typeInfo));
      var properties = new BasicProperties {
        MessageId = envelope.MessageId.Value.ToString(),
        ContentType = "application/json",
        Persistent = true,
        Headers = new Dictionary<string, object?> { ["EnvelopeType"] = aqn },
      };
      await channel.BasicPublishAsync(
        exchange, "poison.probe", mandatory: false, basicProperties: properties, body: body,
        cancellationToken: cancellationToken);
    }
  }

  private static MessageEnvelope<TestMessage> _createTestEnvelope() => new() {
    MessageId = MessageId.New(),
    Payload = new TestMessage("batch-poison-quarantine-content"),
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Topic = "test-topic",
        ServiceInstance = ServiceInstanceInfo.Unknown
      }
    ]
  };

  /// <summary>Records the message ids the batch handler is handed and signals once the expected count arrived.</summary>
  private sealed class BatchRecorder(int expected) {
    private readonly ConcurrentQueue<string> _messageIds = new();
    private readonly TaskCompletionSource<IReadOnlyList<string>> _allArrived =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string> MessageIds => [.. _messageIds];

    public Task<IReadOnlyList<string>> AllArrived => _allArrived.Task;

    public Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> Handler => (batch, _) => _record(batch);

    private Task _record(IReadOnlyList<TransportMessage> batch) {
      foreach (var message in batch) {
        _messageIds.Enqueue(message.Envelope.MessageId.Value.ToString());
      }
      if (_messageIds.Count >= expected) {
        _allArrived.TrySetResult(MessageIds);
      }
      return Task.CompletedTask;
    }
  }

  /// <summary>
  /// A consumer on a dead-letter queue: it signals once every expected message id has been delivered from that queue,
  /// with every id it saw, so the test waits on the dead-lettered delivery itself.
  /// </summary>
  internal sealed class DeadLetterWatcher : IAsyncDisposable {
    private readonly IChannel _channel;
    private readonly HashSet<string> _pending;
    private readonly List<string> _seen = [];
    private readonly Lock _sync = new();
    private readonly TaskCompletionSource<IReadOnlyList<string>> _allArrived =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DeadLetterWatcher(IChannel channel, IEnumerable<string> expectedMessageIds) {
      _channel = channel;
      _pending = [.. expectedMessageIds];
    }

    public Task<IReadOnlyList<string>> AllArrived => _allArrived.Task;

    public static async Task<DeadLetterWatcher> StartAsync(
        IConnection connection, string deadLetterQueue, IEnumerable<string> expectedMessageIds,
        CancellationToken cancellationToken) {
      var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
      var watcher = new DeadLetterWatcher(channel, expectedMessageIds);
      var consumer = new AsyncEventingBasicConsumer(channel);
      consumer.ReceivedAsync += (_, args) => {
        watcher._observe(args.BasicProperties.MessageId);
        return Task.CompletedTask;
      };
      await channel.BasicConsumeAsync(deadLetterQueue, autoAck: true, consumer, cancellationToken);
      return watcher;
    }

    private void _observe(string? messageId) {
      lock (_sync) {
        _seen.Add(messageId ?? "<none>");
        if (messageId is not null) {
          _pending.Remove(messageId);
        }
        if (_pending.Count == 0) {
          _allArrived.TrySetResult([.. _seen]);
        }
      }
    }

    public async ValueTask DisposeAsync() {
      await _channel.CloseAsync();
      await _channel.DisposeAsync();
    }
  }

  #endregion
}

/// <summary>A custom detector that quarantines one message by id and lets every other one through (#3316).</summary>
internal sealed class QuarantineOneMessage(string messageId) : IPoisonMessageDetector {
  public PoisonVerdict Evaluate(PoisonEvaluationContext context) =>
    context.MessageId == messageId
      ? PoisonVerdict.Quarantine(PoisonQuarantineReason.ObservationCountExceeded, "custom policy")
      : PoisonVerdict.Proceed();

  public void RecordQuarantine(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) {
  }

  public void ReportAgeCapability(string transport, string entity, bool canSupplyTrustworthyAge) {
  }
}

/// <summary>Delegates every decision to a detector and records the queue of each aged-on-receive report (#1663).</summary>
internal sealed class AgedReportRecorder(IPoisonMessageDetector inner) : IPoisonMessageDetector {
  private readonly ConcurrentQueue<string> _agedQueues = new();

  public IReadOnlyList<string> AgedQueues => [.. _agedQueues];

  public PoisonVerdict Evaluate(PoisonEvaluationContext context) => inner.Evaluate(context);

  public void RecordQuarantine(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) =>
    inner.RecordQuarantine(gate, verdict, context, additionalTags);

  public void ReportAgeCapability(string transport, string entity, bool canSupplyTrustworthyAge) =>
    inner.ReportAgeCapability(transport, entity, canSupplyTrustworthyAge);

  public void RecordAgedOnReceive(
      PoisonQuarantineGate gate, PoisonVerdict verdict, PoisonEvaluationContext context,
      IReadOnlyDictionary<string, object?>? additionalTags = null) {
    if (verdict.Reason == PoisonQuarantineReason.AgedOnReceive && additionalTags?["queue"] is string queue) {
      _agedQueues.Enqueue(queue);
    }
    inner.RecordAgedOnReceive(gate, verdict, context, additionalTags);
  }
}
